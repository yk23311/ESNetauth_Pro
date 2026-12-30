package statistic

import "testing"

func TestRoute(t *testing.T) {
	for _, tt := range []struct {
		chain, provider []string
		proxy           bool
	}{
		{[]string{"DIRECT"}, nil, false},
		{[]string{"na-w-3-7", "dual-direct", "na-mode"}, []string{"na-links"}, false},
		{[]string{"main-direct"}, nil, false},
		{[]string{"link-2", "uplink"}, nil, false},
		{[]string{"primary"}, nil, false},
		{[]string{"dual-direct", "node", "proxy-select"}, []string{"", "sub"}, true},
		{[]string{"pinned", "selected"}, nil, true},
		{[]string{"dual-direct"}, []string{"sub"}, true},
		{[]string{"海外", "proxy-auto"}, nil, true},
		{[]string{"境外", "delay-wifi"}, nil, true},
	} {
		beforeD, beforeP := RouteTotals()
		counter := routeCounter(tt.chain, tt.provider)
		counter.Add(100)
		counter.Add(10)
		d, p := RouteTotals()
		d -= beforeD
		p -= beforeP
		if d+p != 110 || (p == 110) != tt.proxy {
			t.Fatalf("%v: %d / %d", tt.chain, d, p)
		}
	}
}
