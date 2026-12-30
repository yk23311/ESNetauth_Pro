package esndns

import (
	"context"
	"errors"
	"net/url"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	D "github.com/miekg/dns"
)

type fake func(context.Context, *D.Msg) (*D.Msg, error)

func (f fake) ExchangeContext(c context.Context, m *D.Msg) (*D.Msg, error) { return f(c, m) }
func (f fake) ResetConnection()                                            {}

func ask() *D.Msg {
	return new(D.Msg).SetQuestion("music.163.com.", D.TypeA)
}
func ok(_ context.Context, q *D.Msg) (*D.Msg, error) {
	r := new(D.Msg).SetReply(q)
	rr, _ := D.NewRR("music.163.com. 60 IN A 192.0.2.1")
	r.Answer = []D.RR{rr}
	return r, nil
}

func TestOrigin(t *testing.T) {
	for addr, host := range map[string]string{"223.5.5.5": "dns.alidns.com", "223.6.6.6": "dns.alidns.com", "1.12.12.12": "doh.pub", "120.53.53.53": "doh.pub"} {
		u, _ := url.Parse("https://" + addr + ":443/dns-query")
		pin, marked := Origin(u, "cn")
		if pin != addr+":443" || u.Hostname() != host || !marked {
			t.Fatal(addr, pin, u, marked)
		}
	}
	u, _ := url.Parse("https://dns.alidns.com:443/dns-query")
	if pin, marked := Origin(u, "cn"); pin != "" || !marked {
		t.Fatal("no encrypted name path")
	}
	for _, s := range []string{"https://1.1.1.1:443/dns-query", "https://223.5.5.5:53/dns-query", "http://223.5.5.5:443/dns-query", "https://dns.alidns.com.example:443/dns-query"} {
		u, _ := url.Parse(s)
		if _, marked := Origin(u, "cn"); marked || u.String() != s {
			t.Fatal(s)
		}
	}
	u, _ = url.Parse("https://223.5.5.5:443/dns-query")
	if _, marked := Origin(u, ""); marked || u.Hostname() != "223.5.5.5" {
		t.Fatal("untagged")
	}
}

func TestLazyFallback(t *testing.T) {
	var calls atomic.Int32
	slow := fake(func(ctx context.Context, m *D.Msg) (*D.Msg, error) {
		calls.Add(1)
		<-ctx.Done()
		return nil, ctx.Err()
	})
	next := fake(func(ctx context.Context, m *D.Msg) (*D.Msg, error) {
		calls.Add(1)
		return ok(ctx, m)
	})
	p := New([]Client{slow, next, slow})
	p.limit = 10 * time.Millisecond
	if _, err := p.ExchangeContext(context.Background(), ask()); err != nil || calls.Load() != 2 {
		t.Fatal(calls.Load(), err)
	}
	m := ask()
	m.Question[0].Name = "p1.music.126.net."
	if _, err := p.ExchangeContext(context.Background(), m); err != nil || calls.Load() != 3 {
		t.Fatal("failed source not cooled down", calls.Load(), err)
	}
}

func TestRetryPolicy(t *testing.T) {
	for _, code := range []int{D.RcodeServerFailure, D.RcodeRefused, D.RcodeNameError, D.RcodeSuccess} {
		var calls atomic.Int32
		response := fake(func(ctx context.Context, m *D.Msg) (*D.Msg, error) {
			calls.Add(1)
			return new(D.Msg).SetRcode(m, code), nil
		})
		expected := int32(1)
		if code == D.RcodeServerFailure || code == D.RcodeRefused {
			expected = 3
		}
		p := New([]Client{response, response, response})
		r, err := p.ExchangeContext(context.Background(), ask())
		if calls.Load() != expected || (expected == 3) != (err != nil) || (err == nil && r.Rcode != code) {
			t.Fatal(code, calls.Load(), r, err)
		}
	}
}

func TestSingleflightCacheAndReset(t *testing.T) {
	var calls atomic.Int32
	ready, done := make(chan struct{}), make(chan struct{})
	f := fake(func(ctx context.Context, q *D.Msg) (*D.Msg, error) {
		if calls.Add(1) == 1 {
			close(ready)
		}
		<-done
		return ok(ctx, q)
	})
	p := New([]Client{f, f})
	var wg sync.WaitGroup
	for i := 0; i < 24; i++ {
		wg.Add(1)
		go func(id uint16) {
			defer wg.Done()
			q := ask()
			q.Id = id
			r, err := p.ExchangeContext(context.Background(), q)
			if err != nil || r.Id != id || r.Answer[0].Header().Ttl == 0 {
				t.Error(id, err)
				return
			}
			r.Answer[0].Header().Ttl = 0
		}(uint16(i))
	}
	<-ready
	close(done)
	wg.Wait()
	if _, err := p.ExchangeContext(context.Background(), ask()); err != nil || calls.Load() != 1 {
		t.Fatal("cache", calls.Load())
	}
	p.ResetConnection()
	p.ExchangeContext(context.Background(), ask())
	New([]Client{f, f}).ExchangeContext(context.Background(), ask())
	if calls.Load() != 3 {
		t.Fatal("network/config cache leaked", calls.Load())
	}
}

func TestNoRetryAfterCancellation(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	var calls atomic.Int32
	client := fake(func(context.Context, *D.Msg) (*D.Msg, error) { calls.Add(1); return nil, errors.New("failed") })
	p := New([]Client{client, client})
	if _, err := p.ExchangeContext(ctx, ask()); !errors.Is(err, context.Canceled) || calls.Load() != 0 {
		t.Fatal(calls.Load(), err)
	}
	if _, err := p.ExchangeContext(context.Background(), ask()); err == nil || calls.Load() != 2 {
		t.Fatal(calls.Load(), err)
	}
}

func TestFinalNameBasedRetry(t *testing.T) {
	var order []string
	first := fake(func(ctx context.Context, q *D.Msg) (*D.Msg, error) {
		order = append(order, "truncated")
		r := new(D.Msg).SetReply(q)
		r.Truncated = true
		return r, nil
	})
	second := fake(func(ctx context.Context, q *D.Msg) (*D.Msg, error) {
		order = append(order, "wrong question")
		r := new(D.Msg).SetReply(q)
		r.Question[0].Name = "other.example."
		return r, nil
	})
	final := fake(func(ctx context.Context, q *D.Msg) (*D.Msg, error) {
		order = append(order, "domain")
		return ok(ctx, q)
	})
	r, err := New([]Client{first, second, final}).ExchangeContext(context.Background(), ask())
	if err != nil || len(order) != 3 || order[2] != "domain" || len(r.Answer) != 1 {
		t.Fatal(order, r, err)
	}
}

func TestTTLAndNegativeAnswers(t *testing.T) {
	q := ask()
	r, _ := ok(context.Background(), q)
	r.Answer[0].Header().Ttl = 9999
	if cacheTTL(r) != 300 {
		t.Fatal("unbounded TTL")
	}
	r.Answer[0].Header().Ttl = 0
	if cacheTTL(r) != 0 {
		t.Fatal("zero TTL")
	}
	r.Answer[0].Header().Ttl = 5
	r.Rcode = D.RcodeNameError
	if cacheTTL(r) != 0 {
		t.Fatal("stale negative response")
	}
	r.Rcode = D.RcodeSuccess
	r.SetEdns0(1232, true)
	if cacheTTL(r) != 0 {
		t.Fatal("EDNS response state cached")
	}
}

func TestResetDuringLookup(t *testing.T) {
	var calls atomic.Int32
	started, release, finished := make(chan struct{}), make(chan struct{}), make(chan struct{})
	f := fake(func(ctx context.Context, q *D.Msg) (*D.Msg, error) {
		index := calls.Add(1)
		if index == 1 {
			close(started)
			<-release
		}
		r, _ := ok(ctx, q)
		r.Answer[0].Header().Ttl = uint32(index * 100)
		return r, nil
	})
	p := New([]Client{f})
	go func() { defer close(finished); p.ExchangeContext(context.Background(), ask()) }()
	<-started
	p.ClearCache()
	_, err := p.ExchangeContext(context.Background(), ask())
	close(release)
	<-finished
	r, _ := p.ExchangeContext(context.Background(), ask())
	if err != nil || r.Answer[0].Header().Ttl < 150 || calls.Load() != 2 {
		t.Fatal("old network completed into new cache", r, err)
	}
}
