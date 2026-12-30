// The desktop API only gets fields needed to classify and display a connection.
// Never return source addresses, process paths, inbound users, or provider labels.
package statistic

import (
	"strings"
	"unicode"
)

func ExeName(name, path string) string {
	if name == "" {
		name = path
	}
	name = name[strings.LastIndexAny(name, "/\\")+1:]
	if len(name) > 768 || strings.IndexFunc(name, unicode.IsControl) >= 0 || strings.ContainsAny(name, "@?#:=") {
		return ""
	}
	return name
}

func HostOnly(s string) string {
	if len(s) > 254 {
		return ""
	}
	for _, r := range s {
		if r != '.' && r != '_' && r != '-' && !unicode.IsLetter(r) && !unicode.IsDigit(r) {
			return ""
		}
	}
	return s
}

func PanelChain(chain []string) []string {
	var out []string
	for _, n := range chain {
		switch n {
		case "DIRECT", "dual-direct", "eth-direct", "wifi-direct", "na-windows-direct", "na-primary-direct", "main-direct",
			"na-links", "sub", "sub-delay-wifi", "sub-delay-eth", "nodes", "proxy-select", "proxy-auto", "delay-eth", "delay-wifi", "selected":
			out = append(out, n)
		default:
			if len(n) < 32 && (strings.HasPrefix(n, "na-e-") || strings.HasPrefix(n, "na-w-") || strings.HasPrefix(n, "na-o-")) {
				if strings.Trim(n[5:], "0123456789-") == "" {
					out = append(out, n)
				}
			}
		}
	}
	return out
}
