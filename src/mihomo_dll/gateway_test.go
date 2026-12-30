//go:build windows && cgo && with_gvisor

package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"io"
	"net"
	"net/netip"
	"sync"
	"sync/atomic"
	"testing"
	"time"
	"unsafe"

	"github.com/metacubex/gvisor/pkg/buffer"
	"github.com/metacubex/gvisor/pkg/tcpip"
	"github.com/metacubex/gvisor/pkg/tcpip/adapters/gonet"
	"github.com/metacubex/gvisor/pkg/tcpip/checksum"
	"github.com/metacubex/gvisor/pkg/tcpip/header"
	"github.com/metacubex/gvisor/pkg/tcpip/link/channel"
	"github.com/metacubex/gvisor/pkg/tcpip/network/ipv4"
	"github.com/metacubex/gvisor/pkg/tcpip/stack"
	"github.com/metacubex/gvisor/pkg/tcpip/transport/tcp"
	"github.com/metacubex/gvisor/pkg/tcpip/transport/udp"
	"github.com/metacubex/mihomo/component/resolver"
	C "github.com/metacubex/mihomo/constant"
	"github.com/miekg/dns"
)

// No host sockets or native devices. The client is a second, purely in-memory
// IPv4 stack. Only the upstream tunnel and resolver are test doubles.
type gatewayEcho struct {
	t       *testing.T
	queries atomic.Int32
	tcp     atomic.Int32
	udp     atomic.Int32
}

func (e *gatewayEcho) NatTable() C.NatTable { return nil }
func (e *gatewayEcho) HandleTCPConn(conn net.Conn, m *C.Metadata) {
	defer conn.Close()
	if m.Type != C.TUN || m.SrcIP.String() != "192.168.137.2" || m.AddrPort().String() != "203.0.113.50:443" {
		e.t.Errorf("unexpected TCP path %v -> %v", m.SourceAddrPort(), m.AddrPort())
		return
	}
	e.tcp.Add(1)
	_, _ = io.Copy(conn, conn)
}
func (e *gatewayEcho) HandleUDPPacket(p C.UDPPacket, m *C.Metadata) {
	defer p.Drop()
	if m.Type != C.TUN || m.SrcIP.String() != "192.168.137.2" || m.AddrPort().String() != "203.0.113.50:443" {
		e.t.Errorf("unexpected UDP path %v -> %v", m.SourceAddrPort(), m.AddrPort())
		return
	}
	e.udp.Add(1)
	if _, err := p.WriteBack(p.Data(), m.UDPAddr()); err != nil {
		e.t.Errorf("UDP reply: %v", err)
	}
}
func (e *gatewayEcho) ServeMsg(_ context.Context, q *dns.Msg) (*dns.Msg, error) {
	e.queries.Add(1)
	reply := new(dns.Msg).SetReply(q)
	reply.Answer = []dns.RR{&dns.A{Hdr: dns.RR_Header{Name: "phone.test.", Rrtype: dns.TypeA, Class: dns.ClassINET, Ttl: 30}, A: net.IPv4(203, 0, 113, 50)}}
	return reply, nil
}

func testPhone(t *testing.T, g *packetGateway) *stack.Stack {
	t.Helper()
	nic := channel.New(64, 1500, "")
	phone := stack.New(stack.Options{
		NetworkProtocols:   []stack.NetworkProtocolFactory{ipv4.NewProtocol},
		TransportProtocols: []stack.TransportProtocolFactory{tcp.NewProtocol, udp.NewProtocol},
	})
	if err := phone.CreateNIC(1, nic); err != nil {
		t.Fatal(err)
	}
	p := tcpip.ProtocolAddress{Protocol: ipv4.ProtocolNumber, AddressWithPrefix: tcpip.AddrFrom4([4]byte{192, 168, 137, 2}).WithPrefix()}
	if err := phone.AddProtocolAddress(1, p, stack.AddressProperties{}); err != nil {
		t.Fatal(err)
	}
	phone.SetRouteTable([]tcpip.Route{{Destination: header.IPv4EmptySubnet, NIC: 1}})
	ctx, cancel := context.WithCancel(context.Background())
	var wg sync.WaitGroup
	wg.Add(2)
	go func() {
		defer wg.Done()
		for ctx.Err() == nil {
			pkt := nic.ReadContext(ctx)
			if pkt == nil {
				return
			}
			v := pkt.ToView()
			pkt.DecRef()
			ok := g.input(v.AsSlice())
			v.Release()
			if !ok && ctx.Err() == nil {
				t.Error("generated IPv4 packet rejected")
				return
			}
		}
	}()
	go func() {
		defer wg.Done()
		b := make([]byte, 65535)
		for ctx.Err() == nil {
			n := g.output(b)
			if n < 0 {
				return
			}
			if n == 0 {
				continue
			}
			p := stack.NewPacketBuffer(stack.PacketBufferOptions{Payload: buffer.MakeWithData(b[:n])})
			nic.InjectInbound(ipv4.ProtocolNumber, p)
			p.DecRef()
		}
	}()
	t.Cleanup(func() {
		cancel()
		wg.Wait()
		phone.Close()
		nic.Close()
	})
	return phone
}

func TestGatewayRoundTrip(t *testing.T) {
	echo := &gatewayEcho{t: t}
	prev := resolver.DefaultService
	resolver.DefaultService = echo
	t.Cleanup(func() { resolver.DefaultService = prev })
	g, err := newPacketGateway(1500, echo)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(g.close)
	phone := testPhone(t, g)
	for _, proto := range []string{"tcp", "udp"} {
		for _, peer := range []string{"203.0.113.50:443", "192.168.137.1:53", "203.0.113.53:53"} {
			t.Run(proto+"/"+peer, func(t *testing.T) {
				dst := netip.MustParseAddrPort(peer)
				addr := tcpip.FullAddress{NIC: 1, Addr: tcpip.AddrFrom4(dst.Addr().As4()), Port: dst.Port()}
				ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
				defer cancel()
				var c net.Conn
				var err error
				if proto == "tcp" {
					c, err = gonet.DialContextTCP(ctx, phone, addr, ipv4.ProtocolNumber)
				} else {
					c, err = gonet.DialUDP(phone, nil, &addr, ipv4.ProtocolNumber)
				}
				if err != nil {
					t.Fatal(err)
				}
				defer c.Close()
				_ = c.SetDeadline(time.Now().Add(2 * time.Second))
				out := bytes.Repeat([]byte("hotspot"), 115)
				if dst.Port() == 53 {
					q := new(dns.Msg).SetQuestion("phone.test.", dns.TypeA)
					q.Id = 54321
					out, err = q.Pack()
					if err != nil {
						t.Fatal(err)
					}
					if proto == "tcp" {
						out = append([]byte{byte(len(out) >> 8), byte(len(out))}, out...)
					}
				}
				if _, err = c.Write(out); err != nil {
					t.Fatal(err)
				}
				if dst.Port() != 53 {
					back := make([]byte, len(out))
					if _, err := io.ReadFull(c, back); err != nil || !bytes.Equal(out, back) {
						t.Fatalf("echo mismatch %v", err)
					}
					return
				}
				back := make([]byte, 2048)
				var n int
				if proto == "tcp" {
					var size uint16
					if err := binary.Read(c, binary.BigEndian, &size); err != nil {
						t.Fatal(err)
					}
					if int(size) > len(back) {
						t.Fatal("oversized DNS response")
					}
					n, err = io.ReadFull(c, back[:size])
				} else {
					n, err = c.Read(back)
				}
				if err != nil {
					t.Fatal(err)
				}
				r := new(dns.Msg)
				if err := r.Unpack(back[:n]); err != nil || r.Id != 54321 || !r.Response || len(r.Answer) != 1 || r.Answer[0].(*dns.A).A.String() != "203.0.113.50" {
					t.Fatalf("bad DNS response %v %v", r, err)
				}
			})
		}
	}
	if echo.queries.Load() != 4 || echo.udp.Load() != 1 || echo.tcp.Load() != 1 {
		t.Fatal("unexpected ingress counts")
	}
}

func TestGatewayLifetime(t *testing.T) {
	if mihomo_gateway_open(1500) != -1 {
		t.Fatal("cannot start before the service")
	}
	if mihomo_gateway_output(nil, 65535) != -1 || mihomo_gateway_input(nil, 30) != -1 {
		t.Fatal("nil pointer accepted")
	}
	echo := &gatewayEcho{t: t}
	for _, mtu := range []int{0, 575, 65536} {
		if g, err := newPacketGateway(mtu, echo); err == nil || g != nil {
			t.Fatalf("invalid MTU %d", mtu)
		}
	}
	g, err := newPacketGateway(1500, echo)
	if err != nil {
		t.Fatal(err)
	}
	defer g.close()
	for _, p := range [][]byte{nil, {0x45}, {0x60, 0, 0, 20}, make([]byte, 65536), {0x45, 0, 0, 99, 0, 0, 0, 0, 0, 17, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1}} {
		if g.input(p) {
			t.Errorf("malformed packet accepted, len=%d", len(p))
		}
	}
	dst := make([]byte, 65535)
	start := time.Now()
	if n := g.output(dst); n != 0 || time.Since(start) > time.Second {
		t.Fatal("finite empty poll failed", n)
	}
	done := make(chan int, 1)
	go func() { done <- g.output(dst) }()
	g.close()
	select {
	case n := <-done:
		if n != -1 {
			t.Fatalf("close did not cancel read: %d", n)
		}
	case <-time.After(time.Second):
		t.Fatal("stuck after close")
	}
	if g.output(dst) != -1 || mihomo_gateway_output(unsafe.Pointer(&dst[0]), 65535) != -1 {
		t.Fatal("read after shutdown")
	}
	mihomo_gateway_close()
}

// Simulate only the wrapper's ready flag and DNS service. The custom core
// itself is never started. Verify raw packet lifetime and the exported ABI.
func TestGatewayPacketABI(t *testing.T) {
	if runningFlag.Load() {
		t.Fatal("test requires an idle process")
	}
	oldDNS := resolver.DefaultService
	t.Cleanup(func() { mihomo_gateway_close(); runningFlag.Store(false); resolver.DefaultService = oldDNS })
	runningFlag.Store(true)
	resolver.DefaultService = nil
	if mihomo_gateway_open(1500) != -1 {
		t.Fatal("opened without DNS")
	}
	echo := &gatewayEcho{t: t}
	resolver.DefaultService = echo
	if mihomo_gateway_open(1500) != 0 || mihomo_gateway_open(1500) != -1 {
		t.Fatal("expected one open")
	}
	q := new(dns.Msg).SetQuestion("phone.test.", dns.TypeA)
	q.Id = 12345
	b, err := q.Pack()
	if err != nil || len(b) != 28 {
		t.Fatal("bad test DNS message")
	}
	packet := [56]byte{0x45, 0, 0, 56, 0, 0, 0, 0, 64, 17, 0, 0, 192, 168, 137, 2, 192, 168, 137, 1, 0xc0, 0, 0, 53, 0, 36, 0, 0}
	binary.BigEndian.PutUint16(packet[10:12], ^checksum.Checksum(packet[:20], 0))
	copy(packet[28:], b)
	ptr := unsafe.Pointer(&packet[0])
	if mihomo_gateway_input(ptr, 55) != -1 || mihomo_gateway_input(ptr, 56) != 0 {
		t.Fatal("input validation")
	}
	for i := range packet {
		packet[i] = 0
	}
	dst := make([]byte, 65535)
	n := 0
	for i := 0; i < 10 && n == 0; i++ {
		n = int(mihomo_gateway_output(unsafe.Pointer(&dst[0]), 65535))
	}
	if n <= 28 || !bytes.Equal(dst[12:24], []byte{192, 168, 137, 1, 192, 168, 137, 2, 0, 53, 0xc0, 0}) {
		t.Fatalf("wrong reverse path len=%d", n)
	}
	reply := new(dns.Msg)
	if reply.Unpack(dst[28:n]) != nil || reply.Id != 12345 || len(reply.Answer) != 1 || echo.queries.Load() != 1 {
		t.Fatal("wrong DNS response")
	}
	mihomo_gateway_close()
	mihomo_gateway_close()
	if mihomo_gateway_open(1500) != 0 {
		t.Fatal("failed to reopen isolated stack")
	}
}
