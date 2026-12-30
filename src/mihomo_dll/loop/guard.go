//go:build windows && go1.24

// Package esnloop is added to the pinned kernel via a build overlay. It sees
// only sockets opened by the kernel dialer, never other sockets in the EXE.
package esnloop

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"runtime"
	"strings"
	"sync"
	"syscall"
	"time"
)

var ErrTunnel = errors.New("refusing a client TUN as an outbound interface")

func IsTunnel(name string) bool {
	return strings.EqualFold(name, "ESNetauth-TUN") || strings.EqualFold(name, "ESNetauth-Hotspot")
}

// A ListenPacket callback receives the local bind address, not the remote
// target. A wildcard UDP endpoint still needs IP_UNICAST_IF.
func BindNeeded(network, address string, peer netip.AddrPort) bool {
	local, err := netip.ParseAddrPort(address)
	if err != nil {
		return true
	}
	if strings.HasPrefix(network, "udp") && local.Addr().IsUnspecified() {
		return peer.Addr().Unmap().IsGlobalUnicast()
	}
	return local.Addr().Unmap().IsGlobalUnicast()
}

// Go can choose a dual stack udp6 socket for an IPv4 destination. In that
// case an IPv6 success must never mask an IPv4 binding failure, or vice versa.
func BindError(network, address string, peer netip.AddrPort, v4, v6 error) error {
	switch network {
	case "ip4", "tcp4", "udp4":
		return v4
	case "ip6", "tcp6":
		return v6
	case "udp6":
		local, _ := netip.ParseAddrPort(address)
		if (!local.IsValid() || local.Addr().IsUnspecified()) && peer.Addr().Unmap().Is4() {
			return v4
		}
		return v6
	}
	return nil
}

type key struct {
	udp  bool
	port uint16
	// Pending TCP dials have no known source port yet.
	pendingPeer netip.AddrPort
}

type socket struct {
	key         key
	local, peer netip.AddrPort
	raw         syscall.RawConn
	connecting  func() netip.AddrPort
}

type registry struct {
	mu            sync.RWMutex
	entries       map[key]map[*socket]struct{}
	blocked, last int64
}

var active registry

func normalized(a netip.AddrPort) netip.AddrPort {
	return netip.AddrPortFrom(a.Addr().Unmap(), a.Port())
}

func (g *registry) insert(s *socket) *socket {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.entries == nil {
		g.entries = make(map[key]map[*socket]struct{})
	}
	if g.entries[s.key] == nil {
		g.entries[s.key] = make(map[*socket]struct{})
	}
	g.entries[s.key][s] = struct{}{}
	return s
}

func (g *registry) add(udp bool, local, peer netip.AddrPort, raw syscall.RawConn) *socket {
	return g.insert(&socket{key: key{udp: udp, port: local.Port()}, local: normalized(local), peer: normalized(peer), raw: raw})
}

func (g *registry) pending(peer netip.AddrPort, owner func() netip.AddrPort) *socket {
	return g.insert(&socket{key: key{pendingPeer: normalized(peer)}, connecting: owner})
}

func (g *registry) remove(s *socket) {
	g.mu.Lock()
	defer g.mu.Unlock()
	bucket := g.entries[s.key]
	delete(bucket, s)
	if len(bucket) == 0 {
		delete(g.entries, s.key)
	}
}

type localTest func(netip.Addr) (bool, error)

func (s *socket) matches(src, dst netip.AddrPort, isLocal localTest) bool {
	if s.connecting != nil {
		return normalized(s.connecting()) == src
	}
	if s.peer.IsValid() && s.peer != dst {
		return false
	}
	if s.local != src {
		// UDP can bind to 0.0.0.0 or ::. Guest traffic sharing the port
		// must not be mistaken for a local send.
		if !s.key.udp || !s.local.Addr().IsUnspecified() || (s.local.Addr().Is4() && !src.Addr().Is4()) {
			return false
		}
		if yes, err := isLocal(src.Addr()); err != nil || !yes {
			return false
		}
	}
	// RawConn.Control fails once Close starts, including before GC releases
	// the metadata. This is the original Go descriptor, not a reused handle.
	return s.raw.Control(func(uintptr) {}) == nil
}

func (g *registry) intercept(udp bool, src, dst netip.AddrPort, isLocal localTest) bool {
	src, dst = normalized(src), normalized(dst)
	if !src.IsValid() || src.Port() == 0 || src.Addr().IsLoopback() || src.Addr().IsUnspecified() {
		return false
	}
	var candidates []*socket
	g.mu.RLock()
	for s := range g.entries[key{udp: udp, port: src.Port()}] {
		candidates = append(candidates, s)
	}
	if !udp && dst.IsValid() {
		for s := range g.entries[key{pendingPeer: dst}] {
			candidates = append(candidates, s)
		}
	}
	g.mu.RUnlock()
	for _, s := range candidates {
		if s.matches(src, dst, isLocal) {
			g.mu.Lock()
			g.blocked++
			g.last = time.Now().Unix()
			g.mu.Unlock()
			return true
		}
	}
	return false
}

func (g *registry) stats() (int64, int64) {
	g.mu.RLock()
	defer g.mu.RUnlock()
	return g.blocked, g.last
}

// Intercept is only called for TUN packets, before DNS, NAT or rule selection.
func Intercept(udp bool, src, dst netip.AddrPort, isLocal localTest) bool {
	return active.intercept(udp, src, dst, isLocal)
}

func Stats() (int64, int64) { return active.stats() }

// Keep the concrete socket untouched so QUIC, TCP fast open and optimized UDP
// reads retain their native interfaces. The RawConn references netFD, not c.
func track[T any](c *T, udp bool, local, peer netip.AddrPort, raw syscall.RawConn, err error) {
	if err != nil || !local.IsValid() || local.Port() == 0 || local.Addr().IsLoopback() {
		return
	}
	entry := active.add(udp, local, peer, raw)
	runtime.AddCleanup(c, active.remove, entry)
}

func Packet(pc net.PacketConn, err error) (net.PacketConn, error) {
	if c, ok := pc.(*net.UDPConn); err == nil && ok {
		raw, e := c.SyscallConn()
		track(c, true, c.LocalAddr().(*net.UDPAddr).AddrPort(), netip.AddrPort{}, raw, e)
	}
	return pc, err
}

func localSocket(raw syscall.RawConn) netip.AddrPort {
	var out netip.AddrPort
	_ = raw.Control(func(fd uintptr) {
		addr, err := syscall.Getsockname(syscall.Handle(fd))
		if err != nil {
			return
		}
		switch a := addr.(type) {
		case *syscall.SockaddrInet4:
			out = netip.AddrPortFrom(netip.AddrFrom4(a.Addr), uint16(a.Port))
		case *syscall.SockaddrInet6:
			out = netip.AddrPortFrom(netip.AddrFrom16(a.Addr), uint16(a.Port))
		}
	})
	return out
}

// The Windows TCP handshake can enter TUN before Dial returns. Guard the
// pending destination and require an exact socket source match in that gap.
func Dial(d *net.Dialer, network, address string, connect func() (net.Conn, error)) (net.Conn, error) {
	peer, err := netip.ParseAddrPort(address)
	if err == nil && strings.HasPrefix(network, "tcp") && !peer.Addr().IsLoopback() {
		prev := d.ControlContext
		var pending *socket
		d.ControlContext = func(ctx context.Context, n, a string, raw syscall.RawConn) error {
			if prev != nil {
				if e := prev(ctx, n, a, raw); e != nil {
					return e
				}
			} else if d.Control != nil {
				if e := d.Control(n, a, raw); e != nil {
					return e
				}
			}
			if pending != nil {
				active.remove(pending)
			}
			pending = active.pending(peer, func() netip.AddrPort { return localSocket(raw) })
			return nil
		}
		defer func() {
			d.ControlContext = prev
			if pending != nil {
				active.remove(pending)
			}
		}()
	}
	conn, err := connect()
	if err == nil {
		switch c := conn.(type) {
		case *net.TCPConn:
			raw, e := c.SyscallConn()
			track(c, false, c.LocalAddr().(*net.TCPAddr).AddrPort(), c.RemoteAddr().(*net.TCPAddr).AddrPort(), raw, e)
		case *net.UDPConn:
			raw, e := c.SyscallConn()
			track(c, true, c.LocalAddr().(*net.UDPAddr).AddrPort(), c.RemoteAddr().(*net.UDPAddr).AddrPort(), raw, e)
		}
	}
	return conn, err
}
