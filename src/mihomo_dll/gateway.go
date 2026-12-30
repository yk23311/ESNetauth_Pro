//go:build windows && cgo && with_gvisor

package main

import "C"

import (
	"context"
	"encoding/binary"
	"errors"
	"io"
	"net/netip"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/metacubex/gvisor/pkg/buffer"
	"github.com/metacubex/gvisor/pkg/tcpip/header"
	"github.com/metacubex/gvisor/pkg/tcpip/link/channel"
	"github.com/metacubex/gvisor/pkg/tcpip/stack"
	"github.com/metacubex/mihomo/adapter/inbound"
	"github.com/metacubex/mihomo/component/resolver"
	Cconst "github.com/metacubex/mihomo/constant"
	"github.com/metacubex/mihomo/listener/sing"
	"github.com/metacubex/mihomo/listener/sing_tun"
	"github.com/metacubex/mihomo/log"
	"github.com/metacubex/mihomo/tunnel"
	tun "github.com/metacubex/sing-tun"
)

// The hotspot worker owns a separate process and policy. Only its caller
// selects the source adapter. This packet endpoint never opens a Wintun
// device, sets OS routes/DNS, or listens on a network port.
var activeGateway atomic.Pointer[packetGateway]

type packetGateway struct {
	ctx     context.Context
	cancel  context.CancelFunc
	ep      *channel.Endpoint
	ip      tun.Stack
	inputMu sync.RWMutex
	once    sync.Once
}

// sing-tun uses NewEndpoint for gVisor. Its separate raw-write fallback
// is only for bypass paths such as multicast and loopback, never guests.
type memoryTun struct{ ep *channel.Endpoint }

func (m memoryTun) NewEndpoint() (stack.LinkEndpoint, stack.NICOptions, error) {
	return m.ep, stack.NICOptions{}, nil
}
func (m memoryTun) Read([]byte) (int, error)                     { return 0, io.ErrClosedPipe }
func (m memoryTun) Write([]byte) (int, error)                    { return 0, io.ErrClosedPipe }
func (m memoryTun) WritePacket(*stack.PacketBuffer) (int, error) { return 0, io.ErrClosedPipe }
func (m memoryTun) Close() error                                 { m.ep.Close(); return nil }

var _ tun.GVisorTun = memoryTun{}

func newPacketGateway(mtu int, upstream Cconst.Tunnel) (*packetGateway, error) {
	if mtu < 576 || mtu > 65535 || upstream == nil {
		return nil, errors.New("invalid hotspot stack parameters")
	}
	handler, err := sing.NewListenerHandler(sing.ListenerConfig{
		Tunnel:    upstream,
		Type:      Cconst.TUN,
		Additions: []inbound.Addition{inbound.WithInName("ESNetauth-Hotspot")},
	})
	if err != nil {
		return nil, err
	}
	// This is the same DNS dispatch used by mihomo's TUN listener. Both
	// transports reach the worker's resolver before private-range rules.
	dns := &sing_tun.ListenerHandler{
		ListenerHandler:       handler,
		DnsAddrPorts:          []netip.AddrPort{netip.MustParseAddrPort("0.0.0.0:53")},
		DisableICMPForwarding: true,
	}
	ctx, cancel := context.WithCancel(context.Background())
	ep := channel.New(512, uint32(mtu), "")
	ip, err := tun.NewGVisor(tun.StackOptions{
		Context:     ctx,
		Tun:         memoryTun{ep},
		TunOptions:  tun.Options{MTU: uint32(mtu)},
		Handler:     dns,
		Logger:      log.SingLogger,
		UDPTimeout:  sing.UDPTimeout,
		ICMPTimeout: sing.ICMPTimeout,
	})
	if err == nil {
		err = ip.Start()
	}
	if err != nil {
		cancel()
		if ip != nil {
			_ = ip.Close()
		}
		ep.Close()
		return nil, err
	}
	return &packetGateway{ctx: ctx, cancel: cancel, ep: ep, ip: ip}, nil
}

func (g *packetGateway) close() {
	g.once.Do(func() {
		g.cancel()
		g.inputMu.Lock()
		defer g.inputMu.Unlock()
		_ = g.ip.Close()
		g.ep.Close()
	})
}

func (g *packetGateway) input(data []byte) bool {
	if len(data) < 20 || len(data) > 65535 || data[0]>>4 != 4 || int(binary.BigEndian.Uint16(data[2:])) != len(data) ||
		data[8] == 0 || (data[9] != 6 && data[9] != 17) {
		return false
	}
	if ihl := int(data[0]&15) * 4; ihl < 20 || ihl >= len(data) {
		return false
	}
	src := netip.AddrFrom4([4]byte(data[12:16]))
	dst := netip.AddrFrom4([4]byte(data[16:20]))
	if !src.IsGlobalUnicast() || !dst.IsGlobalUnicast() {
		return false
	}

	g.inputMu.RLock()
	defer g.inputMu.RUnlock()
	if g.ctx.Err() != nil {
		return false
	}
	// MakeWithData copies into Go-owned storage before the ABI returns.
	pkt := stack.NewPacketBuffer(stack.PacketBufferOptions{Payload: buffer.MakeWithData(data), IsForwardedPacket: true})
	defer pkt.DecRef()
	g.ep.InjectInbound(header.IPv4ProtocolNumber, pkt)
	return true
}

func (g *packetGateway) output(dst []byte) int {
	if len(dst) < 20 || g.ctx.Err() != nil {
		return -1
	}
	p := g.ep.Read()
	if p == nil {
		ctx, cancel := context.WithTimeout(g.ctx, 75*time.Millisecond)
		p = g.ep.ReadContext(ctx)
		cancel()
	}
	if p == nil {
		if g.ctx.Err() != nil {
			return -1
		}
		return 0
	}
	defer p.DecRef()
	if p.Size() > len(dst) || g.ctx.Err() != nil {
		return -1
	}
	n := 0
	for _, part := range p.AsSlices() {
		n += copy(dst[n:], part)
	}
	return n
}

// Keep panics inside Go instead of unwinding a foreign caller.
func guardGatewayABI(result *C.int) {
	if recover() != nil {
		*result = -1
	}
}

//export mihomo_gateway_open
func mihomo_gateway_open(mtu C.int) (rc C.int) {
	defer guardGatewayABI(&rc)
	stateMu.Lock()
	defer stateMu.Unlock()
	if !runningFlag.Load() || activeGateway.Load() != nil || resolver.DefaultService == nil {
		return -1
	}
	g, err := newPacketGateway(int(mtu), tunnel.Tunnel)
	if err != nil {
		return -1
	}
	activeGateway.Store(g)
	return 0
}

//export mihomo_gateway_input
func mihomo_gateway_input(data unsafe.Pointer, length C.int) (rc C.int) {
	defer guardGatewayABI(&rc)
	g := activeGateway.Load()
	if g == nil || data == nil || length < 20 || length > 65535 || !g.input(unsafe.Slice((*byte)(data), int(length))) {
		return -1
	}
	return 0
}

//export mihomo_gateway_output
func mihomo_gateway_output(data unsafe.Pointer, capacity C.int) (rc C.int) {
	defer guardGatewayABI(&rc)
	g := activeGateway.Load()
	if g == nil || data == nil || capacity < 20 {
		return -1
	}
	if capacity > 65535 {
		capacity = 65535
	}
	return C.int(g.output(unsafe.Slice((*byte)(data), int(capacity))))
}

//export mihomo_gateway_close
func mihomo_gateway_close() {
	defer func() { _ = recover() }()
	stateMu.Lock()
	defer stateMu.Unlock()
	if g := activeGateway.Swap(nil); g != nil {
		g.close()
	}
}
