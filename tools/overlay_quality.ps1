# The pinned dependency remains read-only. Each edit must match exactly once.
function Add-EsnQualityOverlay([string]$MihomoSrc, [string]$stageDir, [string]$repoRoot,
    [System.Collections.IDictionary]$replace) {
    function Edit-EsnQualityText([string]$body, [string]$needle, [string]$replacement) {
        $needle = $needle.Replace("`r`n", "`n")
        $at = $body.IndexOf($needle, [StringComparison]::Ordinal)
        if ($at -lt 0 -or $at -ne $body.LastIndexOf($needle, [StringComparison]::Ordinal)) {
            throw "Quality overlay source mismatch in $path ($needle)"
        }
        return $body.Replace($needle, $replacement.Replace("`r`n", "`n"))
    }

    function Write-EsnQualityText([string]$path, [string]$body) {
        if ($replace.Contains($path)) { throw "Conflicting overlay for $path" }
        $leaf = 'quality-' + [IO.Path]::GetFileNameWithoutExtension($path) + '.txt'
        $file = Join-Path $stageDir $leaf
        [IO.File]::WriteAllText($file, $body, [Text.UTF8Encoding]::new($false))
        $replace[$path] = $file
    }

    $src = Join-Path $repoRoot 'src\mihomo_dll\quality\quality.go'
    if (!(Test-Path -LiteralPath $src -PathType Leaf)) { throw "Missing $src" }
    $replace[(Join-Path $MihomoSrc 'component\esnquality\quality.go')] = $src
    $import = 'import (' + "`n" + '    "github.com/metacubex/mihomo/component/esnquality"'

    $path = Join-Path $MihomoSrc 'adapter\adapter.go'
    $body = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    $body = Edit-EsnQualityText $body 'import (' $import
    $body = Edit-EsnQualityText $body 'type Proxy struct {' @'
type Proxy struct {
    quality esnquality.Node
'@
    $body = Edit-EsnQualityText $body 'mapping["history"] = p.DelayHistory()' @'
mapping["history"] = p.DelayHistory()
    if q:=p.EsnQuality(); q!=nil { mapping["esnQuality"]=q }
'@
    $body = Edit-EsnQualityText $body '// URLTest get the delay for the specified URL' @'
func (p *Proxy) EsnQuality() *esnquality.Result { return p.quality.Latest() }

// The transport may try to redial after a closed keep-alive connection.
// Reject that retry rather than silently recording another cold start.
func (p *Proxy) esnProbe(ctx context.Context) esnquality.Result {
    addr,err:=urlToMetadata(esnquality.URL)
    if err!=nil{return esnquality.Failure(err,"invalid")}
    req,err:=http.NewRequest(http.MethodHead,esnquality.URL,nil)
    if err!=nil{return esnquality.Failure(err,"invalid")}
    tlsConfig,err:=ca.GetTLSConfig(ca.Option{})
    if err!=nil{return esnquality.Failure(err,"tls")}
    start:=time.Now()
    conn,err:=p.DialContext(ctx,&addr)
    if err!=nil{return esnquality.Failure(err,"dial")}
    defer conn.Close()
    var used atomic.Bool
    transport:=&http.Transport{
        DialContext:func(context.Context,string,string)(net.Conn,error){
            if used.Swap(true) {return nil,net.ErrClosed}
            return conn,nil
        },
        TLSClientConfig:tlsConfig,
        TLSHandshakeTimeout:5*time.Second,
        MaxConnsPerHost:1,
    }
    client:=http.Client{
        Transport:transport,
        CheckRedirect:func(*http.Request,[]*http.Request)error{return http.ErrUseLastResponse},
    }
    defer client.CloseIdleConnections()
    return esnquality.Probe(start,time.Now,func()(int,error){
        if err:=ctx.Err();err!=nil{return 0,err}
        resp,err:=client.Do(req.WithContext(ctx))
        if err!=nil{return 0,err}
        _=resp.Body.Close()
        return resp.StatusCode,nil
    })
}

// URLTest get the delay for the specified URL
'@
    $body = Edit-EsnQualityText $body 'unifiedDelay := UnifiedDelay.Load()' @'
if esnquality.Enabled(ctx,url,p.ProxyInfo().ProviderName) {
        q:=p.quality.Run(ctx,p.esnProbe)
        if q.Median<=0 {return 0,fmt.Errorf("probe: %s",q.Error)}
        satisfied=true
        return uint16(q.Median),nil
    }

    unifiedDelay := UnifiedDelay.Load()
'@
    Write-EsnQualityText $path $body

    # Ordinary checks keep their original deadline. ESN jobs take their
    # five-second budget only after actually acquiring a worker.
    $path = Join-Path $MihomoSrc 'adapter\provider\healthcheck.go'
    $body = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    $body = Edit-EsnQualityText $body 'import (' $import
    $body = Edit-EsnQualityText $body 'for _, proxy := range hc.proxies {' @'
qualityRound:=esnquality.Background(hc.ctx)
    for _, proxy := range hc.proxies {
'@
    $body = Edit-EsnQualityText $body 'ctx, cancel := context.WithTimeout(hc.ctx, hc.timeout)' @'
if url==esnquality.URL && esnquality.Provider(p.ProxyInfo().ProviderName) {
                if !esnquality.Eligible(p.ProxyInfo().ProviderName,p.Type().String()){return nil}
                _,_=p.URLTest(qualityRound,url,expectedStatus)
                return nil
            }
            ctx, cancel := context.WithTimeout(hc.ctx, hc.timeout)
'@
    Write-EsnQualityText $path $body

    $path = Join-Path $MihomoSrc 'adapter\outboundgroup\urltest.go'
    $body = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    $body = Edit-EsnQualityText $body 'import (' ($import + "`n" + @'
    "sync"
    "github.com/metacubex/mihomo/adapter"
    "github.com/metacubex/mihomo/adapter/outbound"
'@
    )
    $body = Edit-EsnQualityText $body 'type URLTest struct {' @'
type URLTest struct {
    qualityMu sync.Mutex
    qualityBatches int
'@
    $body = Edit-EsnQualityText $body 'u.selected = name' @'
u.qualityMu.Lock()
    u.selected = name
    u.qualityMu.Unlock()
'@
    $body = Edit-EsnQualityText $body '"fixed":          u.selected,' '"fixed":          u.esnSelected(),'
    $body = Edit-EsnQualityText $body 'func (u *URLTest) fast(touch bool) C.Proxy {' @'
// A provider with only policy actions has no measurable outbound. Do
// not select an arbitrary action or fall back to a direct connection.
var esnUnavailable = adapter.NewProxy(outbound.NewReject())

func (u *URLTest) esnSelected() string {
    u.qualityMu.Lock()
    defer u.qualityMu.Unlock()
    return u.selected
}

func (u *URLTest) EsnQualityGroup() bool {
    return esnquality.Group(u.Name(),u.testUrl)
}

func (u *URLTest) fast(touch bool) C.Proxy {
'@
    $body = Edit-EsnQualityText $body 'proxies := u.GetProxies(touch)' @'
proxies := u.GetProxies(touch)
        u.qualityMu.Lock()
        defer u.qualityMu.Unlock()
        if u.EsnQualityGroup() && u.Name()=="proxy-auto" {
            current,selected:=-1,-1
            for i,p:=range proxies {
                if u.fastNode!=nil && u.fastNode.Name()==p.Name(){current=i}
                if u.selected!="" && u.selected==p.Name(){selected=i}
            }
            // Do not repeatedly switch routes as a batch fills in.
            eligible:=func(i int)bool{
                p:=proxies[i]
                return esnquality.Eligible(p.ProxyInfo().ProviderName,p.Type().String())
            }
            if u.qualityBatches>0 && current>=0 && selected<0 && eligible(current) {return proxies[current],nil}
            best:=esnquality.Choose(time.Now().Unix(),len(proxies),current,selected,int(u.tolerance),eligible,func(i int)*esnquality.Result{
                if p,ok:=proxies[i].(interface{EsnQuality()*esnquality.Result});ok{return p.EsnQuality()}
                return nil
            })
            if best<0 {u.fastNode=nil;return esnUnavailable,nil}
            u.fastNode=proxies[best]
            return u.fastNode,nil
        }
'@
    $body = Edit-EsnQualityText $body 'return u.GroupBase.URLTest(ctx, u.testUrl, expectedStatus)' @'
if !u.EsnQualityGroup() { return u.GroupBase.URLTest(ctx, u.testUrl, expectedStatus) }
    proxies:=u.GetProxies(false)
    u.qualityMu.Lock()
    u.qualityBatches++
    u.qualityMu.Unlock()
    defer func(){
        u.qualityMu.Lock()
        u.qualityBatches--
        u.qualityMu.Unlock()
        u.fastSingle.Reset()
    }()
    delays:=make([]uint16,len(proxies))
    esnquality.Batch(ctx,len(proxies),func(ctx context.Context,i int){
        p:=proxies[i]
        if esnquality.Eligible(p.ProxyInfo().ProviderName,p.Type().String()){
            delay,err:=p.URLTest(ctx,u.testUrl,expectedStatus)
            if err==nil{delays[i]=delay}
        }
    })
    out:=make(map[string]uint16,len(proxies))
    for i,p:=range proxies {out[p.Name()]=delays[i]}
    return out,nil
'@
    Write-EsnQualityText $path $body

    # Upstream clears the selected node before measuring a group. Measuring
    # our groups must not change a user's explicit selection.
    $path = Join-Path $MihomoSrc 'hub\route\groups.go'
    $body = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    $body = Edit-EsnQualityText $body 'if selectAble, ok := proxy.Adapter().(outboundgroup.SelectAble); ok && proxy.Type() != C.Selector {' @'
esnGroup,esnTest:=group.(*outboundgroup.URLTest)
    if selectAble, ok := proxy.Adapter().(outboundgroup.SelectAble); ok && proxy.Type() != C.Selector && !(esnTest && esnGroup.EsnQualityGroup()) {
'@
    Write-EsnQualityText $path $body
}
