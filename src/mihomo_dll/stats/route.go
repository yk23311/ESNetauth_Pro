// Added to the pinned tracker package with a Go build overlay. Only the
// counters live for the process lifetime, never addresses or connection IDs.
package statistic

import "sync/atomic"

var directBytes, proxyBytes atomic.Int64

// Pick the counter once per connection. A node's transport can itself
// contain a direct/pinned hop, so a proxy provider or group takes priority.
func routeCounter(chain, providers []string) *atomic.Int64 {
	for _, name := range providers {
		switch name {
		case "sub", "sub-delay-eth", "sub-delay-wifi", "nodes":
			return &proxyBytes
		}
	}
	for _, name := range chain {
		switch name {
		case "proxy-select", "proxy-auto", "delay-eth", "delay-wifi", "selected":
			return &proxyBytes
		}
	}
	return &directBytes
}

func RouteTotals() (int64, int64) {
	return directBytes.Load(), proxyBytes.Load()
}
