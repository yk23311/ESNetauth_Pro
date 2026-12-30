package esnquality

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// Synthetic HEAD responses and a deterministic clock. No sockets or DNS.
func simulate(delays []int, statuses []int, failure error) Result {
	start := time.Unix(100, 0)
	now := start
	i := 0
	return Probe(start, func() time.Time { return now }, func() (int, error) {
		now = now.Add(time.Duration(delays[i]) * time.Millisecond)
		code := statuses[i]
		i++
		if code < 0 {
			return 0, failure
		}
		return code, nil
	})
}

func TestMedianIgnoresSetupAndScoresJitter(t *testing.T) {
	a := simulate([]int{320, 45, 59, 44}, []int{204, 204, 204, 204}, nil)
	b := simulate([]int{40, 45, 45, 45}, []int{204, 204, 204, 204}, nil)
	if a.Cold != 320 || a.Median != 45 || a.Jitter != 15 || a.Success != 3 || a.Total != 3 || a.Error != "" || a.Score <= b.Score {
		t.Fatal(a, b)
	}
	raw, _ := json.Marshal(a)
	var keys map[string]any
	_ = json.Unmarshal(raw, &keys)
	for _, key := range []string{"cold", "median", "jitter", "success", "total", "at", "error", "score"} {
		if _, ok := keys[key]; !ok {
			t.Fatal(string(raw))
		}
	}
	if len(keys) != 8 {
		t.Fatal(string(raw))
	}
}

func TestOnlyValidatedResponses(t *testing.T) {
	for _, status := range []int{200, 301, 403, 500} {
		if r := simulate([]int{15}, []int{status}, nil); r.Median != 0 || r.Error != "status" || r.Success != 0 || r.Total != 3 {
			t.Fatal(r)
		}
	}
	if r := simulate([]int{150, 5, 4, 10}, []int{204, 204, 302, 204}, nil); r.Success != 2 || r.Median != 8 || r.Jitter != 5 || r.Score < 250 || r.Error != "status" {
		t.Fatal(r)
	}
	if r := simulate([]int{150, 5, 4, 10}, []int{204, 204, 204, -1}, context.DeadlineExceeded); r.Success != 2 || r.Median != 5 || r.Error != "timeout" {
		t.Fatal(r)
	}
	if r := simulate([]int{150, 3, 6}, []int{204, 204, -1}, io.EOF); r.Success != 1 || r.Median != 0 || r.Score != 0 || r.Error != "closed" {
		t.Fatal(r)
	}
	if r := simulate([]int{1, 0, 0, 0}, []int{204, 204, 204, 204}, nil); r.Median != 1 {
		t.Fatal(r)
	}
}

func TestFailurePrivacy(t *testing.T) {
	for code, err := range map[string]error{"dns": &net.DNSError{Name: "private.example"}, "timeout": context.DeadlineExceeded, "canceled": context.Canceled, "http": errors.New("token=secret"), "tls": errors.New("tls: private.example"), "closed": io.EOF} {
		r := Failure(err, "http")
		b, _ := json.Marshal(r)
		if r.Error != code || strings.Contains(string(b), "private") || strings.Contains(string(b), "secret") {
			t.Fatalf("%s: %s", code, b)
		}
	}
}

func TestSelectionFreshnessStabilityAndManual(t *testing.T) {
	samples := []*Result{{At: 1000, Score: 70}, {At: 1000, Score: 50}, {At: 2, Score: 1}, nil}
	choose := func(prev, selected int) int {
		return Choose(1000, len(samples), prev, selected, 50, func(int) bool { return true }, func(i int) *Result { return samples[i] })
	}
	if choose(0, -1) != 0 || choose(-1, -1) != 1 || choose(1, 2) != 2 {
		t.Fatal("hysteresis, first choice or explicit selection")
	}
	samples[0].Score = 240
	if choose(0, -1) != 1 {
		t.Fatal("degraded previous node")
	}
	samples[1].Score = 0
	if choose(1, -1) != 0 {
		t.Fatal("failed previous node")
	}
	samples[0].At = 1
	if choose(2, -1) != 2 || choose(1, -1) == 1 {
		t.Fatal("all stale or failed")
	}
	samples[0].At = 1001
	if choose(2, -1) != 2 {
		t.Fatal("future sample after clock jump")
	}
}

func TestBoundedWorkersAndIndependentBudgets(t *testing.T) {
	var active, high, count atomic.Int32
	check := func(ctx context.Context) {
		var node Node
		r := node.Run(ctx, func(ctx context.Context) Result {
			deadline, ok := ctx.Deadline()
			if !ok || time.Until(deadline) < 4*time.Second {
				t.Error("budget started while queued")
			}
			n := active.Add(1)
			for prev := high.Load(); prev < n; prev = high.Load() {
				if high.CompareAndSwap(prev, n) {
					break
				}
			}
			time.Sleep(3 * time.Millisecond)
			active.Add(-1)
			count.Add(1)
			return Result{Median: 20, Total: 3, Success: 3, Score: 25}
		})
		if r.Median != 20 || node.Latest() == nil || node.Latest().At == 0 {
			t.Error("missing snapshot")
		}
	}
	var wg sync.WaitGroup
	for n := 0; n < 7; n++ {
		wg.Add(1)
		go func() { defer wg.Done(); check(Background(context.Background())) }()
	}
	Batch(context.Background(), 31, func(ctx context.Context, i int) { check(ctx) })
	wg.Wait()
	if count.Load() != 38 || high.Load() > 4 || high.Load() < 2 {
		t.Fatal(count.Load(), high.Load())
	}
}

func TestCancelAndClear(t *testing.T) {
	var node Node
	Batch(context.Background(), 1, func(ctx context.Context, i int) {
		node.Run(ctx, func(context.Context) Result { return Result{Median: 12, Score: 12} })
	})
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	Batch(ctx, 1, func(ctx context.Context, i int) {
		node.Run(ctx, func(context.Context) Result { t.Error("dialed after cancel"); return Result{} })
	})
	if r := node.Latest(); r == nil || r.Median != 0 || r.Error != "canceled" {
		t.Fatal(r)
	}
	if Enabled(context.Background(), URL, "sub") || Enabled(Background(ctx), "http://wrong", "sub") || Enabled(Background(ctx), URL, "other") || !Enabled(Background(ctx), URL, "sub") {
		t.Fatal("probe scope")
	}
}

func TestPendingHealthCheckDoesNotOverwriteManual(t *testing.T) {
	var node Node
	Batch(context.Background(), 1, func(ctx context.Context, i int) {
		node.Run(ctx, func(context.Context) Result { return Result{Median: 22, Score: 22} })
	})
	r := node.Run(Background(context.Background()), func(context.Context) Result { t.Error("background overwrote recent result"); return Result{} })
	if r.Median != 22 {
		t.Fatal(r)
	}
}
func TestExplicitCancelOnlyStopsManual(t *testing.T) {
	started, finished := make(chan struct{}), make(chan struct{})
	bg := Background(context.Background())
	var once sync.Once
	go func() {
		defer close(finished)
		Batch(context.Background(), 9, func(ctx context.Context, i int) {
			n := new(Node)
			r := n.Run(ctx, func(ctx context.Context) Result {
				once.Do(func() { close(started) })
				<-ctx.Done()
				return Failure(ctx.Err(), "http")
			})
			if r.Error != "canceled" {
				t.Error(r)
			}
		})
	}()
	<-started
	CancelManual()
	select {
	case <-finished:
	case <-time.After(time.Second):
		t.Fatal("manual stuck")
	}
	if bg.Err() != nil {
		t.Fatal("background canceled")
	}
	Batch(context.Background(), 1, func(ctx context.Context, i int) {
		if ctx.Err() != nil {
			t.Fatal(ctx.Err())
		}
	})
}

func TestBackgroundRoundDoesNotReplaceAnEarlierCompletedManualBatch(t *testing.T) {
	var node Node
	now := time.Now().Unix()
	node.latest.Store(&Result{At: now - 40, Median: 25, Score: 28})
	queued := context.WithValue(Background(context.Background()), roundStart{}, now-55)
	r := node.Run(queued, func(context.Context) Result { t.Error("overwrote manual sample"); return Result{} })
	if r.Median != 25 {
		t.Fatal(r)
	}
}

func TestExpiredManualQueue(t *testing.T) {
	ctx, cancel := context.WithDeadline(context.Background(), time.Now().Add(-time.Second))
	defer cancel()
	nodes := make([]Node, 100)
	Batch(ctx, len(nodes), func(ctx context.Context, i int) {
		nodes[i].Run(ctx, func(context.Context) Result { t.Error("attempt after expiry"); return Result{} })
	})
	for i := range nodes {
		if r := nodes[i].Latest(); r == nil || r.Error != "timeout" || r.Median != 0 {
			t.Fatal(i, r)
		}
	}
}

func TestRejectCannotWinFallbackWhenAllTestsFail(t *testing.T) {
	providers := []string{"", "sub", "sub", "sub", "sub", "sub"}
	kinds := []string{"Reject", "RejectDrop", "Vless", "Http", "Dns", "Rematch"}
	samples := []*Result{nil, {At: 2000, Score: 1}, {At: 2000, Error: "timeout"}, {At: 2000, Error: "tls"}, nil, nil}
	choose := func(current, selected int) int {
		return Choose(2000, len(samples), current, selected, 50, func(i int) bool { return Eligible(providers[i], kinds[i]) }, func(i int) *Result { return samples[i] })
	}
	if choose(-1, -1) != 2 || choose(0, -1) != 2 || choose(3, -1) != 3 {
		t.Fatal("must retain a real node when all fail")
	}
	if choose(3, 0) != 0 {
		t.Fatal("preserve explicit selection")
	}
	samples[3] = nil
	if choose(2, -1) != 3 {
		t.Fatal("try a real untested node")
	}
	samples[2] = &Result{At: 2000, Score: 110}
	if choose(0, -1) != 2 {
		t.Fatal("healthy candidate should win")
	}
	samples = samples[:2]
	if choose(-1, -1) != -1 {
		t.Fatal("no usable proxy must fail closed")
	}
}

func TestEligibleProviderPreservesRealNodes(t *testing.T) {
	for _, provider := range []string{"sub", "sub-delay-eth", "sub-delay-wifi"} {
		for _, kind := range []string{"Vmess", "Vless", "Http", "WireGuard", "Hysteria2", "Shadowsocks", "Socks5"} {
			if !Eligible(provider, kind) {
				t.Fatal(provider, kind)
			}
		}
		for _, kind := range []string{"Reject", "RejectDrop", "Pass", "Dns", "Rematch", "Compatible", "Direct"} {
			if Eligible(provider, kind) {
				t.Fatal(provider, kind)
			}
		}
	}
	if Eligible("other", "Vmess") || Eligible("", "Http") {
		t.Fatal("unexpected provider")
	}
}
