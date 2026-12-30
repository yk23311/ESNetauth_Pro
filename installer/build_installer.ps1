param(
    [string]$Version = '',
    [string]$OutputDir = '',
    [string]$StagingDir = '',
    [string]$IsccPath = '',
    [string]$GeoIpPath = '',
    [string]$Notes = '',
    [switch]$GitHubRelease,
    [switch]$SyncLooseFiles,
    [switch]$SkipZip,
    [switch]$SkipInstaller,
    [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$GeoIpSha256,
    [string]$MihomoDllPath = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'BuildPaths.ps1')

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot 'gui\ESNetauthPro.Gui\ESNetauthPro.Gui.csproj'

# CMake's numeric PROJECT_VERSION omits the GUI's prerelease suffix.
function Get-EsnPackageInfo {
    param([string]$ProjectFile, [string]$RequestedVersion)
    if ([string]::IsNullOrWhiteSpace($RequestedVersion)) {
        $xml = [xml][IO.File]::ReadAllText($ProjectFile)
        $RequestedVersion = $xml.Project.PropertyGroup.Version
    }
    $identifier = '[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*'
    if ($RequestedVersion -cnotmatch "^(?<core>[0-9]+(?:\.[0-9]+){2,3})(?:-$identifier)?(?:\+$identifier)?\z") {
        throw "无效的版本号：$RequestedVersion"
    }
    $parts = $Matches.core.Split('.')
    if ($parts.Length -eq 3) { $parts += '0' }
    foreach ($part in $parts) {
        if ([int]$part -gt 65534) { throw "程序集版本号超出范围：$RequestedVersion" }
    }
    $zip = "ESNetauth_Pro-v$RequestedVersion-win-x64.zip"
    # Channel pointers may move, but each manifest references its own versioned asset.
    [pscustomobject]@{
        Version = $RequestedVersion
        AssemblyVersion = $parts -join '.'
        ZipName = $zip
        RemoteUrl = "https://github.com/yk23311/ESNetauth_Pro/releases/download/v$RequestedVersion/$zip"
    }
}

$package = Get-EsnPackageInfo $csproj $Version
$Version = $package.Version
$assemblyVersion = $package.AssemblyVersion
if (!$PSBoundParameters.ContainsKey('Notes')) {
    $Notes = "v$Version 测试版新增热点「网卡直收」，无需第二个 TUN、临时路由或切换共享源。支持热点链路聚合、独立代理、IPv4 TCP、UDP 和 DNS。使用网卡直收须自行安装 Windows Packet Filter x64 驱动，客户端不附带或自动安装。保留兼容模式和手动代理。默认更新源仍为 GitHub 正式版。安装驱动或更新客户端可能短暂断网。"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot '可分发成品'
} elseif (![IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

if ([string]::IsNullOrWhiteSpace($StagingDir)) {
    $StagingDir = Join-Path $PSScriptRoot 'staging'
} elseif (![IO.Path]::IsPathRooted($StagingDir)) {
    $StagingDir = Join-Path $repoRoot $StagingDir
}

function Resolve-IsccPath {
    param([string]$Requested)
    if (![string]::IsNullOrWhiteSpace($Requested)) {
        if (!(Test-Path -LiteralPath $Requested)) {
            throw "指定的 ISCC.exe 不存在：$Requested"
        }
        return (Resolve-Path -LiteralPath $Requested).Path
    }

    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) {
            return $c
        }
    }

    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    throw '未找到 Inno Setup 编译器 ISCC.exe，请安装 Inno Setup 6 或通过 -IsccPath 指定路径。'
}

function Resolve-GeoIpPath {
    param([string]$Requested)
    if (![string]::IsNullOrWhiteSpace($Requested)) {
        if (!(Test-Path -LiteralPath $Requested)) {
            throw "指定的 geoip.metadb 不存在：$Requested"
        }
        return (Resolve-Path -LiteralPath $Requested).Path
    }

    $candidates = @(
        (Join-Path $repoRoot 'build\geoip.metadb'),
        (Join-Path $repoRoot 'packaging\geoip.metadb'),
        (Join-Path $repoRoot '可分发成品\geoip.metadb')
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) {
            return $c
        }
    }

    throw '未找到 geoip.metadb（已检查 packaging/、可分发成品/、build/），请通过 -GeoIpPath 指定路径。'
}

function Test-ExeHasRequireAdministratorManifest {
    param([string]$ExePath)

    if (-not ('ESNetauthPeManifestReader' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class ESNetauthPeManifestReader
{
    private const uint LoadLibraryAsDatafile = 0x00000002;
    private const uint LoadLibraryAsImageResource = 0x00000020;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr FindResourceW(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    public static string ReadEmbeddedManifest(string exePath)
    {
        IntPtr hMod = LoadLibraryExW(exePath, IntPtr.Zero, LoadLibraryAsDatafile | LoadLibraryAsImageResource);
        if (hMod == IntPtr.Zero) return null;
        try
        {
            // RT_MANIFEST = 24, CREATEPROCESS_MANIFEST_RESOURCE_ID = 1
            IntPtr hRes = FindResourceW(hMod, new IntPtr(1), new IntPtr(24));
            if (hRes == IntPtr.Zero) return null;
            uint size = SizeofResource(hMod, hRes);
            if (size == 0) return null;
            IntPtr hData = LoadResource(hMod, hRes);
            if (hData == IntPtr.Zero) return null;
            IntPtr pBytes = LockResource(hData);
            if (pBytes == IntPtr.Zero) return null;
            byte[] buf = new byte[size];
            Marshal.Copy(pBytes, buf, 0, (int)size);
            return Encoding.UTF8.GetString(buf);
        }
        finally
        {
            FreeLibrary(hMod);
        }
    }
}
'@
    }

    $manifestXml = [ESNetauthPeManifestReader]::ReadEmbeddedManifest($ExePath)
    if ([string]::IsNullOrWhiteSpace($manifestXml)) {
        return $false
    }
    return $manifestXml -match 'level\s*=\s*"requireAdministrator"'
}

function Write-Sha256File {
    param(
        [string]$FilePath,
        [string]$OutShaFile
    )
    $hash = (Get-FileHash -LiteralPath $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = Split-Path -Leaf $FilePath
    [IO.File]::WriteAllText($OutShaFile, "$hash  $name`n", [Text.UTF8Encoding]::new($false))
    return $hash
}

Write-Host "=== ESNetauth_Pro v$Version 打包与安装包构建 ===" -ForegroundColor Cyan

$hostDll = Join-Path $repoRoot 'build\ESNetauthProHost.dll'
$mihomoDll = if ([string]::IsNullOrWhiteSpace($MihomoDllPath)) {
    Join-Path $repoRoot 'build\mihomo.dll'
} else {
    (Resolve-Path -LiteralPath $MihomoDllPath).ProviderPath
}
if (!(Test-Path -LiteralPath $hostDll)) {
    throw "缺少 $hostDll，请先运行 cmake --build build"
}
if (!(Test-Path -LiteralPath $mihomoDll)) {
    throw "缺少 $mihomoDll，请先运行 tools\build_mihomo_dll.ps1"
}
$provenanceFile = "$mihomoDll.build.json"
$rebuildMessage = '请运行 tools\build_mihomo_dll.ps1 重新构建 mihomo.dll 和同目录的 mihomo.dll.build.json。'
if (!(Test-Path -LiteralPath $provenanceFile -PathType Leaf)) { throw "缺少 $provenanceFile。$rebuildMessage" }
try {
    $provenance = [IO.File]::ReadAllText($provenanceFile) | ConvertFrom-Json
} catch {
    throw "无法读取 $provenanceFile。$rebuildMessage"
}
$mihomoHash = (Get-FileHash -LiteralPath $mihomoDll -Algorithm SHA256).Hash
$wrapperPath = Join-Path $repoRoot 'src\mihomo_dll\mihomo_dll.go'
$wrapperHash = (Get-FileHash -LiteralPath $wrapperPath -Algorithm SHA256).Hash
if ($provenance.qualitySha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\quality\quality.go')).Hash -or
    $provenance.qualityOverlaySha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'tools\overlay_quality.ps1')).Hash -or
    $provenance.dnsSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\domestic\resolver.go')).Hash -or
    $provenance.dnsOverlaySha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'tools\overlay_dns.ps1')).Hash -or
    $provenance.viewSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\stats\view.go')).Hash -or
    $provenance.loopSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\loop\guard.go')).Hash -or
    $provenance.gatewaySha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\gateway.go')).Hash -or
    $provenance.routeSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'src\mihomo_dll\stats\route.go')).Hash -or
    $provenance.builderSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repoRoot 'tools\build_mihomo_dll.ps1')).Hash) {
    throw "内核源码或编译脚本与构建记录不一致。$rebuildMessage"
}
if ($provenance.wrapperSha256 -ne $wrapperHash) {
    throw "mihomo.dll 构建记录中的 wrapperSha256 缺失或与当前 mihomo_dll.go 不一致。$rebuildMessage"
}
if ($provenance.sha256 -ne $mihomoHash -or
    $provenance.commit -ne 'af0c8cd6fe314e01cad8bb6bfbe3df717262a1a0' -or
    $provenance.version -cne 'v1.19.35') {
    throw "mihomo.dll 的哈希、提交或版本与构建记录不一致。$rebuildMessage"
}
$resolvedGeoSite = Join-Path $repoRoot 'build\GeoSite.dat'
$rulePin = [IO.File]::ReadAllText((Join-Path $repoRoot 'packaging\rule-data.json')) | ConvertFrom-Json
if (!(Test-Path -LiteralPath $resolvedGeoSite) -or (Get-FileHash -LiteralPath $resolvedGeoSite).Hash -ne $rulePin.DomainSha256) {
    throw '内置域名库缺失或校验失败，请运行 tools/prepare_rule_data.ps1。'
}
$resolvedGeoIp = Resolve-GeoIpPath -Requested $GeoIpPath
if (!(Test-Path -LiteralPath $resolvedGeoIp -PathType Leaf) -or (Get-Item -LiteralPath $resolvedGeoIp).Length -le 0) {
    throw "geoip.metadb 必须为非空文件：$resolvedGeoIp"
}
$geoIpHash = (Get-FileHash -LiteralPath $resolvedGeoIp -Algorithm SHA256).Hash
if ($GeoIpSha256 -and $geoIpHash -ne $GeoIpSha256) { throw 'geoip.metadb 的 SHA-256 与指定值不一致。' }
Write-Host "mihomo.dll $($provenance.version) $($provenance.commit) SHA-256 $mihomoHash"
Write-Host "geoip.metadb $resolvedGeoIp SHA-256 $geoIpHash"
$resolvedIscc = if (-not $SkipInstaller) { Resolve-IsccPath -Requested $IsccPath } else { '' }

$stage = New-EsnBuildStage -Repository $repoRoot -Staging $StagingDir -Output $OutputDir
try {
    $OutputDir = $stage.Output
    $publishDir = Join-Path $stage.Root 'publish'
    $StagingDir = Join-Path $stage.Root 'package'
    [void][IO.Directory]::CreateDirectory($StagingDir)
    [void][IO.Directory]::CreateDirectory($OutputDir)

    if ($geoIpHash -ne $rulePin.IpSha256) {
        if (!$GeoIpSha256) { throw '非内置 IP 库必须通过 -GeoIpSha256 提供可信摘要。' }
        $rulePin.IpSha256 = $geoIpHash
        $rulePin.Date = (Get-Item -LiteralPath $resolvedGeoIp).LastWriteTimeUtc.ToString('yyyy-MM-dd')
    }
    $ruleDataPath = Join-Path $stage.Root 'rule-data.json'
    [IO.File]::WriteAllText($ruleDataPath, ($rulePin | ConvertTo-Json), [Text.UTF8Encoding]::new($false))

    # 2. dotnet publish single-file self-contained
    Write-Host "[1/5] dotnet publish single-file (win-x64, self-contained, Version=$Version)..." -ForegroundColor Yellow
    & dotnet publish $csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:Version=$Version `
        -p:InformationalVersion=$Version `
        -p:AssemblyVersion=$assemblyVersion `
        -p:FileVersion=$assemblyVersion `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -p:RequireNativeHostDll=true `
        "-p:GeoIpPath=$resolvedGeoIp" `
        "-p:RuleDataManifest=$ruleDataPath" `
        "-p:MihomoDllPath=$mihomoDll" `
        -p:RequireMihomoDll=true `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败（exit code $LASTEXITCODE）"
    }

    $publishedExe = Join-Path $publishDir 'ESNetauth_Pro.exe'
    if (!(Test-Path -LiteralPath $publishedExe)) {
        throw "publish 输出缺少 ESNetauth_Pro.exe"
    }
    if (!(Test-ExeHasRequireAdministratorManifest -ExePath $publishedExe)) {
        throw "校验失败：publish 后的 ESNetauth_Pro.exe 未包含 requireAdministrator UAC 清单！"
    }
    Write-Host "      已验证单文件 ESNetauth_Pro.exe 内嵌 requireAdministrator UAC 清单。" -ForegroundColor Green

    # 3. Populate the new package directory and verify the copies
    Write-Host "[2/5] 组装 staging 目录：$StagingDir" -ForegroundColor Yellow
    Copy-Item -LiteralPath $publishedExe -Destination (Join-Path $StagingDir 'ESNetauth_Pro.exe') -Force
    Copy-Item -LiteralPath (Join-Path $publishDir 'ESNetauthProHost.dll') -Destination (Join-Path $StagingDir 'ESNetauthProHost.dll') -Force
    Copy-Item -LiteralPath (Join-Path $publishDir 'mihomo.dll') -Destination (Join-Path $StagingDir 'mihomo.dll') -Force
    Copy-Item -LiteralPath $resolvedGeoIp -Destination (Join-Path $StagingDir 'geoip.metadb') -Force
    if ((Get-FileHash -LiteralPath (Join-Path $StagingDir 'mihomo.dll') -Algorithm SHA256).Hash -ne $mihomoHash -or
        (Get-FileHash -LiteralPath (Join-Path $StagingDir 'geoip.metadb') -Algorithm SHA256).Hash -ne $geoIpHash) {
        throw '暂存的 mihomo.dll 或 geoip.metadb 与已校验文件不一致。'
    }

    $rulesSrc = Join-Path $repoRoot 'packaging\rules.txt'
    $bypassSrc = Join-Path $repoRoot 'packaging\bypass_processes.txt'
    $readmeSrc = Join-Path $repoRoot 'packaging\使用说明.txt'
    if (!(Test-Path -LiteralPath $rulesSrc)) { throw "缺少模板：$rulesSrc" }
    if (!(Test-Path -LiteralPath $bypassSrc)) { throw "缺少模板：$bypassSrc" }
    if (!(Test-Path -LiteralPath $readmeSrc)) { throw "缺少说明模板：$readmeSrc" }

    Copy-Item -LiteralPath $rulesSrc -Destination (Join-Path $StagingDir 'rules.txt') -Force
    Copy-Item -LiteralPath $rulesSrc -Destination (Join-Path $StagingDir 'rules.default.txt') -Force
    Copy-Item -LiteralPath $bypassSrc -Destination (Join-Path $StagingDir 'bypass_processes.txt') -Force
    Copy-Item -LiteralPath $bypassSrc -Destination (Join-Path $StagingDir 'bypass_processes.default.txt') -Force
    Copy-Item -LiteralPath $readmeSrc -Destination (Join-Path $StagingDir '使用说明.txt') -Force

    foreach ($notice in @('LICENSE', 'THIRD-PARTY-NOTICES.txt')) {
        Copy-Item -LiteralPath (Join-Path $repoRoot $notice) -Destination (Join-Path $StagingDir $notice)
    }

    $sumTargets = @(
        'ESNetauth_Pro.exe',
        'ESNetauthProHost.dll',
        'mihomo.dll',
        'geoip.metadb',
        'rules.txt',
        'rules.default.txt',
        'bypass_processes.txt',
        'bypass_processes.default.txt',
        '使用说明.txt',
        'LICENSE',
        'THIRD-PARTY-NOTICES.txt'
    )
    $sumLines = New-Object System.Collections.Generic.List[string]
    foreach ($name in $sumTargets) {
        $fp = Join-Path $StagingDir $name
        $h = (Get-FileHash -LiteralPath $fp -Algorithm SHA256).Hash.ToLowerInvariant()
        $sumLines.Add("$h  $name")
    }
    [IO.File]::WriteAllText(
        (Join-Path $StagingDir 'SHA256SUMS.txt'),
        ($sumLines -join "`n") + "`n",
        [Text.UTF8Encoding]::new($false)
    )

    if ($SyncLooseFiles) {
        Get-ChildItem -LiteralPath $StagingDir -File | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $OutputDir $_.Name) -Force
        }
    }

    # 4. Build portable zip + .sha256 + update.json
    if (-not $SkipZip) {
        Write-Host "[3/5] 生成绿色版压缩包与 update.json..." -ForegroundColor Yellow
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zipName = $package.ZipName
        $zipPath = Join-Path $OutputDir $zipName
        if (Test-Path -LiteralPath $zipPath) {
            Remove-Item -LiteralPath $zipPath -Force
        }
        [IO.Compression.ZipFile]::CreateFromDirectory(
            $StagingDir,
            $zipPath,
            [IO.Compression.CompressionLevel]::Optimal,
            $false
        )

        $zipSha = Write-Sha256File -FilePath $zipPath -OutShaFile "$zipPath.sha256"

        $manifestObj = [ordered]@{
            version = $Version
            url     = $zipName
            sha256  = $zipSha
            notes   = $Notes
            date    = (Get-Date -Format 'yyyy-MM-dd')
        }
        if ($GitHubRelease) {
            # A GitHub asset redirects to a temporary CDN URL. Pin the ZIP to its release tag.
            [IO.File]::WriteAllText(
                (Join-Path $OutputDir 'update-local.json'),
                ($manifestObj | ConvertTo-Json -Depth 4) + "`n",
                [Text.UTF8Encoding]::new($false)
            )
            $manifestObj.url = $package.RemoteUrl
        }
        $manifestJson = ($manifestObj | ConvertTo-Json -Depth 4) + "`n"
        [IO.File]::WriteAllText(
            (Join-Path $OutputDir 'update.json'),
            $manifestJson,
            [Text.UTF8Encoding]::new($false)
        )
        Write-Host "      ZIP:         $zipPath ($zipSha)" -ForegroundColor Green
        Write-Host "      update.json: $(Join-Path $OutputDir 'update.json')" -ForegroundColor Green
    } else {
        Write-Host "[3/5] 跳过绿色版 zip 生成 (-SkipZip)" -ForegroundColor DarkGray
    }

    # 5. Build Inno Setup installer + .sha256
    if (-not $SkipInstaller) {
        Write-Host "[4/5] 运行 Inno Setup 编译安装包 ($resolvedIscc)..." -ForegroundColor Yellow
        $issFile = Join-Path $PSScriptRoot 'ESNetauth_Pro.iss'
        & $resolvedIscc `
            "/DAppVersion=$Version" `
            "/DAppNumericVersion=$assemblyVersion" `
            "/DStagingDir=$StagingDir" `
            "/DOutputDir=$OutputDir" `
            $issFile
        if ($LASTEXITCODE -ne 0) {
            throw "ISCC 编译失败（exit code $LASTEXITCODE）"
        }

        $setupName = "ESNetauth_Pro-Setup-$Version-win-x64.exe"
        $setupPath = Join-Path $OutputDir $setupName
        if (!(Test-Path -LiteralPath $setupPath)) {
            throw "未找到预期生成的安装包：$setupPath"
        }

        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($setupPath)
        $fileVer = [version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
        $productVer = [version]::new($info.ProductMajorPart, $info.ProductMinorPart, $info.ProductBuildPart, $info.ProductPrivatePart)
        if ($fileVer -ne [version]$assemblyVersion -or $productVer -ne [version]$assemblyVersion) {
            throw "安装包版本不匹配，预期 $assemblyVersion，文件版本 $fileVer，产品版本 $productVer。"
        }
        $setupSha = Write-Sha256File -FilePath $setupPath -OutShaFile "$setupPath.sha256"
        Write-Host "[5/5] 完成！安装包：$setupPath" -ForegroundColor Green
        Write-Host "      SHA-256: $setupSha" -ForegroundColor Green
    } else {
        Write-Host "[4/5] 跳过 Inno Setup 编译 (-SkipInstaller)" -ForegroundColor DarkGray
    }
} finally {
    Remove-EsnBuildStage -Stage $stage
}
