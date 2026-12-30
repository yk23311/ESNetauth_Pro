package main

/*
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>

static INIT_ONCE g_err_fls_once = INIT_ONCE_STATIC_INIT;
static DWORD g_err_fls_index = FLS_OUT_OF_INDEXES;
static char g_mihomo_version[128];

static void c_copy_utf8_trunc(char* dst, int cap, const char* src, int src_len) {
	if (dst == NULL || cap <= 0) {
		return;
	}
	if (src == NULL || src_len <= 0) {
		dst[0] = '\0';
		return;
	}
	int n = src_len;
	if (n >= cap) {
		n = cap - 1;
		while (n > 0 && (((unsigned char)src[n] & 0xC0u) == 0x80u)) {
			--n;
		}
	}
	if (n > 0) {
		memcpy(dst, src, (size_t)n);
	}
	dst[n] = '\0';
}

static VOID WINAPI c_fls_free(PVOID data) {
	free(data);
}

static BOOL CALLBACK c_init_err_fls(PINIT_ONCE once, PVOID param, PVOID* ctx) {
	(void)once;
	(void)param;
	(void)ctx;
	g_err_fls_index = FlsAlloc(c_fls_free);
	return TRUE;
}

static const char* c_copy_to_tls_err(const char* src, int src_len) {
	InitOnceExecuteOnce(&g_err_fls_once, c_init_err_fls, NULL, NULL);
	if (g_err_fls_index == FLS_OUT_OF_INDEXES) {
		return "";
	}
	char* buf = (char*)FlsGetValue(g_err_fls_index);
	if (buf == NULL) {
		buf = (char*)malloc(1024);
		if (buf == NULL) {
			return "";
		}
		if (!FlsSetValue(g_err_fls_index, buf)) {
			free(buf);
			return "";
		}
	}
	c_copy_utf8_trunc(buf, 1024, src, src_len);
	return buf;
}

static void c_set_version(const char* src, int src_len) {
	c_copy_utf8_trunc(g_mihomo_version, (int)sizeof(g_mihomo_version), src, src_len);
}

static const char* c_get_version(void) {
	return g_mihomo_version;
}
*/
import "C"

import (
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/metacubex/chi"
	mhttp "github.com/metacubex/http"
	"github.com/metacubex/mihomo/adapter/outbound"
	"github.com/metacubex/mihomo/common/structure"
	"github.com/metacubex/mihomo/component/esnloop"
	esnquality "github.com/metacubex/mihomo/component/esnquality"
	"github.com/metacubex/mihomo/component/resolver"
	Cconst "github.com/metacubex/mihomo/constant"
	P "github.com/metacubex/mihomo/constant/provider"
	"github.com/metacubex/mihomo/dns"
	"github.com/metacubex/mihomo/hub/executor"
	"github.com/metacubex/mihomo/hub/route"
	"github.com/metacubex/mihomo/listener"
	LC "github.com/metacubex/mihomo/listener/config"
	"github.com/metacubex/mihomo/log"
	"github.com/metacubex/mihomo/ntp/ntp"
	"github.com/metacubex/mihomo/tunnel"
	"github.com/metacubex/mihomo/tunnel/statistic"

	"github.com/sirupsen/logrus"
	"go.yaml.in/yaml/v3"
)

const maxLogFileBytes int64 = 5 * 1024 * 1024

type syncLogWriter struct {
	mu      sync.Mutex
	f       *os.File
	path    string
	written int64
}

func (w *syncLogWriter) rotateLocked() {
	if w.path == "" {
		return
	}
	if w.f != nil {
		_ = w.f.Sync()
		_ = w.f.Close()
		w.f = nil
	}
	backup := w.path + ".1"
	_ = os.Remove(backup)
	_ = os.Rename(w.path, backup)
	f, err := os.OpenFile(w.path, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o644)
	if err == nil {
		w.f = f
		w.written = 0
	}
}

func (w *syncLogWriter) Write(p []byte) (int, error) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.f == nil {
		return len(p), nil
	}
	if w.written+int64(len(p)) > maxLogFileBytes && w.written > 0 {
		w.rotateLocked()
		if w.f == nil {
			return len(p), nil
		}
	}
	n, err := w.f.Write(p)
	w.written += int64(n)
	return n, err
}

func (w *syncLogWriter) SetFile(path string) error {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.f != nil {
		_ = w.f.Sync()
		_ = w.f.Close()
		w.f = nil
	}
	w.path = ""
	w.written = 0
	if path == "" {
		return nil
	}
	if dir := filepath.Dir(path); dir != "" && dir != "." {
		if err := os.MkdirAll(dir, 0o755); err != nil {
			return err
		}
	}
	var curSize int64
	if info, err := os.Stat(path); err == nil {
		if info.Size() >= maxLogFileBytes {
			backup := path + ".1"
			_ = os.Remove(backup)
			_ = os.Rename(path, backup)
		} else {
			curSize = info.Size()
		}
	}
	f, err := os.OpenFile(path, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0o644)
	if err != nil {
		return err
	}
	w.f = f
	w.path = path
	w.written = curSize
	return nil
}

func (w *syncLogWriter) Sync() {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.f != nil {
		_ = w.f.Sync()
	}
}

var (
	stateMu              sync.Mutex
	errMu                sync.Mutex
	runningFlag          atomic.Bool
	lastErrorStr         string
	activeControllerAddr string
	pendingCloseAddr     string
	controllerActive     bool
	logSink              = &syncLogWriter{}
)

func init() {
	// Populate static version string once at DLL init.
	ver := Cconst.Version
	if ver == "" {
		ver = "unknown"
	}
	setCVersion(ver)

	// Default logrus output to our synchronized writer (discard until a log file is configured),
	// avoiding writes to an unattached stdout in WinExe GUI processes.
	logrus.SetOutput(logSink)

	// Block dangerous host-process endpoints (/restart and /upgrade) on ExternalController
	// without enabling route.SetEmbedMode(true), which would also disable PATCH /configs.
	route.Register(func(r chi.Router) {
		blocked := func(w mhttp.ResponseWriter, _ *mhttp.Request) {
			w.Header().Set("Content-Type", "application/json")
			w.WriteHeader(mhttp.StatusForbidden)
			_, _ = w.Write([]byte(`{"message":"disabled in in-process DLL mode"}`))
		}
		r.HandleFunc("/restart", blocked)
		r.HandleFunc("/restart/", blocked)
		r.HandleFunc("/restart/*", blocked)
		r.HandleFunc("/upgrade", blocked)
		r.HandleFunc("/upgrade/", blocked)
		r.HandleFunc("/upgrade/*", blocked)
	})
}

func setCVersion(ver string) {
	if len(ver) == 0 {
		C.c_set_version(nil, 0)
		return
	}
	b := []byte(ver)
	C.c_set_version((*C.char)(unsafe.Pointer(&b[0])), C.int(len(b)))
}

func setLastError(msg string) {
	errMu.Lock()
	defer errMu.Unlock()
	lastErrorStr = msg
}

func getLastError() string {
	errMu.Lock()
	defer errMu.Unlock()
	return lastErrorStr
}

func normalizeProbeAddr(addr string) (string, error) {
	host, port, err := net.SplitHostPort(addr)
	if err != nil {
		return "", err
	}
	switch strings.TrimSpace(host) {
	case "", "0.0.0.0", "*":
		host = "127.0.0.1"
	case "::", "[::]":
		host = "::1"
	}
	return net.JoinHostPort(host, port), nil
}

func waitControllerReady(addr string, secret string, timeout time.Duration) error {
	probeAddr, err := normalizeProbeAddr(addr)
	if err != nil {
		return fmt.Errorf("invalid external-controller address %q: %w", addr, err)
	}
	url := fmt.Sprintf("http://%s/version", probeAddr)
	client := &http.Client{
		Timeout: 250 * time.Millisecond,
		Transport: &http.Transport{
			Proxy:             nil,
			DisableKeepAlives: true,
			DialContext: (&net.Dialer{
				Timeout: 150 * time.Millisecond,
			}).DialContext,
		},
	}

	deadline := time.Now().Add(timeout)
	var lastErr error
	httpMismatchCount := 0
	for {
		req, reqErr := http.NewRequest(http.MethodGet, url, nil)
		if reqErr != nil {
			return reqErr
		}
		if secret != "" {
			req.Header.Set("Authorization", "Bearer "+secret)
		}
		resp, doErr := client.Do(req)
		if doErr == nil {
			body, _ := io.ReadAll(io.LimitReader(resp.Body, 4096))
			_ = resp.Body.Close()
			if resp.StatusCode == http.StatusOK {
				var verResp struct {
					Version string `json:"version"`
				}
				if json.Unmarshal(body, &verResp) == nil && verResp.Version != "" {
					// HTTP 200 with valid JSON confirms route.start stored httpServer and is serving.
					return nil
				}
				lastErr = fmt.Errorf("unexpected /version payload from %s (port may be occupied by another process)", probeAddr)
			} else {
				lastErr = fmt.Errorf("unexpected HTTP %d from %s/version (port may be occupied by another process)", resp.StatusCode, probeAddr)
			}
			httpMismatchCount++
			if httpMismatchCount >= 4 {
				return lastErr
			}
		} else {
			lastErr = doErr
		}
		if time.Now().After(deadline) {
			if lastErr != nil {
				return lastErr
			}
			return fmt.Errorf("timed out waiting for %s", probeAddr)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

// Kept separate for the offline shutdown-timeout test.
var releaseProbe = func(addr string) error {
	l, err := net.Listen("tcp", addr)
	if err != nil {
		return err
	}
	return l.Close()
}

func waitTCPClosed(addr string, timeout time.Duration) error {
	if addr == "" {
		return nil
	}
	deadline := time.Now().Add(timeout)
	for {
		err := releaseProbe(addr)
		if err == nil {
			// Allow route.start goroutine to finish setting httpServer = nil and exiting.
			time.Sleep(10 * time.Millisecond)
			return nil
		}
		if time.Now().After(deadline) {
			return fmt.Errorf("controller %s shutdown not confirmed: %w", addr, err)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

// Keep the address until port release has actually been observed. A subsequent
// stop can confirm release without running the upstream teardown twice.
func confirmControllerClosed() error {
	if err := waitTCPClosed(pendingCloseAddr, 1500*time.Millisecond); err != nil {
		setLastError(err.Error())
		return err
	}
	pendingCloseAddr = ""
	return nil
}

func stopLocked() error {
	// 1) Suspend tunnel so no new connections are routed.
	tunnel.OnSuspend()

	// 2) Close all active tracked connections.
	if statistic.DefaultManager != nil {
		statistic.DefaultManager.Range(func(c statistic.Tracker) bool {
			_ = c.Close()
			return true
		})
	}

	// 3) Tear down all proxy / inbound / TUN / tunnel listeners.
	//    ReCreateTun(Enable: false) also resets listener.LastTunConf so subsequent starts
	//    with TUN enabled will recreate the TUN adapter cleanly.
	listener.PatchInboundListeners(map[string]Cconst.InboundListener{}, tunnel.Tunnel, true)
	listener.ReCreateHTTP(0, tunnel.Tunnel)
	listener.ReCreateSocks(0, tunnel.Tunnel)
	listener.ReCreateRedir(0, tunnel.Tunnel)
	listener.ReCreateTProxy(0, tunnel.Tunnel)
	listener.ReCreateMixed(0, tunnel.Tunnel)
	listener.ReCreateShadowSocks("", tunnel.Tunnel)
	listener.ReCreateVmess("", tunnel.Tunnel)
	listener.ReCreateTuic(LC.TuicServer{Enable: false}, tunnel.Tunnel)
	listener.ReCreateTun(LC.Tun{Enable: false}, tunnel.Tunnel)
	listener.PatchTunnel(nil, tunnel.Tunnel)

	// 4) Tear down DNS and NTP services.
	dns.ReCreateServer("", nil, nil)
	ntp.ReCreateNTPService("", 0, "", nil, false)

	// 5) Detach and close proxies, proxy providers, rule providers & clear routing rules.
	oldProxies, oldProviders := tunnel.UpdateProxies(map[string]Cconst.Proxy{}, map[string]P.ProxyProvider{})
	for _, px := range oldProxies {
		if px != nil {
			_ = px.Close()
		}
	}
	for _, pv := range oldProviders {
		if closer, ok := pv.(io.Closer); ok {
			_ = closer.Close()
		}
	}
	_, _, oldRuleProviders := tunnel.UpdateRules(nil, nil, nil)
	for _, rpv := range oldRuleProviders {
		if closer, ok := rpv.(io.Closer); ok {
			_ = closer.Close()
		}
	}

	// 6) Stop ExternalController HTTP/TLS/Unix/Pipe servers and wait until TCP port is released.
	prevAddr := activeControllerAddr
	wasControllerActive := controllerActive
	activeControllerAddr = ""
	controllerActive = false
	if wasControllerActive || prevAddr != "" {
		route.ReCreateServer(&route.Config{})
		pendingCloseAddr = prevAddr
	}

	// 7) Run upstream shutdown (TUN cleanup, fake-ip pool persist, shutdown log),
	//    then clear resolver global references so old DNS/fake-ip state is not retained.
	executor.Shutdown()
	resolver.DefaultResolver = nil
	resolver.DefaultHostMapper = nil
	resolver.DefaultService = nil
	resolver.ProxyServerHostResolver = nil
	resolver.DirectHostResolver = nil

	tunnel.OnSuspend()
	logSink.Sync()
	runtime.GC()

	runningFlag.Store(false)
	return confirmControllerClosed()
}

//export mihomo_set_log_file
func mihomo_set_log_file(logPath *C.char) (rc C.int) {
	defer func() {
		if r := recover(); r != nil {
			setLastError(fmt.Sprintf("mihomo_set_log_file panic: %v", r))
			rc = 1
		}
	}()

	var path string
	if logPath != nil {
		path = strings.TrimSpace(C.GoString(logPath))
	}
	if err := logSink.SetFile(path); err != nil {
		setLastError(fmt.Sprintf("open log file failed: %v", err))
		return 1
	}
	return 0
}

// Use the same option types and decoder as mihomo v1.19.35 adapter.ParseProxy.
// Stop before calling any outbound constructor (some can start background
// tasks or access files). Newly added provider types require review here.
func providerOptions(kind string) any {
	switch kind {
	case "ss":
		return new(outbound.ShadowSocksOption)
	case "ssr":
		return new(outbound.ShadowSocksROption)
	case "socks5":
		return new(outbound.Socks5Option)
	case "http":
		return new(outbound.HttpOption)
	case "vmess":
		return new(outbound.VmessOption)
	case "vless":
		return new(outbound.VlessOption)
	case "snell":
		return new(outbound.SnellOption)
	case "trojan":
		return new(outbound.TrojanOption)
	case "hysteria":
		return new(outbound.HysteriaOption)
	case "hysteria2":
		return new(outbound.Hysteria2Option)
	case "wireguard":
		return new(outbound.WireGuardOption)
	case "tuic":
		return new(outbound.TuicOption)
	case "shadowquic":
		return new(outbound.ShadowQuicOption)
	case "gost-relay":
		return new(outbound.GostRelayOption)
	case "direct":
		return new(outbound.DirectOption)
	case "dns":
		return new(outbound.DnsOption)
	case "reject":
		return new(outbound.RejectOption)
	case "rematch":
		return new(outbound.RematchOption)
	case "ssh":
		return new(outbound.SshOption)
	case "mieru":
		return new(outbound.MieruOption)
	case "anytls":
		return new(outbound.AnyTLSOption)
	case "sudoku":
		return new(outbound.SudokuOption)
	case "masque":
		return new(outbound.MasqueOption)
	case "trusttunnel":
		return new(outbound.TrustTunnelOption)
	case "openvpn":
		return new(outbound.OpenVPNOption)
	default:
		return nil // optional upstream builds (tailscale, zerotier, easytier) are not enabled
	}
}

func validateProvider(raw []byte) bool {
	var doc struct{ Proxies []map[string]any }
	if err := yaml.Unmarshal(raw, &doc); err != nil || len(doc.Proxies) == 0 {
		return false
	}
	decoder := structure.NewDecoder(structure.Option{
		TagName: "proxy", WeaklyTypedInput: true, KeyReplacer: structure.DefaultKeyReplacer,
	})
	seen := make(map[string]bool, len(doc.Proxies))
	for _, node := range doc.Proxies {
		name, _ := node["name"].(string)
		kind, _ := node["type"].(string)
		options := providerOptions(kind)
		if options == nil || strings.TrimSpace(name) == "" || seen[name] || decoder.Decode(node, options) != nil {
			return false
		}
		seen[name] = true
		if port, ok := node["port"]; ok {
			if n, err := strconv.Atoi(fmt.Sprint(port)); err != nil || n < 1 || n > 65535 {
				return false
			}
		}
		if server, ok := node["server"]; ok {
			if s, valid := server.(string); !valid || strings.TrimSpace(s) == "" {
				return false
			}
		}
	}
	return true
}

// Validate the same standalone provider that the core will read, without
// constructing outbound connections, listeners, or health checks. Never
// include parser output in lastErrorStr: it may contain subscription secrets.
//
//export mihomo_validate_provider
func mihomo_validate_provider(provider *C.char) (rc C.int) {
	defer func() {
		if recover() != nil {
			rc = 1
		}
	}()
	if provider == nil || !validateProvider([]byte(C.GoString(provider))) {
		return 1
	}
	return 0
}

//export mihomo_cancel_delay
func mihomo_cancel_delay() {
	esnquality.CancelManual()
}

//export mihomo_connections
func mihomo_connections(dst *C.char, capacity C.int) (size C.int) {
	defer func() {
		if recover() != nil {
			size = -1
		}
	}()
	if !runningFlag.Load() {
		return -1
	}
	rows := make([]map[string]any, 0)
	statistic.DefaultManager.Range(func(tr statistic.Tracker) bool {
		item := tr.Info()
		m := item.Metadata
		if m == nil {
			return true
		}
		host := statistic.HostOnly(m.Host)
		if host == "" {
			host = statistic.HostOnly(m.SniffHost)
		}
		ip := ""
		if m.DstIP.IsValid() {
			ip = m.DstIP.WithZone("").String()
		}
		meta := map[string]any{
			"process": statistic.ExeName(m.Process, m.ProcessPath), "network": m.NetWork.String(),
			"host": host, "destinationIP": ip, "destinationPort": m.DstPort,
		}
		rule := statistic.HostOnly(item.Rule)
		payload := ""
		switch rule {
		case "GeoSite", "GeoIP", "Domain", "DomainSuffix":
			payload = statistic.HostOnly(item.RulePayload)
		}
		rows = append(rows, map[string]any{
			"id": tr.ID(), "metadata": meta, "start": item.Start,
			"chains": statistic.PanelChain(item.Chain), "providerChains": statistic.PanelChain(item.ProviderChain),
			"upload": item.UploadTotal.Load(), "download": item.DownloadTotal.Load(),
			"rule": rule, "rulePayload": payload,
		})
		return len(rows) <= 20000
	})
	if len(rows) > 20000 {
		return -1
	}
	b, err := json.Marshal(map[string]any{"connections": rows})
	if err != nil || len(b) > 8<<20 {
		return -1
	}
	if dst != nil && int(capacity) > len(b) {
		buf := unsafe.Slice((*byte)(unsafe.Pointer(dst)), len(b)+1)
		copy(buf, b)
		buf[len(b)] = 0
	}
	return C.int(len(b))
}

//export mihomo_loop_stats
func mihomo_loop_stats(blocked, lastUnix *C.longlong) {
	n, t := esnloop.Stats()
	if blocked != nil && lastUnix != nil {
		*blocked = C.longlong(n)
		*lastUnix = C.longlong(t)
	}
}

//export mihomo_route_totals
func mihomo_route_totals(direct, proxied *C.longlong) {
	d, p := statistic.RouteTotals()
	if direct != nil && proxied != nil {
		*direct = C.longlong(d)
		*proxied = C.longlong(p)
	}
}

//export mihomo_start
func mihomo_start(homeDir *C.char, configPath *C.char) (rc C.int) {
	stateMu.Lock()
	defer stateMu.Unlock()

	defer func() {
		if r := recover(); r != nil {
			setLastError(fmt.Sprintf("mihomo_start panic: %v", r))
			stopLocked()
			rc = 1
		}
		if rc != 0 && pendingCloseAddr != "" {
			rc = 2 // failed startup also needs another stop confirmation
		}
	}()

	if runningFlag.Load() {
		setLastError("mihomo core is already running")
		return 1
	}
	if confirmControllerClosed() != nil {
		return 1
	}

	var cfgPath string
	if configPath != nil {
		cfgPath = strings.TrimSpace(C.GoString(configPath))
	}
	if cfgPath == "" {
		setLastError("configPath is empty")
		return 1
	}
	absCfg, err := filepath.Abs(cfgPath)
	if err != nil {
		setLastError(fmt.Sprintf("resolve configPath failed: %v", err))
		return 1
	}

	var hDir string
	if homeDir != nil {
		hDir = strings.TrimSpace(C.GoString(homeDir))
	}
	if hDir == "" {
		hDir = filepath.Dir(absCfg)
	}
	absHome, err := filepath.Abs(hDir)
	if err != nil {
		setLastError(fmt.Sprintf("resolve homeDir failed: %v", err))
		return 1
	}

	if err := os.MkdirAll(absHome, 0o755); err != nil {
		setLastError(fmt.Sprintf("create homeDir failed: %v", err))
		return 1
	}

	if _, err := os.Stat(absCfg); err != nil {
		setLastError(fmt.Sprintf("config file not accessible: %v", err))
		return 1
	}

	Cconst.SetHomeDir(absHome)
	Cconst.SetConfig(absCfg)

	cfg, err := executor.ParseWithPath(absCfg)
	if err != nil {
		setLastError(fmt.Sprintf("parse config failed: %v", err))
		return 1
	}

	ctrlAddr := strings.TrimSpace(cfg.Controller.ExternalController)

	// Pre-check that the ExternalController TCP port is not already occupied before
	// starting listeners or spawning the async route.start goroutine.
	if ctrlAddr != "" {
		if probeL, listenErr := net.Listen("tcp", ctrlAddr); listenErr != nil {
			setLastError(fmt.Sprintf("external-controller %s port already in use: %v", ctrlAddr, listenErr))
			return 1
		} else {
			_ = probeL.Close()
		}
	}

	log.Infoln("Mihomo %s (in-process DLL) starting with config: %s", Cconst.Version, absCfg)

	// Apply core config (inbounds, TUN, DNS, providers, rules) BEFORE starting the async
	// ExternalController goroutine so inbound/TUN validation failures cannot race with route.start.
	executor.ApplyConfig(cfg, true)

	// Verify mixed-port bound if requested.
	if cfg.General != nil && cfg.General.MixedPort > 0 {
		ports := listener.GetPorts()
		if ports == nil || ports.MixedPort != cfg.General.MixedPort {
			setLastError(fmt.Sprintf("failed to bind mixed-port %d", cfg.General.MixedPort))
			stopLocked()
			return 1
		}
	}

	// Verify TUN actually started if requested (upstream ReCreateTun only logs errors).
	if cfg.General != nil && cfg.General.Tun.Enable && !listener.GetTunConf().Enable {
		setLastError("failed to start TUN adapter (check administrator privileges and Wintun driver policy)")
		stopLocked()
		return 1
	}

	// Start ExternalController only after inbound & TUN validation succeeds.
	hasController := ctrlAddr != "" ||
		strings.TrimSpace(cfg.Controller.ExternalControllerTLS) != "" ||
		strings.TrimSpace(cfg.Controller.ExternalControllerUnix) != "" ||
		strings.TrimSpace(cfg.Controller.ExternalControllerPipe) != ""

	if hasController {
		// Record activeControllerAddr/controllerActive BEFORE spawning route.ReCreateServer
		// so panic recovery or failure cleanup always tears down the controller.
		activeControllerAddr = ctrlAddr
		controllerActive = true

		if cfg.Controller.ExternalUI != "" {
			route.SetUIPath(cfg.Controller.ExternalUI)
		}
		route.ReCreateServer(&route.Config{
			Addr:           ctrlAddr,
			TLSAddr:        cfg.Controller.ExternalControllerTLS,
			UnixAddr:       cfg.Controller.ExternalControllerUnix,
			PipeAddr:       cfg.Controller.ExternalControllerPipe,
			RoutingMark:    cfg.Controller.ExternalControllerRoutingMark,
			Secret:         cfg.Controller.Secret,
			Certificate:    cfg.TLS.Certificate,
			PrivateKey:     cfg.TLS.PrivateKey,
			ClientAuthType: cfg.TLS.ClientAuthType,
			ClientAuthCert: cfg.TLS.ClientAuthCert,
			EchKey:         cfg.TLS.EchKey,
			DohServer:      cfg.Controller.ExternalDohServer,
			IsDebug:        cfg.General != nil && cfg.General.LogLevel == log.DEBUG,
			Cors: route.Cors{
				AllowOrigins:        cfg.Controller.Cors.AllowOrigins,
				AllowPrivateNetwork: cfg.Controller.Cors.AllowPrivateNetwork,
			},
		})

		// Verify ExternalController is actually serving our instance via authenticated GET /version.
		if ctrlAddr != "" {
			if err := waitControllerReady(ctrlAddr, cfg.Controller.Secret, 2500*time.Millisecond); err != nil {
				setLastError(fmt.Sprintf("external-controller %s failed to listen: %v", ctrlAddr, err))
				stopLocked()
				return 1
			}
		}
	}

	// Mark running only after all startup checks have succeeded.
	runningFlag.Store(true)
	setLastError("")
	logSink.Sync()
	return 0
}

//export mihomo_stop
func mihomo_stop() (rc C.int) {
	stateMu.Lock()
	defer stateMu.Unlock()

	defer func() {
		if r := recover(); r != nil {
			setLastError(fmt.Sprintf("mihomo_stop panic: %v", r))
			runningFlag.Store(false)
			rc = 1
		}
	}()

	if !runningFlag.Load() && !controllerActive && activeControllerAddr == "" {
		if confirmControllerClosed() != nil {
			return 1
		}
		setLastError("")
		return 0
	}

	if stopLocked() != nil {
		return 1
	}
	setLastError("")
	return 0
}

//export mihomo_is_running
func mihomo_is_running() C.int {
	if runningFlag.Load() {
		return 1
	}
	return 0
}

//export mihomo_copy_last_error
func mihomo_copy_last_error(buf *C.char, cap C.int) C.int {
	msg := getLastError()
	n := len(msg)
	if buf != nil && cap > 0 {
		if n == 0 {
			C.c_copy_utf8_trunc(buf, cap, nil, 0)
		} else {
			b := []byte(msg)
			C.c_copy_utf8_trunc(buf, cap, (*C.char)(unsafe.Pointer(&b[0])), C.int(n))
		}
	}
	return C.int(n)
}

//export mihomo_last_error
func mihomo_last_error() *C.char {
	msg := getLastError()
	if len(msg) == 0 {
		return C.c_copy_to_tls_err(nil, 0)
	}
	b := []byte(msg)
	return C.c_copy_to_tls_err((*C.char)(unsafe.Pointer(&b[0])), C.int(len(b)))
}

//export mihomo_version
func mihomo_version() *C.char {
	return C.c_get_version()
}

func main() {}
