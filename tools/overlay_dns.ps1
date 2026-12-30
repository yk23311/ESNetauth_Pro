# Apply only to the pinned source in the build overlay. No upstream files are edited.
function Add-EsnDnsOverlay {
    param(
        [Parameter(Mandatory)][string]$MihomoSrc,
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$StageDir,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Replace
    )
    function Edit-EsnDnsSource([string]$body,[string]$needle,[string]$replacement) {
        $needle = $needle.Replace("`r`n","`n")
        if ($body.IndexOf($needle,[StringComparison]::Ordinal) -lt 0 -or
            $body.IndexOf($needle,[StringComparison]::Ordinal) -ne $body.LastIndexOf($needle,[StringComparison]::Ordinal)) {
            throw "国内 DNS 补丁与内核源码不匹配，请核对 $needle"
        }
        $body.Replace($needle,$replacement.Replace("`r`n","`n"))
    }
    $Replace[(Join-Path $MihomoSrc 'component\esndns\resolver.go')] = Join-Path $RepoRoot 'src\mihomo_dll\domestic\resolver.go'
    $import = 'import (' + "`n" + '"github.com/metacubex/mihomo/component/esndns"'
    $resolver = Join-Path $MihomoSrc 'dns\resolver.go'
    $body = [IO.File]::ReadAllText($resolver).Replace("`r`n","`n")
    $body = Edit-EsnDnsSource $body 'import (' $import
    $body = Edit-EsnDnsSource $body 'type Resolver struct {' @'
type Resolver struct {
	esnRoutes map[string]*esndns.Policy
'@
    # Resolve policy before entering the generic cache and background retries.
    # Only application-tagged pools own their exchange and duplicate suppression.
    $body = Edit-EsnDnsSource $body 'continueFetch := false' @'
	clients := r.matchPolicy(m)
	if len(clients)==0 { clients=r.main }
	if len(clients)==1 {
		if domestic, ok:=clients[0].(*esndns.Policy); ok {
			return domestic.ExchangeContext(ctx,m)
		}
	}
	continueFetch := false
'@
    $body = Edit-EsnDnsSource $body 'r.cache.Clear()' @'
	r.cache.Clear()
	for _, c := range r.esnRoutes { c.ClearCache() }
'@
    $body = Edit-EsnDnsSource $body 'func NewResolver(config Config) (rs Resolvers) {' @'
func NewResolver(config Config) (rs Resolvers) {
	esnRoutes := map[string]*esndns.Policy{}
	domestic := func(servers []NameServer, raw []dnsClient) []dnsClient {
		if (len(servers)!=2 && len(servers)!=3) || len(servers)!=len(raw) { return raw }
		key := servers[0].ProxyName
		clients := make([]esndns.Client,0,len(raw))
		for i, ns := range servers {
			doh,ok := raw[i].(*dnsOverHTTPS)
			if !ok || !doh.esn || ns.ProxyName!=servers[0].ProxyName || ns.ProxyAdapter!=nil { return raw }
			key+="\x00"+ns.Addr
			clients=append(clients,doh)
		}
		p:=esnRoutes[key]
		if p==nil { p=esndns.New(clients); esnRoutes[key]=p }
		return []dnsClient{p}
	}
'@
    $body = Edit-EsnDnsSource $body 'transform(config.Default, nil)' 'domestic(config.Default,transform(config.Default, nil))'
    $body = Edit-EsnDnsSource $body "result = append(result, dc)`n`t`t}`n`t`treturn" @'
result = append(result, dc)
		}
		return domestic(nameserver, result)
'@
    $body = Edit-EsnDnsSource $body 'r.defaultResolver = defaultResolver' @'
r.defaultResolver = defaultResolver
	r.esnRoutes = esnRoutes
'@
    $Replace[$resolver] = Join-Path $StageDir 'dns-resolver.txt'
    [IO.File]::WriteAllText($Replace[$resolver],$body,[Text.UTF8Encoding]::new($false))

    $doh = Join-Path $MihomoSrc 'dns\doh.go'
    $body = [IO.File]::ReadAllText($doh).Replace("`r`n","`n")
    $body = Edit-EsnDnsSource $body 'import (' $import
    $body = Edit-EsnDnsSource $body 'type dnsOverHTTPS struct {' @'
type dnsOverHTTPS struct {
	esn bool
	esnPin string
	esnResolver resolver.Resolver
'@
    $body = Edit-EsnDnsSource $body 'u, _ := url.Parse(urlString)' @'
u, _ := url.Parse(urlString)
	pin, esn := esndns.Origin(u,params["esn"])
'@
    $body = Edit-EsnDnsSource $body 'doh := &dnsOverHTTPS{' @'
doh := &dnsOverHTTPS{
		esn: esn, esnPin:pin, esnResolver:r,
'@
    $body = Edit-EsnDnsSource $body 'if params["skip-cert-verify"] == "true" {' 'if !esn && params["skip-cert-verify"] == "true" {'
    $body = Edit-EsnDnsSource $body 'i := 0; isCached && doh.shouldRetry(err)' 'i := 0; !doh.esn && isCached && doh.shouldRetry(err)'
    $body = Edit-EsnDnsSource $body 'doh.client = client' @'
if doh.esn {
		client.CheckRedirect = func(*http.Request,[]*http.Request) error { return http.ErrUseLastResponse }
	}
	doh.client = client
'@
    # The HTTP transport detaches dial contexts. Bound connection setup as well.
    # Resolve only the final dynamic resolver hostname via encrypted IP bootstrap
    # before passing a literal IP to a pinned or load-balanced direct outbound.
    $body = Edit-EsnDnsSource $body 'return doh.dialer.DialContext(ctx, network, addr)' @'
if doh.esn {
				limit:=1100*time.Millisecond
				if doh.esnPin=="" { limit+=600*time.Millisecond }
				ctx,stop:=context.WithTimeout(ctx,limit)
				defer stop()
				addr=doh.esnPin
				if addr=="" {
					if doh.esnResolver==nil || !doh.esnResolver.Invalid() { return nil,errors.New("missing encrypted DNS bootstrap") }
					ips,err:=doh.esnResolver.LookupIPv4(ctx,doh.url.Hostname())
					if err!=nil { return nil,err }
					if len(ips)==0 { return nil,errors.New("empty encrypted DNS bootstrap") }
					addr=net.JoinHostPort(ips[0].String(),"443")
				}
				return doh.dialer.DialContext(ctx,network,addr)
			}
			return doh.dialer.DialContext(ctx, network, addr)
'@
    $Replace[$doh] = Join-Path $StageDir 'dns-doh.txt'
    [IO.File]::WriteAllText($Replace[$doh],$body,[Text.UTF8Encoding]::new($false))
}
