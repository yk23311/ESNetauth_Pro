package statistic

import (
	"strings"
	"testing"
)

func TestMinimizedConnection(t *testing.T) {
	if ExeName("", "C:\\Users\\Sample\\Music\\cloudmusic.exe") != "cloudmusic.exe" ||
		ExeName("/Users/sample/player", "") != "player" {
		t.Fatal("process name")
	}
	if HostOnly("music.163.com") != "music.163.com" || HostOnly("https://user:pw@example.com/?token=abc") != "" ||
		HostOnly("music.test#frag") != "" || HostOnly("a\nb") != "" || HostOnly(strings.Repeat("z", 1024)) != "" {
		t.Fatal("host must have no path or credentials")
	}
	parts := PanelChain([]string{"node?token=abc", "na-e-2-3", "dual-direct", "proxy-select", "sub"})
	if strings.Join(parts, ",") != "na-e-2-3,dual-direct,proxy-select,sub" {
		t.Fatal(parts)
	}
}
