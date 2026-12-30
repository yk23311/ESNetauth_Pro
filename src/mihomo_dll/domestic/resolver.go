// Package esndns handles only the application's explicitly tagged domestic DoH
// transports. It never consults the system resolver or a foreign policy.
package esndns

import (
	"context"
	"errors"
	"net/url"
	"sync"
	"time"

	"github.com/metacubex/mihomo/common/lru"
	"github.com/metacubex/mihomo/common/singleflight"
	D "github.com/miekg/dns"
)

// Origin keeps the authenticated provider hostname for the HTTP Host header,
// TLS SNI and certificate verification. Only the TCP dial uses the pin.
func Origin(u *url.URL, tag string) (pin string, marked bool) {
	if tag != "cn" || u.Scheme != "https" || u.User != nil || u.Path != "/dns-query" || u.Port() != "443" {
		return "", false
	}
	pin = u.Host
	switch u.Host {
	case "223.5.5.5:443", "223.6.6.6:443":
		u.Host = "dns.alidns.com:443"
	case "1.12.12.12:443", "120.53.53.53:443":
		u.Host = "doh.pub:443"
	case "dns.alidns.com:443":
		return "", true // dynamic last resort, via the separate encrypted bootstrap
	default:
		return "", false
	}
	return pin, true
}

type Client interface {
	ExchangeContext(context.Context, *D.Msg) (*D.Msg, error)
	ResetConnection()
}

// A policy belongs to one configuration, transport set and egress route.
// Replacing the state on a reset also isolates delayed responses from old dials.
type Policy struct {
	clients []Client
	limit   time.Duration
	mu      sync.Mutex
	state   *state
}

type state struct {
	cache     *lru.LruCache[string, *D.Msg]
	group     singleflight.Group[*D.Msg]
	mu        sync.Mutex
	preferred int
	until     time.Time
}

func New(clients []Client) *Policy {
	p := &Policy{clients: clients, limit: 1100 * time.Millisecond}
	p.ClearCache()
	return p
}

func (p *Policy) Address() string { return "domestic DoH" }

func (p *Policy) ClearCache() {
	p.mu.Lock()
	p.state = &state{cache: lru.New(lru.WithSize[string, *D.Msg](2048))}
	p.mu.Unlock()
}

func (p *Policy) ResetConnection() {
	p.ClearCache()
	for _, c := range p.clients {
		c.ResetConnection()
	}
}

func (p *Policy) ExchangeContext(ctx context.Context, m *D.Msg) (*D.Msg, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if len(m.Question) != 1 {
		return nil, errors.New("expected one DNS question")
	}
	q := m.Copy()
	q.Id = 0
	wire, err := q.Pack()
	if err != nil {
		return nil, err
	}
	key := string(wire) // include flags, EDNS and subnet options, but never the request ID
	p.mu.Lock()
	s := p.state
	p.mu.Unlock()
	result := s.group.DoChan(key, func() (*D.Msg, error) {
		if msg, expires, hit := s.cache.GetWithExpire(key); hit && time.Until(expires) >= time.Second {
			copy := msg.Copy()
			ttl := uint32(time.Until(expires) / time.Second)
			for _, rr := range copy.Answer {
				rr.Header().Ttl = ttl
			}
			return copy, nil
		}
		// A cancelled caller may leave other waiters; never extend the shared deadline.
		lookup, cancel := context.WithTimeout(context.Background(), 4*time.Second)
		defer cancel()
		reply, err := p.query(lookup, q, s)
		if err != nil {
			return nil, err
		}
		if ttl := cacheTTL(reply); ttl > 0 {
			s.cache.SetWithExpire(key, reply.Copy(), time.Now().Add(time.Duration(ttl)*time.Second))
		}
		return reply, nil
	})
	select {
	case <-ctx.Done():
		return nil, ctx.Err()
	case r := <-result:
		if r.Err != nil {
			return nil, r.Err
		}
		reply := r.Val.Copy()
		reply.Id = m.Id
		return reply, nil
	}
}

// Cache only plain positive address replies. Never replay expired addresses,
// EDNS state, negative answers, server failures or unrelated DNS records.
func cacheTTL(m *D.Msg) uint32 {
	if m.Rcode != D.RcodeSuccess || len(m.Answer) == 0 || len(m.Ns)+len(m.Extra) > 0 {
		return 0
	}
	ttl := uint32(300)
	address := false
	for _, rr := range m.Answer {
		switch rr.Header().Rrtype {
		case D.TypeA, D.TypeAAAA:
			address = true
		case D.TypeCNAME:
		default:
			return 0
		}
		if t := rr.Header().Ttl; t < ttl {
			ttl = t
		}
	}
	if !address {
		return 0
	}
	return ttl
}

func (p *Policy) query(ctx context.Context, q *D.Msg, s *state) (*D.Msg, error) {
	s.mu.Lock()
	first := 0
	if time.Now().Before(s.until) {
		first = s.preferred
	}
	s.mu.Unlock()
	var last error
	for i := range p.clients {
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		index := i
		if i == 0 {
			index = first
		} else if i == first {
			index = 0
		}
		budget := p.limit
		if index == 2 {
			budget += 600 * time.Millisecond
		} // allow one encrypted bootstrap
		attempt, cancel := context.WithTimeout(ctx, budget)
		reply, err := p.clients[index].ExchangeContext(attempt, q.Copy())
		cancel()
		if err != nil {
			last = err
			continue
		}
		if reply == nil || !reply.Response || reply.Truncated || len(reply.Question) != 1 ||
			reply.Question[0] != q.Question[0] || (reply.Rcode != D.RcodeSuccess && reply.Rcode != D.RcodeNameError) {
			last = errors.New("invalid or unavailable domestic DNS response")
			continue
		}
		// For a short interval try the known working fixed address first.
		// Do not promote the dynamic, hostname-dependent final attempt.
		if index == 1 && i != 0 {
			s.mu.Lock()
			s.preferred = index
			s.until = time.Now().Add(15 * time.Second)
			s.mu.Unlock()
		}
		return reply, nil
	}
	if last == nil {
		last = errors.New("no domestic DoH transport")
	}
	return nil, last
}
