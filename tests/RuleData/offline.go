// Offline fixtures: only parse local data and compare literals, never resolve a host.
package main

import (
	"fmt"
	"github.com/metacubex/mihomo/component/geodata/router"
	"github.com/oschwald/maxminddb-golang"
	"google.golang.org/protobuf/proto"
	"net"
	"os"
	"strings"
)

func check(e error) {
	if e != nil {
		panic(e)
	}
}
func main() {
	if len(os.Args) != 3 {
		panic("usage: offline.go GeoSite.dat geoip.metadb")
	}
	b, e := os.ReadFile(os.Args[1])
	check(e)
	var sites router.GeoSiteList
	check(proto.Unmarshal(b, &sites))
	var cn *router.GeoSite
	for _, v := range sites.Entry {
		if strings.EqualFold(v.CountryCode, "cn") {
			cn = v
			break
		}
	}
	if cn == nil {
		panic("no CN")
	}
	m, e := router.NewSuccinctMatcherGroup(cn.Domain)
	check(e)
	fmt.Println("CN domain entries:", len(cn.Domain))
	for _, host := range []string{"www.baidu.com", "s.taobao.com", "www.jd.com", "www.bilibili.com", "v.qq.com", "www.google.com", "www.youtube.com", "github.com", "example.org", "baidu.com.example.org"} {
		hit := m.ApplyDomain(host)
		fmt.Println(host, hit)
		if hit != (host == "www.baidu.com" || host == "s.taobao.com" || host == "www.jd.com" || host == "www.bilibili.com" || host == "v.qq.com") {
			panic(host)
		}
	}
	db, e := maxminddb.Open(os.Args[2])
	check(e)
	defer db.Close()
	fmt.Println("IP format:", db.Metadata.DatabaseType)
	for _, addr := range []string{"223.5.5.5", "119.29.29.29", "114.114.114.114", "8.8.8.8", "1.1.1.1"} {
		var v any
		check(db.Lookup(net.ParseIP(addr), &v))
		fmt.Println(addr, v)
		if strings.Contains(strings.ToLower(fmt.Sprint(v)), "cn") != (addr != "8.8.8.8" && addr != "1.1.1.1") {
			panic(addr)
		}
	}
	fmt.Println("PASS offline GeoSite and MMDB")
}
