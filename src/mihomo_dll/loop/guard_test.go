//go:build windows && go1.24

package esnloop

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"sync"
	"sync/atomic"
	"syscall"
	"testing"
)

func ap(s string) netip.AddrPort       { return netip.MustParseAddrPort(s) }
func local(a netip.Addr) (bool, error) { return a == ap("192.0.2.17:51594").Addr(), nil }

type mockFD struct{ closed atomic.Bool }

func (fd *mockFD) Control(f func(uintptr)) error {
	if fd.closed.Load() {
		return net.ErrClosed
	}
	f(1)
	return nil
}
func (*mockFD) Read(func(uintptr) bool) error  { panic("unexpected read") }
func (*mockFD) Write(func(uintptr) bool) error { panic("unexpected write") }

func TestWildcardUDP(t *testing.T) {
	g := new(registry)
	src, dst := ap("192.0.2.17:51594"), ap("203.0.113.2:3544")
	for _, addr := range []string{"[::]:51594", "0.0.0.0:51594", "192.0.2.17:51594"} {
		fd := new(mockFD)
		ref := g.add(true, ap(addr), netip.AddrPort{}, fd)
		if !g.intercept(true, src, dst, local) {
			t.Fatal("missed re-entry via a different adapter", addr)
		}
		if !g.intercept(true, ap("[::ffff:192.0.2.17]:51594"), dst, local) {
			t.Fatal("mapped address")
		}
		if g.intercept(false, src, dst, local) || g.intercept(true, ap("192.0.2.17:51595"), dst, local) || g.intercept(true, ap("192.0.2.33:51594"), dst, local) {
			t.Fatal("different protocol, port or guest must not be blocked")
		}
		fd.closed.Store(true)
		if g.intercept(true, src, dst, local) {
			t.Fatal("reused closed port")
		}
		g.remove(ref)
	}
	if n, stamp := g.stats(); n != 6 || stamp < 1 {
		t.Fatal(n, stamp)
	}
}

func TestConnectedPeerAndReuse(t *testing.T) {
	g := new(registry)
	a, b, c := ap("192.0.2.17:51594"), ap("203.0.113.2:443"), ap("203.0.113.3:443")
	for _, udp := range []bool{false, true} {
		old := g.add(udp, a, b, new(mockFD))
		ref := g.add(udp, a, b, new(mockFD))
		g.remove(old)
		if !g.intercept(udp, a, b, local) || g.intercept(udp, a, c, local) {
			t.Fatal("connected tuple")
		}
		g.remove(ref)
		if g.intercept(udp, a, b, local) {
			t.Fatal("stale entry")
		}
	}
}

func TestPendingTCP(t *testing.T) {
	g := new(registry)
	src, dst := ap("192.0.2.17:51594"), ap("203.0.113.2:443")
	ref := g.pending(dst, func() netip.AddrPort { return src })
	if !g.intercept(false, src, dst, local) || g.intercept(false, ap("192.0.2.17:51595"), dst, local) || g.intercept(true, src, dst, local) {
		t.Fatal("TCP connect in progress")
	}
	g.remove(ref)
	if g.intercept(false, src, dst, local) {
		t.Fatal("stale connect")
	}
}

func TestDialKeepsControlsAndCleansPending(t *testing.T) {
	peer := ap("203.0.113.2:443")
	pending := func() int {
		active.mu.RLock()
		defer active.mu.RUnlock()
		return len(active.entries[key{pendingPeer: peer}])
	}
	bindErr := errors.New("mock IP_UNICAST_IF failure")
	dialErr := errors.New("mock connection failure")
	for _, withContext := range []bool{false, true} {
		for _, failBinding := range []bool{false, true} {
			called := 0
			d := new(net.Dialer)
			control := func(n, a string, _ syscall.RawConn) error {
				called++
				if n != "tcp4" || a != peer.String() || pending() != 0 {
					t.Fatal("wrong control order or destination")
				}
				if failBinding {
					return bindErr
				}
				return nil
			}
			if withContext {
				d.ControlContext = func(_ context.Context, n, a string, c syscall.RawConn) error {
					return control(n, a, c)
				}
				d.Control = func(string, string, syscall.RawConn) error { panic("control invoked twice") }
			} else {
				d.Control = control
			}
			_, err := Dial(d, "tcp4", peer.String(), func() (net.Conn, error) {
				if e := d.ControlContext(context.Background(), "tcp4", peer.String(), new(mockFD)); e != nil {
					return nil, e
				}
				if pending() != 1 {
					t.Fatal("missing pending handshake")
				}
				return nil, dialErr
			})
			want := dialErr
			if failBinding {
				want = bindErr
			}
			if err != want || called != 1 || pending() != 0 || (d.ControlContext != nil) != withContext {
				t.Fatal("leaked pending dial or suppressed error", err, called, pending())
			}
		}
	}
}

func TestNarrowScope(t *testing.T) {
	g := new(registry)
	src, dst := ap("192.0.2.17:51594"), ap("203.0.113.2:443")
	if n, stamp := g.stats(); n != 0 || stamp != 0 {
		t.Fatal(n, stamp)
	}
	if g.intercept(true, src, dst, local) {
		t.Fatal("unregistered client must not be blocked")
	}
	ref := g.add(true, ap("0.0.0.0:51594"), netip.AddrPort{}, new(mockFD))
	if g.intercept(true, src, dst, func(netip.Addr) (bool, error) { return true, errors.New("no interfaces") }) {
		t.Fatal("unconfirmed local IP")
	}
	if g.intercept(true, ap("127.0.0.3:51594"), dst, local) {
		t.Fatal("manual hotspot relay")
	}
	g.remove(ref)
	if !IsTunnel("ESNetauth-TUN") || !IsTunnel("esnetauth-hotspot") || IsTunnel("Wi-Fi") || IsTunnel("Ethernet") {
		t.Fatal("interface policy")
	}
}

func TestIPv4Binding(t *testing.T) {
	for _, v := range []string{"0.0.0.0:0", "[::]:0", ":0", ""} {
		if !BindNeeded("udp6", v, ap("203.0.113.2:3544")) {
			t.Fatal("wildcard binding skipped", v)
		}
	}
	if BindNeeded("udp4", "127.0.0.1:7899", ap("203.0.113.2:3544")) || BindNeeded("tcp4", "127.0.0.1:9099", netip.AddrPort{}) {
		t.Fatal("loopback target")
	}
	e := errors.New("bind failed")
	if BindError("udp6", "[::]:0", ap("203.0.113.2:3544"), e, nil) != e || BindError("udp6", ":0", ap("203.0.113.2:3544"), nil, e) != nil || BindError("udp6", ":0", ap("[2001:db8::1]:3544"), nil, e) != e {
		t.Fatal("wrong socket family error")
	}
}

func TestConcurrentCounters(t *testing.T) {
	g := new(registry)
	src, dst := ap("192.0.2.17:51594"), ap("203.0.113.2:443")
	ref := g.add(false, src, dst, new(mockFD))
	var wg sync.WaitGroup
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for j := 0; j < 100; j++ {
				g.intercept(false, src, dst, local)
			}
		}()
	}
	wg.Wait()
	if n, _ := g.stats(); n != 800 {
		t.Fatal(n)
	}
	g.remove(ref)
}
