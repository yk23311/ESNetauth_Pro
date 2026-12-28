package main

import (
	"errors"
	"strings"
	"testing"
)

func TestProviderValidation(t *testing.T) {
	for _, sample := range []struct {
		text string
		want bool
	}{
		{"- {name: local, type: direct}", true},
		{"- {name: web, type: http, server: proxy.example, port: 80}", true},
		{"- {name: x, type: unknown}", false},
		{"- {name: x, type: http}", false},
		{"- {name: x, type: socks5, server: proxy.example, port: 65536}", false},
		{"- {name: a, type: direct}\n- {name: a, type: direct}", false},
		{"- {name: x, type: ss, server: proxy.example, port: 443}", false},
	} {
		if got := validateProvider([]byte("proxies:\n" + sample.text + "\n")); got != sample.want {
			t.Errorf("validateProvider(%q) returned %v", sample.text, got)
		}
	}
}

func TestControllerReleaseTimeout(t *testing.T) {
	// No socket, driver or upstream server. Simulate a delayed controller after
	// teardown, then confirm the same pending port on a subsequent stop.
	const addr = "127.0.0.1:1"
	prevProbe, prevAddr, prevError := releaseProbe, pendingCloseAddr, getLastError()
	t.Cleanup(func() {
		releaseProbe = prevProbe
		pendingCloseAddr = prevAddr
		setLastError(prevError)
	})
	pendingCloseAddr = addr
	releaseProbe = func(got string) error {
		if got != addr {
			t.Fatalf("unexpected pending controller %q", got)
		}
		return errors.New("still closing")
	}
	if mihomo_stop() == 0 || pendingCloseAddr != addr || !strings.Contains(getLastError(), "still closing") {
		t.Fatalf("timeout lost, pending=%q error=%q", pendingCloseAddr, getLastError())
	}
	releaseProbe = func(string) error { return nil }
	if mihomo_stop() != 0 || pendingCloseAddr != "" || getLastError() != "" {
		t.Fatalf("retry failed, pending=%q error=%q", pendingCloseAddr, getLastError())
	}
}
