// Package esnquality is overlaid onto the pinned core only. Its measurements
// are scoped to the desktop subscription and its dedicated test copies.
package esnquality

import (
	"context"
	"errors"
	"io"
	"net"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	URL      = "https://www.gstatic.com/generate_204"
	attempts = 3
	workers  = 4
	budget   = 5 * time.Second
	ttl      = 900
)

type Result struct {
	Cold    int    `json:"cold"`
	Median  int    `json:"median"`
	Jitter  int    `json:"jitter"`
	Success int    `json:"success"`
	Total   int    `json:"total"`
	At      int64  `json:"at"`
	Error   string `json:"error"`
	Score   int    `json:"score"`
}

func Provider(name string) bool {
	return name == "sub" || name == "sub-delay-eth" || name == "sub-delay-wifi"
}

// The pinned core reports adapter kinds via AdapterType.String(). A
// synthetic action cannot provide a representative proxy measurement.
// In particular NewRejectWithOption drops the original provider name.
func Eligible(provider, kind string) bool {
	switch kind {
	case "Reject", "RejectDrop", "Pass", "PassRule", "Dns", "Rematch", "Compatible", "Direct":
		return false
	}
	return Provider(provider)
}

func Group(name, url string) bool {
	return url == URL && (name == "proxy-auto" || name == "delay-eth" || name == "delay-wifi")
}

type source struct{}
type roundStart struct{}

func Background(ctx context.Context) context.Context {
	ctx = context.WithValue(ctx, roundStart{}, time.Now().Unix())
	return context.WithValue(ctx, source{}, false)
}
func Enabled(ctx context.Context, url, name string) bool {
	_, tagged := ctx.Value(source{}).(bool)
	return tagged && url == URL && Provider(name)
}

// Only stable codes are serialized. Errors can contain a node address or secret.
func Failure(err error, fallback string) Result {
	var dns *net.DNSError
	var netErr net.Error
	switch {
	case errors.Is(err, context.Canceled):
		fallback = "canceled"
	case errors.Is(err, context.DeadlineExceeded) || errors.As(err, &netErr) && netErr.Timeout():
		fallback = "timeout"
	case errors.As(err, &dns):
		fallback = "dns"
	case errors.Is(err, io.EOF) || errors.Is(err, io.ErrUnexpectedEOF) || errors.Is(err, net.ErrClosed):
		fallback = "closed"
	case err != nil && (strings.Contains(err.Error(), "tls:") || strings.Contains(err.Error(), "x509:")):
		fallback = "tls"
	}
	return Result{Total: attempts, Error: fallback}
}

func millis(d time.Duration) int {
	ms := int(d.Round(time.Millisecond) / time.Millisecond)
	if ms < 1 {
		return 1
	}
	return ms
}

// Start precedes proxy dial. HEAD must use the same TLS connection every
// time. Never replace an unsuccessful warm measurement with the setup time.
func Probe(start time.Time, now func() time.Time, head func() (int, error)) Result {
	status, err := head()
	if err != nil {
		return Failure(err, "http")
	}
	if status != 204 {
		return Failure(nil, "status")
	}
	r := Result{Total: attempts, Cold: millis(now().Sub(start))}
	samples := make([]int, 0, attempts)
	for i := 0; i < attempts; i++ {
		before := now()
		status, err = head()
		if err != nil {
			r.Error = Failure(err, "http").Error
			break
		}
		if status != 204 {
			r.Error = "status"
			continue
		}
		samples = append(samples, millis(now().Sub(before)))
	}
	r.Success = len(samples)
	if r.Success < 2 {
		return r
	}
	sort.Ints(samples)
	r.Median = (samples[(r.Success-1)/2] + samples[r.Success/2] + 1) / 2
	r.Jitter = samples[r.Success-1] - samples[0]
	// All terms in milliseconds. Charge 1/4 of excess setup time,
	// half the spread, and a 250 ms penalty per missing warm response.
	r.Score = r.Median + r.Jitter/2 + (attempts-r.Success)*250
	if r.Cold > r.Median {
		r.Score += (r.Cold - r.Median) / 4
	}
	return r
}

// Queueing and dialing have separate clocks. A manual batch temporarily
// pauses background starts. In-flight probes retain their own full budget.
var pool = struct {
	sync.Mutex
	running int
	manual  map[context.Context]context.CancelFunc
	changed chan struct{}
}{changed: make(chan struct{}), manual: make(map[context.Context]context.CancelFunc)}

func signal() {
	close(pool.changed)
	pool.changed = make(chan struct{})
}

func Batch(ctx context.Context, n int, probe func(context.Context, int)) {
	ctx, cancel := context.WithCancel(context.WithValue(ctx, source{}, true))
	pool.Lock()
	pool.manual[ctx] = cancel
	pool.Unlock()
	defer func() {
		pool.Lock()
		delete(pool.manual, ctx)
		signal()
		pool.Unlock()
		cancel()
	}()
	var wg sync.WaitGroup
	var next atomic.Int64
	for w := 0; w < workers && w < n; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				i := int(next.Add(1) - 1)
				if i >= n {
					return
				}
				// Canceled jobs still clear stale samples for unstarted rows.
				probe(ctx, i)
			}
		}()
	}
	wg.Wait()
}

// One state belongs to exactly one provider instance, so names reused in
// a refreshed subscription cannot inherit stale quality.
type Node struct {
	latest atomic.Pointer[Result]
	busy   bool // guarded by pool
	seq    uint64
}

func (n *Node) Latest() *Result { return n.latest.Load() }

func (n *Node) Run(ctx context.Context, probe func(context.Context) Result) (result Result) {
	manual, _ := ctx.Value(source{}).(bool)
	pool.Lock()
	for {
		if err := ctx.Err(); err != nil {
			result = Failure(err, "timeout")
			if manual {
				n.seq++
				result.At = time.Now().Unix()
				n.latest.Store(&result)
			}
			pool.Unlock()
			return
		}
		if !manual {
			// A long manual run can outlast the first few background probes.
			// This timestamp belongs to the whole background round, not an
			// individual worker which may have spent minutes in the queue.
			round, _ := ctx.Value(roundStart{}).(int64)
			if r := n.Latest(); r != nil && r.At <= time.Now().Unix() && r.At > round-10 {
				pool.Unlock()
				return *r
			}
		}
		if !n.busy && pool.running < workers && (manual || len(pool.manual) == 0) {
			break
		}
		changed := pool.changed
		pool.Unlock()
		select {
		case <-changed:
		case <-ctx.Done():
		}
		pool.Lock()
	}
	pool.running++
	n.busy = true
	n.seq++
	seq := n.seq
	pool.Unlock()
	defer func() {
		pool.Lock()
		if n.seq == seq {
			n.latest.Store(&result)
		}
		n.busy = false
		pool.running--
		signal()
		pool.Unlock()
	}()
	ctx, cancel := context.WithTimeout(ctx, budget)
	defer cancel()
	result = probe(ctx)
	if errors.Is(ctx.Err(), context.Canceled) {
		result = Failure(ctx.Err(), "canceled")
	}
	result.At = time.Now().Unix()
	return
}

// Lower scores win. Keep the previous eligible node inside tolerance.
// Without a usable fresh result, prefer unknown or stale nodes over known
// failures. An explicit selection always wins while it is still present.
func Choose(now int64, n, current, selected, tolerance int, eligible func(int) bool, get func(int) *Result) int {
	if selected >= 0 && selected < n {
		return selected
	}
	best, score, prev, fallback := -1, 0, 0, -1
	lastResort := -1
	for i := 0; i < n; i++ {
		if !eligible(i) {
			continue
		}
		if lastResort < 0 || i == current {
			lastResort = i
		}
		r := get(i)
		if r == nil || r.At > now || now-r.At > ttl {
			if fallback < 0 || i == current {
				fallback = i
			}
			continue
		}
		if r.Score <= 0 {
			continue
		}
		if i == current {
			prev = r.Score
		}
		if best < 0 || r.Score < score {
			best, score = i, r.Score
		}
	}
	if best >= 0 {
		if prev > 0 && prev <= score+tolerance {
			return current
		}
		return best
	}
	if fallback >= 0 {
		return fallback
	}
	// Never promote an unmeasurable policy adapter, even when all real probes failed.
	return lastResort
}

// The host has one active delay job. Never cancel provider health checks.
func CancelManual() {
	pool.Lock()
	defer pool.Unlock()
	for _, cancel := range pool.manual {
		cancel()
	}
}
