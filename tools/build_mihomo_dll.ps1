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

# Verify git tag matches -Version when .git is present
$gitCmd = Get-Command git.exe -ErrorAction SilentlyContinue
if ($gitCmd -and (Test-Path (Join-Path $MihomoSrc '.git'))) {
    $actualTag = (& $gitCmd.Source -C $MihomoSrc describe --tags --exact-match 2>$null)
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($actualTag)) {
        $actualTag = $actualTag.Trim()
        if ($actualTag -ne $Version) {
            Write-Warning "[build_mihomo_dll] mihomo 源码当前 tag 为 '$actualTag'，与参数 -Version '$Version' 不一致！"
        }
    } else {
        Write-Warning "[build_mihomo_dll] 无法从 '$MihomoSrc' 确认精确 git tag（期望 '$Version'），将继续按 -Version 注入。"
    }
}

$wrapperSrc = Join-Path $repoRoot 'src\mihomo_dll\mihomo_dll.go'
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
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
try {
    Copy-Item -Force $wrapperSrc (Join-Path $stageDir 'main.go')
    Push-Location $MihomoSrc
    try {
        & $goExe build `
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
    if (Test-Path $stageDir) {
        Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue
    }
}

# Remove generated cgo header next to DLL (we maintain src/mihomo_dll/mihomo_dll.h)
$genHeader = [System.IO.Path]::ChangeExtension($OutDll, '.h')
if (Test-Path $genHeader) {
    Remove-Item -Force $genHeader
}

$info = Get-Item $OutDll
Write-Host ("[build_mihomo_dll] 成功: {0} ({1:N0} bytes)" -f $info.FullName, $info.Length)
