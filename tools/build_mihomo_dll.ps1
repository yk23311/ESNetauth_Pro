<#
.SYNOPSIS
    Build mihomo.dll (in-process c-shared DLL with with_gvisor tag) from mihomo v1.19.35 source.

.PARAMETER GoBin
    Path to the directory containing go.exe (default: find go.exe on PATH; or pass -GoBin).

.PARAMETER MingwBin
    Path to the MinGW-w64 bin directory containing gcc.exe (default: find gcc.exe on PATH; or pass -MingwBin).

.PARAMETER MihomoSrc
    Path to the cloned mihomo v1.19.35 source tree (outside repo; falls back to $env:MIHOMO_SRC).

.PARAMETER OutDll
    Output DLL path (default: <repo>\build\mihomo.dll).

.PARAMETER Version
    Version string injected into github.com/metacubex/mihomo/constant.Version (default: v1.19.35).

.PARAMETER Proxy
    Optional HTTP/HTTPS proxy URL for Go module downloads (e.g. http://127.0.0.1:7899).
#>
[CmdletBinding()]
param(
    [string]$GoBin = '',
    [string]$MingwBin = '',
    [string]$MihomoSrc = '',
    [string]$OutDll = '',
    [string]$Version = 'v1.19.35',
    [string]$Proxy = ''
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutDll)) {
    $OutDll = Join-Path $repoRoot 'build\mihomo.dll'
}
$OutDll = [System.IO.Path]::GetFullPath($OutDll)
$outDir = Split-Path -Parent $OutDll
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

# Locate Go
if ([string]::IsNullOrWhiteSpace($GoBin)) {
    $cmd = Get-Command go.exe -ErrorAction SilentlyContinue
    if ($cmd) { $GoBin = Split-Path -Parent $cmd.Source }
}
$goExe = Join-Path $GoBin 'go.exe'
if (-not (Test-Path $goExe)) {
    throw "未找到 go.exe，请通过 -GoBin 指定 Go 工具链 bin 目录。"
}

# Locate MinGW GCC
if ([string]::IsNullOrWhiteSpace($MingwBin)) {
    $cmd = Get-Command gcc.exe -ErrorAction SilentlyContinue
    if ($cmd) { $MingwBin = Split-Path -Parent $cmd.Source }
}
$gccExe = Join-Path $MingwBin 'gcc.exe'
if (-not (Test-Path $gccExe)) {
    throw "未找到 gcc.exe，请通过 -MingwBin 指定 MinGW-w64 bin 目录。"
}

# Locate mihomo source (parameter -> env:MIHOMO_SRC -> local default)
if ([string]::IsNullOrWhiteSpace($MihomoSrc)) {
    if (-not [string]::IsNullOrWhiteSpace($env:MIHOMO_SRC)) {
        $MihomoSrc = $env:MIHOMO_SRC
    }
}
if (-not (Test-Path (Join-Path $MihomoSrc 'go.mod'))) {
    throw "未找到 mihomo 源码目录 '$MihomoSrc'（缺少 go.mod）。请先 clone $Version 或通过 -MihomoSrc / `$env:MIHOMO_SRC 指定路径。"
}

# A release must identify the exact, clean upstream tree, including its commit.
$gitCmd = Get-Command git.exe -ErrorAction Stop
$expectedCommit = 'af0c8cd6fe314e01cad8bb6bfbe3df717262a1a0'
if ($Version -cne 'v1.19.35' -or !(Test-Path -LiteralPath (Join-Path $MihomoSrc '.git'))) {
    throw '需要带 Git 元数据的 mihomo v1.19.35 源码。'
}
$actualTag = & $gitCmd.Source -C $MihomoSrc describe --tags --exact-match
if ($LASTEXITCODE -ne 0 -or $actualTag -cne $Version) { throw "mihomo 标签不匹配，要求 $Version。" }
$commit = & $gitCmd.Source -C $MihomoSrc rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $commit -cne $expectedCommit) { throw "mihomo 提交不匹配，要求 $expectedCommit。" }
$changes = & $gitCmd.Source -C $MihomoSrc status --porcelain --untracked-files=normal
if ($LASTEXITCODE -ne 0 -or $changes) { throw '请使用未修改的 mihomo 源码构建。' }

$MihomoSrc = (Resolve-Path -LiteralPath $MihomoSrc).ProviderPath
$routeSrc = Join-Path $repoRoot 'src\mihomo_dll\stats\route.go'
$loopSrc = Join-Path $repoRoot 'src\mihomo_dll\loop\guard.go'
$wrapperSrc = Join-Path $repoRoot 'src\mihomo_dll\mihomo_dll.go'
$gatewaySrc = Join-Path $repoRoot 'src\mihomo_dll\gateway.go'
if (-not (Test-Path $wrapperSrc)) {
    throw "未找到包装源码：$wrapperSrc"
}

$env:PATH = "$GoBin;$MingwBin;$env:PATH"
$env:CGO_ENABLED = '1'
$env:GOOS = 'windows'
$env:GOARCH = 'amd64'
$env:CC = $gccExe
# Avoid dynamic MinGW runtime DLL dependencies (libwinpthread-1.dll / libgcc_s_seh-1.dll)
$env:CGO_LDFLAGS = '-static-libgcc -Wl,-Bstatic -lpthread -Wl,-Bdynamic'

if (-not [string]::IsNullOrWhiteSpace($Proxy)) {
    $env:HTTP_PROXY = $Proxy
    $env:HTTPS_PROXY = $Proxy
    $env:NO_PROXY = '127.0.0.1,localhost'
}

$buildTime = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
$ldflags = "-X 'github.com/metacubex/mihomo/constant.Version=$Version' -X 'github.com/metacubex/mihomo/constant.BuildTime=$buildTime' -w -s -buildid="

Write-Host "[build_mihomo_dll] Go: $(& $goExe version)"
Write-Host "[build_mihomo_dll] GCC: $gccExe"
Write-Host "[build_mihomo_dll] MihomoSrc: $MihomoSrc ($Version)"
Write-Host "[build_mihomo_dll] OutDll: $OutDll"

$stageName = "esnetauth_mihomo_dll_${PID}_" + ([guid]::NewGuid().ToString('N').Substring(0, 8))
$stageDir = Join-Path $MihomoSrc ("cmd\" + $stageName)
New-Item -ItemType Directory -Path $stageDir -ErrorAction Stop | Out-Null
$virtualDirs = @()
try {
    # The Go overlay supplies these packages without a directory on disk.
    # go vet needs a real working directory for each package.
    foreach ($component in @('esnloop','esndns','esnquality')) {
        $path = Join-Path $MihomoSrc "component\$component"
        if (!(Test-Path -LiteralPath $path)) {
            New-Item -ItemType Directory -Path $path -ErrorAction Stop | Out-Null
            $virtualDirs += $path
        }
    }
    Copy-Item -Force $wrapperSrc (Join-Path $stageDir 'main.go')
    Copy-Item -Force (Join-Path $repoRoot 'src\mihomo_dll\gateway_test.go') (Join-Path $stageDir 'gateway_test.go')
    Copy-Item -Force $gatewaySrc (Join-Path $stageDir 'gateway.go')
    # Keep upstream intact. Count the same TCP/UDP bytes as the manager,
    # including the first payload, with one atomic add per transfer.
    $statDir = Join-Path $MihomoSrc 'tunnel\statistic'
    $source = Join-Path $statDir 'tracker.go'
    $tracker = [IO.File]::ReadAllText($source)
    $tracker = $tracker.Replace('type TrackerInfo struct {', "type TrackerInfo struct {`n	routeBytes *stdatomic.Int64")
    $tracker = $tracker.Replace('import (', "import (`n	stdatomic `"sync/atomic`"")
    $tracker = $tracker.Replace('Chain:         conn.Chains(),', "Chain:         conn.Chains(),`n			routeBytes:    routeCounter(conn.Chains(), conn.ProviderChains()),")
    $tracker = $tracker -replace '(?m)^(\s*)((tt|ut)\.manager\.Push(?:Uploaded|Downloaded)\((\w+)\))', ('$1$2' + "`n" + '$1$3.routeBytes.Add($4)')
    foreach ($pair in @(@('manager.Join(t)', 't'), @('manager.Join(ut)', 'ut'))) {
        $line = $pair[0]
        $tracker = $tracker.Replace($line, "if pushToManager { $($pair[1]).routeBytes.Add(uploadTotal + downloadTotal) }`n	$line")
    }
    if ([regex]::Matches($tracker,'routeBytes\.Add\(').Count -ne 11 -or
        [regex]::Matches($tracker,'routeCounter\(').Count -ne 2) {
        throw '内核计数实现已变化，请重新核对统计覆盖。'
    }
    $overlayTracker = Join-Path $stageDir 'tracker.txt'
    $overlayPath = Join-Path $stageDir 'overlay.json'
    [IO.File]::WriteAllText($overlayTracker, $tracker, [Text.UTF8Encoding]::new($false))
    $replace = @{}
    # The stock MMDB search also considers legacy, unverified files. Do not
    # consume or remove them. Both the client and gateway own geoip.metadb.
    $paths = Join-Path $MihomoSrc 'constant\path.go'
    $pathSource = [IO.File]::ReadAllText($paths)
    $pathSource = $pathSource -replace 'strings.EqualFold\(fi.Name\(\), "Country.mmdb"\) \|\|\s*strings.EqualFold\(fi.Name\(\), "geoip.db"\) \|\|\s*', ''
    if ($pathSource.Contains('"Country.mmdb"') -or !$pathSource.Contains('if strings.EqualFold(fi.Name(), "geoip.metadb")')) {
        throw '内核 MMDB 选择器已变化。'
    }
    $replace[$paths] = Join-Path $stageDir 'paths.txt'
    [IO.File]::WriteAllText($replace[$paths], $pathSource, [Text.UTF8Encoding]::new($false))

    # Manual sharing uses 127.0.0.3 for direct TCP. Resolve the destination
    # with the direct resolver once, before the private-range guards. Dial
    # exactly that IP and do not send this query through the desktop node.
    $tunnelFile = Join-Path $MihomoSrc 'tunnel\tunnel.go'
    $tunnel = [IO.File]::ReadAllText($tunnelFile)
    $anchor = 'func resolveMetadata(metadata *C.Metadata) (proxy C.Proxy, rule C.Rule, err error) {'
    if (!$tunnel.Contains($anchor)) { throw '内核 DNS 分流入口已变化。' }
    $directLookup = @'
	if metadata.SrcIP.IsLoopback() && metadata.SrcIP.Unmap().String() == "127.0.0.3" && metadata.Host != "" {
		ctx, cancel := context.WithTimeout(context.Background(), resolver.DefaultDNSTimeout)
		defer cancel()
		ip, lookupErr := resolver.ResolveIPv4WithResolver(ctx, metadata.Host, resolver.DirectHostResolver)
		if lookupErr != nil {
			return nil, nil, lookupErr
		}
		metadata.DstIP, metadata.Host = ip, ""
	}
'@
    # Guard only native kernel dials, before TUN rule selection and UDP NAT.
    # Keep the original net.Conn types and all other inbound paths intact.
    function Edit-EsnKernelSource([string]$body, [string]$needle, [string]$replacement) {
        if ($body.IndexOf($needle, [StringComparison]::Ordinal) -lt 0 -or
            $body.IndexOf($needle, [StringComparison]::Ordinal) -ne $body.LastIndexOf($needle, [StringComparison]::Ordinal)) {
            throw "防回环补丁与内核源码不匹配，请核对 $needle"
        }
        return $body.Replace($needle, $replacement)
    }
    $loopImport = 'import (' + "`n" + '"github.com/metacubex/mihomo/component/esnloop"'
    $replace[(Join-Path $MihomoSrc 'component\esnloop\guard.go')] = $loopSrc
    $tunnel = Edit-EsnKernelSource $tunnel 'import (' ($loopImport + "`n" + '"github.com/metacubex/mihomo/component/iface"')
    $tunnel = Edit-EsnKernelSource $tunnel 'metadata := packet.Metadata()' @'
metadata := packet.Metadata()
	if metadata.Type == C.TUN && esnloop.Intercept(true, metadata.SourceAddrPort(), metadata.AddrPort(), iface.IsLocalIp) {
		packet.Drop()
		return
	}
'@
    $tunnel = Edit-EsnKernelSource $tunnel 'metadata := connCtx.Metadata()' @'
metadata := connCtx.Metadata()
	if metadata.Type == C.TUN && esnloop.Intercept(false, metadata.SourceAddrPort(), metadata.AddrPort(), iface.IsLocalIp) {
		return
	}
'@
    foreach ($file in @('dialer','tfo','bind_windows')) {
        $path = Join-Path $MihomoSrc "component\dialer\$file.go"
        $body = [IO.File]::ReadAllText($path).Replace("`r`n","`n")
        $body = Edit-EsnKernelSource $body 'import (' $loopImport
        switch ($file) {
            'dialer' {
                $body = Edit-EsnKernelSource $body 'return lc.ListenPacket(ctx, network, address)' 'return esnloop.Packet(lc.ListenPacket(ctx, network, address))'
                $body = Edit-EsnKernelSource $body 'bind := bindIfaceToListenConfig' @'
if esnloop.IsTunnel(opt.interfaceName) { return nil, "", esnloop.ErrTunnel }
			bind := bindIfaceToListenConfig
'@
                $body = Edit-EsnKernelSource $body 'bind := bindIfaceToDialer' @'
if esnloop.IsTunnel(opt.interfaceName) { return nil, esnloop.ErrTunnel }
			bind := bindIfaceToDialer
'@
                $body = Edit-EsnKernelSource $body 'return dialer.DialContext(ctx, network, address)' @'
return esnloop.Dial(dialer, network, address, func() (net.Conn, error) {
		return dialer.DialContext(ctx, network, address)
	})
'@
            }
            'tfo' {
                $body = Edit-EsnKernelSource $body 'return dialer.DialContext(ctx, network, address, earlyData)' @'
return esnloop.Dial(&dialer.Dialer, network, address, func() (net.Conn, error) {
				return dialer.DialContext(ctx, network, address, earlyData)
			})
'@
            }
            'bind_windows' {
                # A wildcard UDP listener needs the actual peer's address family.
                $body = Edit-EsnKernelSource $body ("addrPort, err := netip.ParseAddrPort(address)`n`t`t" +
                    'if err == nil && !addrPort.Addr().IsGlobalUnicast() {') 'if !esnloop.BindNeeded(network, address, rAddrPort) {'
                $networkSwitch = [regex]::Match($body, '(?s)switch network \{.*?\n\t\t\t\}(?=\n\t\t\}\))')
                if (!$networkSwitch.Success) { throw '内核 Windows 接口绑定实现已变化。' }
                $body = Edit-EsnKernelSource $body $networkSwitch.Value 'innerErr = esnloop.BindError(network, address, rAddrPort, bind4err, bind6err)'
            }
        }
        $replace[$path] = Join-Path $stageDir "$file.txt"
        [IO.File]::WriteAllText($replace[$path], $body, [Text.UTF8Encoding]::new($false))
    }
    $replace[$tunnelFile] = Join-Path $stageDir 'tunnel.txt'
    [IO.File]::WriteAllText($replace[$tunnelFile], $tunnel.Replace($anchor, $anchor + "`n" + $directLookup), [Text.UTF8Encoding]::new($false))
    $replace[$source] = $overlayTracker
    $replace[(Join-Path $statDir 'esn_route.go')] = $routeSrc
    $replace[(Join-Path $statDir 'esn_view.go')] = Join-Path $repoRoot 'src\mihomo_dll\stats\view.go'
    . (Join-Path $PSScriptRoot 'overlay_quality.ps1')
    . (Join-Path $PSScriptRoot 'overlay_dns.ps1')
    Add-EsnQualityOverlay -MihomoSrc $MihomoSrc -RepoRoot $repoRoot -StageDir $stageDir -Replace $replace
    Add-EsnDnsOverlay -MihomoSrc $MihomoSrc -RepoRoot $repoRoot -StageDir $stageDir -Replace $replace
    [IO.File]::WriteAllText($overlayPath, (@{Replace=$replace} | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
    Push-Location $MihomoSrc
    try {
        # Exercise the same overlay and foreign-function entry points using
        # isolated in-memory IPv4 endpoints. No mihomo_start or native device.
        & $goExe test -overlay $overlayPath -tags with_gvisor -trimpath -count=1 -timeout 45s -run '^TestGateway' -v ("./cmd/" + $stageName)
        if ($LASTEXITCODE -ne 0) {
            throw "热点内存转发测试失败，退出码 $LASTEXITCODE"
        }
        & $goExe build `
            -overlay $overlayPath `
            -buildmode=c-shared `
            -tags with_gvisor `
            -trimpath `
            -ldflags $ldflags `
            -o $OutDll `
            ("./cmd/" + $stageName)
        if ($LASTEXITCODE -ne 0) {
            throw "go build 失败，退出码 $LASTEXITCODE"
        }
    } finally {
        Pop-Location
    }
} finally {
    # Remove only the wrapper we created. Never recursively clear caller data.
    Remove-Item -LiteralPath (Join-Path $stageDir 'main.go') -Force -ErrorAction SilentlyContinue
    foreach ($leaf in @('gateway.go','gateway_test.go','tracker.txt','paths.txt','tunnel.txt','dialer.txt','tfo.txt','bind_windows.txt','quality-adapter.txt',
        'quality-groups.txt','quality-healthcheck.txt','quality-urltest.txt','dns-resolver.txt','dns-doh.txt','overlay.json')) {
        Remove-Item -LiteralPath (Join-Path $stageDir $leaf) -Force -ErrorAction SilentlyContinue
    }
    [IO.Directory]::Delete($stageDir, $false)
    foreach ($path in $virtualDirs) { [IO.Directory]::Delete($path, $false) }
}

$metadata = [ordered]@{
    version = $Version
    commit = $commit
    qualitySha256 = (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\quality\quality.go') -Algorithm SHA256).Hash.ToLowerInvariant()
    qualityOverlaySha256 = (Get-FileHash -LiteralPath (Join-Path $repoRoot 'tools\overlay_quality.ps1') -Algorithm SHA256).Hash.ToLowerInvariant()
    dnsSha256 = (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\domestic\resolver.go') -Algorithm SHA256).Hash.ToLowerInvariant()
    dnsOverlaySha256 = (Get-FileHash -LiteralPath (Join-Path $repoRoot 'tools\overlay_dns.ps1') -Algorithm SHA256).Hash.ToLowerInvariant()
    viewSha256 = (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\stats\view.go') -Algorithm SHA256).Hash.ToLowerInvariant()
    routeSha256 = (Get-FileHash -LiteralPath $routeSrc -Algorithm SHA256).Hash.ToLowerInvariant()
    loopSha256 = (Get-FileHash -LiteralPath $loopSrc -Algorithm SHA256).Hash.ToLowerInvariant()
    builderSha256 = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLowerInvariant()
    wrapperSha256 = (Get-FileHash -LiteralPath $wrapperSrc -Algorithm SHA256).Hash.ToLowerInvariant()
    gatewaySha256 = (Get-FileHash -LiteralPath $gatewaySrc -Algorithm SHA256).Hash.ToLowerInvariant()
    sha256 = (Get-FileHash -LiteralPath $OutDll -Algorithm SHA256).Hash.ToLowerInvariant()
}
[IO.File]::WriteAllText("$OutDll.build.json", ($metadata | ConvertTo-Json), [Text.UTF8Encoding]::new($false))

$info = Get-Item $OutDll
Write-Host ("[build_mihomo_dll] 成功: {0} ({1:N0} bytes)" -f $info.FullName, $info.Length)
