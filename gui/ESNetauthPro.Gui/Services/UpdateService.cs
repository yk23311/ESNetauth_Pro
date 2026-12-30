using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ESNetauthPro.Gui.Services;

public readonly record struct SemVer(int Major, int Minor, int Patch, string? PreRelease = null, int Revision = 0)
    : IComparable<SemVer>
{
    public static bool TryParse(string? text, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        if (s.Length == 0)
            return false;

        // Strip build metadata (+...)
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            if (plusIdx == 0 || plusIdx == s.Length - 1)
                return false;
            s = s[..plusIdx];
        }

        string? preRelease = null;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            if (dashIdx == 0 || dashIdx == s.Length - 1)
                return false;
            preRelease = s[(dashIdx + 1)..];
            s = s[..dashIdx];

            // Validate pre-release identifiers are non-empty and ASCII [0-9A-Za-z-]
            var preParts = preRelease.Split('.');
            foreach (var part in preParts)
            {
                if (part.Length == 0)
                    return false;
                foreach (var ch in part)
                {
                    if (!((ch >= '0' && ch <= '9') ||
                          (ch >= 'a' && ch <= 'z') ||
                          (ch >= 'A' && ch <= 'Z') ||
                          ch == '-'))
                        return false;
                }
            }
        }

        var coreParts = s.Split('.');
        if (coreParts.Length is < 2 or > 4)
            return false;

        if (!TryParseNonNegativeInt(coreParts[0], out var major) ||
            !TryParseNonNegativeInt(coreParts[1], out var minor))
            return false;

        var patch = 0;
        if (coreParts.Length >= 3 && !TryParseNonNegativeInt(coreParts[2], out patch))
            return false;

        var revision = 0;
        if (coreParts.Length == 4 && !TryParseNonNegativeInt(coreParts[3], out revision))
            return false;

        version = new SemVer(major, minor, patch, preRelease, revision);
        return true;
    }

    private static bool TryParseNonNegativeInt(string part, out int value)
    {
        value = 0;
        if (part.Length == 0)
            return false;
        foreach (var ch in part)
        {
            if (ch < '0' || ch > '9')
                return false;
        }
        return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0;
    }

    private static bool TryParseNumericPreReleaseId(string id, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (id.Length == 0)
            return false;
        foreach (var ch in id)
        {
            if (ch < '0' || ch > '9')
                return false;
        }
        return BigInteger.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public int CompareTo(SemVer other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        c = Revision.CompareTo(other.Revision);
        if (c != 0) return c;

        var leftHasPre = !string.IsNullOrEmpty(PreRelease);
        var rightHasPre = !string.IsNullOrEmpty(other.PreRelease);
        if (!leftHasPre && !rightHasPre) return 0;
        if (!leftHasPre) return 1;  // 2.2.0 > 2.2.0-rc.1
        if (!rightHasPre) return -1;

        var leftIds = PreRelease!.Split('.');
        var rightIds = other.PreRelease!.Split('.');
        var len = Math.Min(leftIds.Length, rightIds.Length);
        for (var i = 0; i < len; i++)
        {
            // SemVer 2.0.0: identifiers consisting of ONLY ASCII digits are compared numerically;
            // identifiers with hyphens or letters (e.g. "-1") are non-numeric and compared lexically.
            var lIsNum = TryParseNumericPreReleaseId(leftIds[i], out var lNum);
            var rIsNum = TryParseNumericPreReleaseId(rightIds[i], out var rNum);
            if (lIsNum && rIsNum)
            {
                c = lNum.CompareTo(rNum);
                if (c != 0) return c;
            }
            else if (lIsNum != rIsNum)
            {
                // SemVer 2.0.0: numeric identifiers always have lower precedence than non-numeric
                return lIsNum ? -1 : 1;
            }
            else
            {
                c = string.CompareOrdinal(leftIds[i], rightIds[i]);
                if (c != 0) return c;
            }
        }

        return leftIds.Length.CompareTo(rightIds.Length);
    }

    public override string ToString()
    {
        var core = Revision > 0
            ? $"{Major}.{Minor}.{Patch}.{Revision}"
            : $"{Major}.{Minor}.{Patch}";
        return string.IsNullOrEmpty(PreRelease) ? core : $"{core}-{PreRelease}";
    }
}

public sealed record UpdateManifest(
    string Version,
    SemVer ParsedVersion,
    string Url,
    string ResolvedPackageSource,
    bool IsRemotePackage,
    string Sha256,
    string Notes,
    string Date);

public sealed record UpdateCheckResult(
    string CurrentVersion,
    SemVer ParsedCurrentVersion,
    UpdateManifest Manifest,
    bool UpdateAvailable,
    int Comparison);

public sealed record UpdateProgress(
    string Stage,
    double? Percent,
    string Message);

public sealed record PreparedUpdate(
    string Version,
    string DestDir,
    string WorkDir,
    string PayloadRoot);

public sealed record ApplyUpdateResult(
    IReadOnlyList<string> ReplacedFiles,
    IReadOnlyList<string> BackupPaths,
    string TempWorkDir,
    string RestartScriptPath,
    string RestartParamsPath,
    string? PostApplyWarning = null,
    string DestDir = "",
    int ProcessId = 0,
    long ProcessStartTimeUtcTicks = 0,
    string ProcessName = "",
    int RestartTimeoutSeconds = 45,
    bool ShowDialogOnTimeout = true)
{
    public bool HasRestartHelperFiles =>
        !string.IsNullOrWhiteSpace(RestartScriptPath) &&
        !string.IsNullOrWhiteSpace(RestartParamsPath) &&
        File.Exists(RestartScriptPath) &&
        File.Exists(RestartParamsPath);
}

public sealed record RestartHelperParams(
    [property: JsonPropertyName("wait_pid")] int WaitPid,
    [property: JsonPropertyName("wait_start_time_utc_ticks")] long WaitStartTimeUtcTicks,
    [property: JsonPropertyName("wait_process_name")] string WaitProcessName,
    [property: JsonPropertyName("target_exe")] string TargetExe,
    [property: JsonPropertyName("work_dir")] string WorkDir,
    [property: JsonPropertyName("cleanup_dir")] string CleanupDir,
    [property: JsonPropertyName("backup_files")] IReadOnlyList<string> BackupFiles,
    [property: JsonPropertyName("timeout_seconds")] int TimeoutSeconds = 45,
    [property: JsonPropertyName("show_dialog_on_timeout")] bool ShowDialogOnTimeout = true);

public static class UpdateService
{
    public const string OldBackupMarker = ".old-upd-";
    public const string UpdateWorkDirPrefix = ".esn-update-";
    public const string UpdateTraceLogFileName = "update-trace.log";
    private const long MaxTraceLogBytes = 2L * 1024 * 1024; // 2 MB
    private static readonly object TraceLogLock = new();
    public const long MaxManifestBytes = 1024 * 1024; // 1 MB
    public const long MaxPackageBytes = 512L * 1024 * 1024; // 512 MB
    public const int MaxZipEntries = 512;
    public const long MaxZipUncompressedBytes = 1024L * 1024 * 1024; // 1 GB
    public const int MaxRedirects = 5;

    public static readonly TimeSpan DefaultPerReadTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultManifestTotalTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultDownloadTotalTimeout = TimeSpan.FromMinutes(10);

    public static readonly IReadOnlyList<string> ReplaceableFileWhitelist =
    [
        "ESNetauth_Pro.exe",
        "ESNetauthProHost.dll",
        "mihomo.dll",
        "geoip.metadb",
        "rules.default.txt",
        "bypass_processes.default.txt",
        "使用说明.txt",
        "SHA256SUMS.txt",
        "LICENSE",
        "THIRD-PARTY-NOTICES.txt"
    ];

    public static readonly IReadOnlyList<string> RequiredPackageFiles =
    [
        "ESNetauth_Pro.exe",
        "ESNetauthProHost.dll"
    ];

    private static readonly HashSet<string> WhitelistSet =
        new(ReplaceableFileWhitelist, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ProtectedExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "config.json",
        "links.jsonl",
        "proxy.json",
        "gui-settings.json",
        "wifi.json",
        "rules.txt",
        "bypass_processes.txt"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions RestartParamsJsonOptions = new()
    {
        WriteIndented = true
    };

    // Both helpers wait for the newly launched GUI to confirm host and UI readiness.
    // A missing target, a failed launch, or timeout retains all recoverable backups.
    private const string StartAndConfirm = """
        $ready = $null
        $newProcess = $null
        try {
            $ErrorActionPreference = 'Stop'
            if (!$targetExe -or !(Test-Path -LiteralPath $targetExe -PathType Leaf)) {
                throw '找不到更新后的程序文件'
            }
            $nonce = [Guid]::NewGuid().ToString('N')
            $ready = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, ('Local\ESNetauth_Pro_Ready_' + $nonce))
            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = $targetExe
            $psi.WorkingDirectory = $workDir
            $psi.Arguments = '--update-ready=' + $nonce
            $psi.UseShellExecute = $false
            $psi.CreateNoWindow = $true
            foreach ($key in @($psi.EnvironmentVariables.Keys)) {
                if ($key -like 'ESN_UPD_*') { $psi.EnvironmentVariables.Remove($key) }
            }
            $newProcess = [System.Diagnostics.Process]::Start($psi)
            if (!$newProcess) { throw '新版进程未创建' }
            $deadline = [DateTime]::UtcNow.AddSeconds($timeoutSec)
            while (!$ready.WaitOne(200)) {
                if ($newProcess.HasExited) { throw ('新版提前退出，退出码 ' + $newProcess.ExitCode) }
                if ([DateTime]::UtcNow -ge $deadline) { throw '等待新版界面及核心服务就绪超时' }
            }
        } catch {
            $reason = $_.Exception.Message
            $ErrorActionPreference = 'SilentlyContinue'
            $note = '未确认新版启动，已保留旧版备份。' + $reason
            try { [IO.File]::AppendAllText((Join-Path $workDir 'update-trace.log'), ([DateTime]::Now.ToString('s') + ' [Restart] ' + $note + [Environment]::NewLine)) } catch {}
            if ($showDialogOnTimeout) {
                try {
                    $ws = New-Object -ComObject WScript.Shell
                    [void]$ws.Popup($note, 30, "ESNetauth_Pro 更新提示", 48)
                } catch {}
            }
            exit 4
        } finally {
            if ($null -ne $ready) { $ready.Dispose() }
            if ($null -ne $newProcess) { $newProcess.Dispose() }
            $ErrorActionPreference = 'SilentlyContinue'
        }
        foreach ($bf in $backupFiles) {
            if ($bf -and (Test-Path -LiteralPath $bf -PathType Leaf)) {
                Remove-Item -LiteralPath $bf -Force -ErrorAction SilentlyContinue
            }
        }
        """;

    internal static bool SignalReady(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return false;
        const string prefix = "--update-ready=";
        var arg = args.FirstOrDefault(x => x.StartsWith(prefix, StringComparison.Ordinal));
        if (arg is null || !Guid.TryParseExact(arg[prefix.Length..], "N", out var nonce)) return false;
        try
        {
            using var ready = EventWaitHandle.OpenExisting($@"Local\ESNetauth_Pro_Ready_{nonce:N}");
            return ready.Set();
        }
        catch (Exception ex)
        {
            AppendUpdateTrace(AppContext.BaseDirectory, "SignalReady", "无法确认重启就绪", ex);
            return false;
        }
    }

    private const string StaticRestartHelperScript = """
        param(
            [string]$ParamsPath = ''
        )
        $ErrorActionPreference = 'SilentlyContinue'
        if ([string]::IsNullOrWhiteSpace($ParamsPath)) {
            $ParamsPath = Join-Path $PSScriptRoot 'restart-params.json'
        }
        if (!(Test-Path -LiteralPath $ParamsPath)) {
            exit 2
        }

        $raw = [IO.File]::ReadAllText($ParamsPath, [Text.Encoding]::UTF8)
        $cfg = $raw | ConvertFrom-Json

        $waitPid = [int]$cfg.wait_pid
        $expectedTicks = [long]$cfg.wait_start_time_utc_ticks
        $expectedName = [string]$cfg.wait_process_name
        $targetExe = [string]$cfg.target_exe
        $workDir = [string]$cfg.work_dir
        $cleanupDir = [string]$cfg.cleanup_dir
        $timeoutSec = [int]$cfg.timeout_seconds
        if ($timeoutSec -le 0) { $timeoutSec = 45 }
        $showDialogOnTimeout = [bool]$cfg.show_dialog_on_timeout
        $backupFiles = @()
        if ($null -ne $cfg.backup_files) {
            $backupFiles = @($cfg.backup_files)
        }

        # Wait for the exact old process (verify StartTimeUtc / ProcessName to prevent PID reuse)
        $stillRunning = $false
        if ($waitPid -gt 0) {
            $deadline = [DateTime]::UtcNow.AddSeconds($timeoutSec)
            while ([DateTime]::UtcNow -lt $deadline) {
                $p = Get-Process -Id $waitPid -ErrorAction SilentlyContinue
                if ($null -eq $p) {
                    $stillRunning = $false
                    break
                }

                $sameProcess = $true
                $checkedStartTime = $false
                if ($expectedTicks -gt 0) {
                    try {
                        $actualTicks = $p.StartTime.ToUniversalTime().Ticks
                        $checkedStartTime = $true
                        # Allow <= 2s tolerance for timer granularity; reject PID reuse
                        if ([Math]::Abs($actualTicks - $expectedTicks) -gt 20000000) {
                            $sameProcess = $false
                        }
                    } catch {
                        $checkedStartTime = $false
                    }
                }
                if ($sameProcess -and (-not $checkedStartTime) -and (-not [string]::IsNullOrWhiteSpace($expectedName))) {
                    try {
                        if ($p.ProcessName -ine $expectedName) {
                            $sameProcess = $false
                        }
                    } catch {
                        $sameProcess = $false
                    }
                }
                if (-not $sameProcess) {
                    $stillRunning = $false
                    break
                }

                $stillRunning = $true
                Start-Sleep -Milliseconds 150
            }
        }

        function Remove-CleanupDir {
            param([string]$DirPath)
            if ([string]::IsNullOrWhiteSpace($DirPath)) { return }
            for ($attempt = 0; $attempt -lt 5; $attempt++) {
                if (!(Test-Path -LiteralPath $DirPath)) { return }
                try {
                    Get-ChildItem -LiteralPath $DirPath -Force -Recurse -ErrorAction SilentlyContinue | ForEach-Object {
                        try { $_.Attributes = [IO.FileAttributes]::Normal } catch {}
                    }
                    try {
                        $item = Get-Item -LiteralPath $DirPath -Force -ErrorAction SilentlyContinue
                        if ($null -ne $item) { $item.Attributes = [IO.FileAttributes]::Directory }
                    } catch {}
                    Remove-Item -LiteralPath $DirPath -Recurse -Force -ErrorAction SilentlyContinue
                } catch {}
                if (Test-Path -LiteralPath $DirPath) {
                    try { [IO.Directory]::Delete($DirPath, $true) } catch {}
                }
                if (!(Test-Path -LiteralPath $DirPath)) { return }
                Start-Sleep -Milliseconds 200
            }
        }

        if ($stillRunning) {
            # Clean up .esn-update-* BEFORE showing the modal popup (which can block up to 30s)
            Remove-CleanupDir -DirPath $cleanupDir
            if ($showDialogOnTimeout) {
                try {
                    $ws = New-Object -ComObject WScript.Shell
                    [void]$ws.Popup("ESNetauth_Pro 旧进程在 $timeoutSec 秒内未能退出，已放弃自动重启。`r`n请手动关闭旧版本后重新启动程序。", 30, "ESNetauth_Pro 更新提示", 48)
                } catch {}
            }
            Remove-CleanupDir -DirPath $cleanupDir
            exit 3
        }

        Start-Sleep -Milliseconds 250

        """ + "\r\n" + StartAndConfirm + "\r\n" + """
        Remove-CleanupDir -DirPath $cleanupDir
        exit 0
        """;

    // Static fallback command (zero string interpolation; reads all parameters strictly from environment variables)
    // used only if restart.ps1 / restart-params.json cannot be written after files are already replaced.
    private const string StaticFallbackRestartCommand = """
        $ErrorActionPreference = 'SilentlyContinue'
        $waitPid = 0
        [void][int]::TryParse($env:ESN_UPD_WAIT_PID, [ref]$waitPid)
        $expectedTicks = 0L
        [void][long]::TryParse($env:ESN_UPD_WAIT_TICKS, [ref]$expectedTicks)
        $expectedName = [string]$env:ESN_UPD_WAIT_NAME
        $targetExe = [string]$env:ESN_UPD_TARGET_EXE
        $workDir = [string]$env:ESN_UPD_WORK_DIR
        $cleanupDir = [string]$env:ESN_UPD_CLEANUP_DIR
        $timeoutSec = 45
        if ([int]::TryParse($env:ESN_UPD_TIMEOUT, [ref]$timeoutSec)) {
            if ($timeoutSec -le 0) { $timeoutSec = 45 }
        } else {
            $timeoutSec = 45
        }
        $showDialogOnTimeout = ($env:ESN_UPD_SHOW_DIALOG -ne '0')
        $backupFiles = @()
        if ($env:ESN_UPD_BACKUPS) {
            $backupFiles = @($env:ESN_UPD_BACKUPS | ConvertFrom-Json)
        }

        $stillRunning = $false
        if ($waitPid -gt 0) {
            $deadline = [DateTime]::UtcNow.AddSeconds($timeoutSec)
            while ([DateTime]::UtcNow -lt $deadline) {
                $p = Get-Process -Id $waitPid -ErrorAction SilentlyContinue
                if ($null -eq $p) {
                    $stillRunning = $false
                    break
                }
                $sameProcess = $true
                $checkedStartTime = $false
                if ($expectedTicks -gt 0) {
                    try {
                        $actualTicks = $p.StartTime.ToUniversalTime().Ticks
                        $checkedStartTime = $true
                        if ([Math]::Abs($actualTicks - $expectedTicks) -gt 20000000) {
                            $sameProcess = $false
                        }
                    } catch {
                        $checkedStartTime = $false
                    }
                }
                if ($sameProcess -and (-not $checkedStartTime) -and (-not [string]::IsNullOrWhiteSpace($expectedName))) {
                    try {
                        if ($p.ProcessName -ine $expectedName) {
                            $sameProcess = $false
                        }
                    } catch {
                        $sameProcess = $false
                    }
                }
                if (-not $sameProcess) {
                    $stillRunning = $false
                    break
                }
                $stillRunning = $true
                Start-Sleep -Milliseconds 150
            }
        }

        if ($stillRunning) {
            if ($cleanupDir -and (Test-Path -LiteralPath $cleanupDir)) {
                Remove-Item -LiteralPath $cleanupDir -Recurse -Force -ErrorAction SilentlyContinue
            }
            if ($showDialogOnTimeout) {
                try {
                    $ws = New-Object -ComObject WScript.Shell
                    [void]$ws.Popup("ESNetauth_Pro 旧进程在 $timeoutSec 秒内未能退出，已放弃自动重启。`r`n请手动关闭旧版本后重新启动程序。", 30, "ESNetauth_Pro 更新提示", 48)
                } catch {}
            }
            exit 3
        }

        Start-Sleep -Milliseconds 250
        """ + "\r\n" + StartAndConfirm + "\r\n" + """
        if ($cleanupDir -and (Test-Path -LiteralPath $cleanupDir)) {
            Remove-Item -LiteralPath $cleanupDir -Recurse -Force -ErrorAction SilentlyContinue
        }
        exit 0
        """;

    private sealed class ManifestDto
    {
        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; set; }

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }

        [JsonPropertyName("date")]
        public string? Date { get; set; }
    }

    public static string GetCurrentAppVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion) &&
            SemVer.TryParse(infoAttr.InformationalVersion, out var parsedInfo))
        {
            return parsedInfo.ToString();
        }

        var v = asm.GetName().Version;
        if (v is not null)
        {
            var minor = Math.Max(0, v.Minor);
            var build = Math.Max(0, v.Build);
            return $"{v.Major}.{minor}.{build}";
        }

        return "0.0.0";
    }

    public static int CompareSemVer(string left, string right)
    {
        if (!SemVer.TryParse(left, out var l))
            throw new FormatException($"无效的版本号：{left}");
        if (!SemVer.TryParse(right, out var r))
            throw new FormatException($"无效的版本号：{right}");
        return l.CompareTo(r);
    }

    public static bool IsNewerVersion(string candidate, string current)
        => CompareSemVer(candidate, current) > 0;

    public static bool IsWhitelistedProgramFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        if (fileName.Contains('/') || fileName.Contains('\\'))
            return false;
        return WhitelistSet.Contains(fileName);
    }

    public static bool IsProtectedUserDataFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var name = Path.GetFileName(fileName);
        if (ProtectedExactNames.Contains(name))
            return true;
        if (name.StartsWith("sessions", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("session", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public static bool IsValidSha256Hex(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            return false;

        var s = sha256.Trim();
        if (s.Length != 64)
            return false;

        foreach (var ch in s)
        {
            var isHex = (ch >= '0' && ch <= '9') ||
                        (ch >= 'a' && ch <= 'f') ||
                        (ch >= 'A' && ch <= 'F');
            if (!isHex)
                return false;
        }

        return true;
    }

    public static string NormalizeSha256Hex(string sha256)
    {
        if (!IsValidSha256Hex(sha256))
            throw new FormatException("清单中的 sha256 格式无效（必须为 64 位十六进制字符串）");
        return sha256.Trim().ToLowerInvariant();
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifyFileSha256(string filePath, string expectedSha256, out string actualSha256)
    {
        var expected = NormalizeSha256Hex(expectedSha256);
        actualSha256 = ComputeFileSha256(filePath);
        return string.Equals(actualSha256, expected, StringComparison.Ordinal);
    }

    public static bool IsHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsLoopbackHost(Uri uri)
    {
        if (uri.IsLoopback)
            return true;

        var host = uri.IdnHost;
        if (string.IsNullOrWhiteSpace(host))
            host = uri.Host;
        host = host.Trim('[', ']');

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    public static void ValidateRemoteUrl(Uri uri, string contextLabel = "远程更新地址", bool disallowHttpEvenIfLoopback = false)
    {
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new FormatException($"{contextLabel}不能包含用户名或密码。");
        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return;

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            if (disallowHttpEvenIfLoopback)
                throw new FormatException($"{contextLabel}不允许从 HTTPS 降级为明文 HTTP：{uri.AbsoluteUri}");
            if (IsLoopbackHost(uri))
                return;
            throw new FormatException($"{contextLabel}必须使用 HTTPS（仅本机回环 127.0.0.1 / localhost / ::1 允许 HTTP 用于本地测试）：{uri.AbsoluteUri}");
        }

        throw new FormatException($"{contextLabel}仅支持 HTTPS 协议（本地测试允许回环 HTTP），不支持：{uri.Scheme}");
    }

    public static bool IsUncPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        var s = rawPath.Trim();
        if (s.StartsWith(@"\\", StringComparison.Ordinal) ||
            s.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            if (uri.IsUnc || !string.IsNullOrEmpty(uri.Host))
                return true;
            if (uri.LocalPath.StartsWith(@"\\", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static UpdateManifest ParseManifest(string json, string manifestSource)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("更新清单内容为空");
        if (string.IsNullOrWhiteSpace(manifestSource))
            throw new ArgumentException("更新清单来源路径不能为空", nameof(manifestSource));

        ManifestDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ManifestDto>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"更新清单 JSON 解析失败：{ex.Message}", ex);
        }

        if (dto is null)
            throw new FormatException("更新清单 JSON 内容为空");

        if (!SemVer.TryParse(dto.Version, out var parsedVersion))
            throw new FormatException($"更新清单版本号无效：{dto.Version ?? "(空)"}");

        var rawUrl = dto.Url?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new FormatException("更新清单缺少有效的 url 字段");

        var normalizedSha256 = NormalizeSha256Hex(dto.Sha256 ?? string.Empty);

        var (resolvedSource, isRemote) = ResolvePackageSource(manifestSource.Trim(), rawUrl);

        return new UpdateManifest(
            Version: parsedVersion.ToString(),
            ParsedVersion: parsedVersion,
            Url: rawUrl,
            ResolvedPackageSource: resolvedSource,
            IsRemotePackage: isRemote,
            Sha256: normalizedSha256,
            Notes: dto.Notes?.Trim() ?? string.Empty,
            Date: dto.Date?.Trim() ?? string.Empty);
    }

    public static (string ResolvedSource, bool IsRemote) ResolvePackageSource(string manifestSource, string rawUrl)
    {
        if (IsHttpUrl(manifestSource))
        {
            var manifestUri = new Uri(manifestSource, UriKind.Absolute);
            ValidateRemoteUrl(manifestUri, "远程更新清单地址");
            var manifestIsHttps = manifestUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var absUrl))
            {
                ValidateRemoteUrl(absUrl, "远程更新清单中的下载地址", disallowHttpEvenIfLoopback: manifestIsHttps);
                return (absUrl.AbsoluteUri, true);
            }

            if (!Uri.TryCreate(manifestUri, rawUrl, out var combined))
                throw new FormatException($"无法解析更新包相对地址：{rawUrl}");

            ValidateRemoteUrl(combined, "远程更新包下载地址", disallowHttpEvenIfLoopback: manifestIsHttps);
            return (combined.AbsoluteUri, true);
        }

        // Manifest is local (file:// URI or filesystem path)
        if (IsUncPath(manifestSource))
            throw new FormatException("本地更新清单不支持 UNC 网络共享路径");

        var localManifestPath = manifestSource;
        if (Uri.TryCreate(manifestSource, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
            localManifestPath = fileUri.LocalPath;

        if (IsUncPath(localManifestPath))
            throw new FormatException("本地更新清单不支持 UNC 网络共享路径");

        if (IsHttpUrl(rawUrl))
        {
            var remotePkgUri = new Uri(rawUrl, UriKind.Absolute);
            ValidateRemoteUrl(remotePkgUri, "更新清单中的远程下载地址");
            return (remotePkgUri.AbsoluteUri, true);
        }

        if (IsUncPath(rawUrl))
            throw new FormatException("本地更新清单的 url 不允许使用 UNC 网络共享路径");

        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var pkgUri))
        {
            if (!pkgUri.IsFile)
                throw new FormatException($"本地更新清单不支持的协议：{pkgUri.Scheme}");
            if (pkgUri.IsUnc || !string.IsNullOrEmpty(pkgUri.Host))
                throw new FormatException("本地更新清单的 url 不允许使用 UNC 网络共享路径");

            var fullFilePath = Path.GetFullPath(pkgUri.LocalPath);
            if (IsUncPath(fullFilePath))
                throw new FormatException("本地更新清单的 url 不允许使用 UNC 网络共享路径");
            return (fullFilePath, false);
        }

        var manifestDir = Path.GetDirectoryName(Path.GetFullPath(localManifestPath))
                          ?? Environment.CurrentDirectory;
        var resolvedLocal = Path.GetFullPath(Path.Combine(manifestDir, rawUrl));
        if (IsUncPath(resolvedLocal))
            throw new FormatException("本地更新清单的 url 不允许解析为 UNC 网络共享路径");

        return (resolvedLocal, false);
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(
        string manifestSource,
        HttpClient? httpClient = null,
        string? currentVersionOverride = null,
        CancellationToken ct = default,
        TimeSpan? perReadTimeout = null,
        TimeSpan? totalTimeout = null,
        string? updateChannel = null)
    {
        if (string.IsNullOrWhiteSpace(manifestSource))
            throw new ArgumentException("请先填写更新源 URL 或选择本地 update.json 清单", nameof(manifestSource));

        var source = manifestSource.Trim();
        var currentVerText = string.IsNullOrWhiteSpace(currentVersionOverride)
            ? GetCurrentAppVersion()
            : currentVersionOverride.Trim();
        if (!SemVer.TryParse(currentVerText, out var currentSemVer))
            throw new FormatException($"当前程序版本号无效：{currentVerText}");

        string manifestJson;
        if (IsHttpUrl(source))
        {
            var initialUri = new Uri(source, UriKind.Absolute);
            ValidateRemoteUrl(initialUri, "远程更新源 URL");

            var effectiveTotal = totalTimeout ?? DefaultManifestTotalTimeout;
            var effectivePerRead = perReadTimeout ?? DefaultPerReadTimeout;
            if (effectivePerRead > effectiveTotal)
                effectivePerRead = effectiveTotal;

            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(effectiveTotal);

            var ownsClient = httpClient is null;
            var client = httpClient ?? CreateHttpClient();
            try
            {
                using var resp = await SendWithSafeRedirectsAsync(
                    client, initialUri, effectivePerRead, totalCts.Token, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotFound && updateChannel == GuiSettings.Beta &&
                    source == GuiSettings.DefaultBetaUpdateUrl)
                    throw new InvalidDataException("测试版清单暂不可用，可能尚未发布。请稍后重试或手动选择正式版。");
                resp.EnsureSuccessStatusCode();
                source = resp.RequestMessage?.RequestUri?.AbsoluteUri ?? source;
                if (resp.Content.Headers.ContentLength is > MaxManifestBytes)
                    throw new InvalidDataException($"更新清单体积过大（超过 {MaxManifestBytes / 1024} KB）");

                await using var stream = await resp.Content.ReadAsStreamAsync(totalCts.Token).ConfigureAwait(false);
                manifestJson = await ReadBoundedTextAsync(
                    stream, MaxManifestBytes, effectivePerRead, totalCts.Token, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"读取更新清单超时（超过 {(int)Math.Ceiling(effectiveTotal.TotalSeconds)} 秒）");
            }
            finally
            {
                if (ownsClient)
                    client.Dispose();
            }
        }
        else
        {
            if (IsUncPath(source))
                throw new FormatException("本地更新清单不支持 UNC 网络共享路径");

            var localPath = source;
            if (Uri.TryCreate(source, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
                localPath = fileUri.LocalPath;

            if (IsUncPath(localPath))
                throw new FormatException("本地更新清单不支持 UNC 网络共享路径");

            if (!File.Exists(localPath))
                throw new FileNotFoundException($"未找到本地更新清单文件：{localPath}", localPath);

            var fi = new FileInfo(localPath);
            if (fi.Length > MaxManifestBytes)
                throw new InvalidDataException($"更新清单体积过大（超过 {MaxManifestBytes / 1024} KB）");

            manifestJson = await File.ReadAllTextAsync(localPath, Encoding.UTF8, ct).ConfigureAwait(false);
        }

        var manifest = ParseManifest(manifestJson, source);
        // The explicit local file picker accepts either type. Channel checks
        // must not offer an artifact from a misconfigured or swapped feed.
        bool prerelease = !string.IsNullOrEmpty(manifest.ParsedVersion.PreRelease);
        if (updateChannel == GuiSettings.Stable && prerelease)
            throw new InvalidDataException("正式版更新源返回了测试版，已停止更新。请检查更新源。");
        if (updateChannel == GuiSettings.Beta && !prerelease)
            throw new InvalidDataException("测试版更新源返回了正式版，已停止更新。请检查更新源。");
        var cmp = manifest.ParsedVersion.CompareTo(currentSemVer);
        return new UpdateCheckResult(
            CurrentVersion: currentSemVer.ToString(),
            ParsedCurrentVersion: currentSemVer,
            Manifest: manifest,
            UpdateAvailable: cmp > 0,
            Comparison: cmp);
    }

    public static string ExtractZipSafely(
        string zipPath,
        string stagingDir,
        int maxEntries = MaxZipEntries,
        long maxUncompressedBytes = MaxZipUncompressedBytes,
        CancellationToken ct = default)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException($"更新包文件不存在：{zipPath}", zipPath);

        Directory.CreateDirectory(stagingDir);
        var fullStagingRoot = Path.GetFullPath(stagingDir);
        var fullStagingRootWithSep = fullStagingRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullStagingRoot
            : fullStagingRoot + Path.DirectorySeparatorChar;

        using (var archive = ZipFile.OpenRead(zipPath))
        {
            if (archive.Entries.Count > maxEntries)
                throw new InvalidDataException($"压缩包条目数量过多（{archive.Entries.Count} > {maxEntries}），已拒绝解压");

            long totalExtractedBytes = 0;
            var buffer = new byte[81920];

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();

                var rawName = entry.FullName;
                if (string.IsNullOrEmpty(rawName))
                    continue;

                // Normalize separators and block absolute / drive / alternate-data-stream paths
                var normalized = rawName.Replace('/', Path.DirectorySeparatorChar)
                                        .Replace('\\', Path.DirectorySeparatorChar);

                if (normalized.StartsWith(Path.DirectorySeparatorChar) ||
                    normalized.Contains(':') ||
                    Path.IsPathRooted(normalized))
                {
                    throw new InvalidDataException($"检测到非法压缩包路径（绝对路径或非法字符）：{rawName}");
                }

                var isDirectory = rawName.EndsWith('/') || rawName.EndsWith('\\') || string.IsNullOrEmpty(entry.Name);
                var trimmed = normalized.TrimEnd(Path.DirectorySeparatorChar);
                if (trimmed.Length == 0)
                    continue;

                var destPath = Path.GetFullPath(Path.Combine(fullStagingRoot, trimmed));
                if (!destPath.StartsWith(fullStagingRootWithSep, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(destPath, fullStagingRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"检测到压缩包路径穿越：{rawName}");
                }

                if (isDirectory)
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                if (entry.Length > maxUncompressedBytes ||
                    totalExtractedBytes + entry.Length > maxUncompressedBytes)
                {
                    throw new InvalidDataException(
                        $"压缩包解压总大小超出安全上限（最大 {FormatBytes(maxUncompressedBytes)}），已拒绝解压");
                }

                var parentDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);

                using var entryStream = entry.Open();
                using var outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var n = entryStream.Read(buffer, 0, buffer.Length);
                    if (n == 0)
                        break;
                    totalExtractedBytes += n;
                    if (totalExtractedBytes > maxUncompressedBytes)
                    {
                        throw new InvalidDataException(
                            $"压缩包实际解压大小超出安全上限（最大 {FormatBytes(maxUncompressedBytes)}），已拒绝解压");
                    }
                    outStream.Write(buffer, 0, n);
                }
            }
        }

        var payloadRoot = ResolveExtractedPayloadRoot(fullStagingRoot);
        ValidateRequiredPackageFiles(payloadRoot);
        return payloadRoot;
    }

    private static string ResolveExtractedPayloadRoot(string stagingRoot)
    {
        if (File.Exists(Path.Combine(stagingRoot, "ESNetauth_Pro.exe")))
            return stagingRoot;

        // Support zip archives that wrap all files inside a single top-level directory
        var topFiles = Directory.GetFiles(stagingRoot);
        var topDirs = Directory.GetDirectories(stagingRoot);
        if (topFiles.Length == 0 && topDirs.Length == 1 &&
            File.Exists(Path.Combine(topDirs[0], "ESNetauth_Pro.exe")))
        {
            return topDirs[0];
        }

        return stagingRoot;
    }

    public static void ValidateRequiredPackageFiles(string payloadRoot)
    {
        foreach (var required in RequiredPackageFiles)
        {
            var fullPath = Path.Combine(payloadRoot, required);
            if (!File.Exists(fullPath))
                throw new InvalidDataException($"更新包缺少必需文件：{required}");
            var fi = new FileInfo(fullPath);
            if (fi.Length == 0)
                throw new InvalidDataException($"更新包必需文件为空：{required}");
        }
    }

    public static (IReadOnlyList<string> ReplacedFiles, IReadOnlyList<string> BackupPaths) ApplyStagedUpdate(
        string payloadRoot,
        string destDir,
        string? backupTag = null,
        Action<string, string>? copyFileOverride = null)
    {
        if (string.IsNullOrWhiteSpace(payloadRoot) || !Directory.Exists(payloadRoot))
            throw new DirectoryNotFoundException($"解压目录不存在：{payloadRoot}");
        if (string.IsNullOrWhiteSpace(destDir) || !Directory.Exists(destDir))
            throw new DirectoryNotFoundException($"目标安装目录不存在：{destDir}");

        ValidateRequiredPackageFiles(payloadRoot);

        var tag = string.IsNullOrWhiteSpace(backupTag)
            ? $"old-upd-{DateTime.UtcNow.Ticks}"
            : backupTag.Trim();
        var copier = copyFileOverride ?? ((src, dst) => File.Copy(src, dst, overwrite: false));

        var appliedOps = new List<(string FileName, string DestPath, string? BackupPath, bool CopiedNew)>();
        try
        {
            foreach (var fileName in ReplaceableFileWhitelist)
            {
                if (!IsWhitelistedProgramFile(fileName) || IsProtectedUserDataFile(fileName))
                    continue;

                var srcPath = Path.Combine(payloadRoot, fileName);
                if (!File.Exists(srcPath))
                    continue;

                var destPath = Path.Combine(destDir, fileName);
                string? backupPath = null;
                if (File.Exists(destPath))
                {
                    backupPath = GenerateUniqueBackupPath(destPath, tag);
                    File.Move(destPath, backupPath);
                }

                var opIndex = appliedOps.Count;
                appliedOps.Add((fileName, destPath, backupPath, false));

                copier(srcPath, destPath);
                appliedOps[opIndex] = (fileName, destPath, backupPath, true);
            }

            if (appliedOps.Count == 0)
                throw new InvalidDataException("更新包中未找到可替换的白名单程序文件");

            var replaced = appliedOps.Select(op => op.FileName).ToList();
            var backups = appliedOps
                .Where(op => !string.IsNullOrEmpty(op.BackupPath))
                .Select(op => op.BackupPath!)
                .ToList();
            return (replaced, backups);
        }
        catch (Exception applyEx)
        {
            var rollbackErrors = new List<string>();
            for (var i = appliedOps.Count - 1; i >= 0; i--)
            {
                var op = appliedOps[i];
                try
                {
                    if (File.Exists(op.DestPath))
                    {
                        File.Delete(op.DestPath);
                    }
                    if (!string.IsNullOrEmpty(op.BackupPath) && File.Exists(op.BackupPath))
                    {
                        File.Move(op.BackupPath, op.DestPath);
                    }
                }
                catch (Exception rbEx)
                {
                    rollbackErrors.Add($"{op.FileName}: {rbEx.Message}");
                }
            }

            var applySummary = FormatExceptionForUi(applyEx);
            if (rollbackErrors.Count > 0)
            {
                throw new IOException(
                    $"应用更新失败（{applySummary}），部分文件回滚失败：{string.Join("; ", rollbackErrors)}",
                    applyEx);
            }

            throw new IOException($"应用更新失败，已自动回滚至原版本：{applySummary}", applyEx);
        }
    }

    private static string GenerateUniqueBackupPath(string destPath, string tag)
    {
        var candidate = $"{destPath}.{tag}";
        if (!File.Exists(candidate))
            return candidate;

        var counter = 1;
        while (true)
        {
            candidate = $"{destPath}.{tag}-{counter++}";
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    /// <summary>
    /// Creates a hidden update working directory inside <paramref name="destDir"/> (never %TEMP%).
    /// When running elevated on Windows, also applies a protected Administrators+SYSTEM-only DACL
    /// so non-elevated processes cannot tamper with staged files or restart scripts.
    /// </summary>
    public static string CreateSecureWorkDirectory(string destDir)
    {
        if (string.IsNullOrWhiteSpace(destDir) || !Directory.Exists(destDir))
            throw new DirectoryNotFoundException($"目标安装目录不存在：{destDir}");

        var fullDest = Path.GetFullPath(destDir);
        var workDir = Path.Combine(fullDest, $"{UpdateWorkDirPrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(workDir, File.GetAttributes(workDir) | FileAttributes.Hidden);
                if (IsRunningAsAdministrator())
                {
                    ApplyAdminOnlyAcl(workDir);
                }
            }
        }
        catch
        {
            TryDeleteDirectory(workDir);
            throw;
        }

        return workDir;
    }

    public static void CleanupWorkDirectory(string? workDir)
    {
        if (string.IsNullOrWhiteSpace(workDir))
            return;
        TryDeleteDirectory(workDir);
    }

    /// <summary>
    /// Phase 1 of GUI update: downloads/copies, verifies SHA-256, and extracts into a secure hidden work directory
    /// under <paramref name="destDir"/> without modifying any live program files.
    /// On failure or cancellation, automatically removes the work directory.
    /// </summary>
    public static async Task<PreparedUpdate> PrepareUpdateAsync(
        UpdateManifest manifest,
        string destDir,
        IProgress<UpdateProgress>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default,
        TimeSpan? perReadTimeout = null,
        TimeSpan? totalTimeout = null,
        long maxDownloadBytes = MaxPackageBytes)
    {
        if (manifest.IsRemotePackage)
        {
            var pkgUri = new Uri(manifest.ResolvedPackageSource, UriKind.Absolute);
            ValidateRemoteUrl(pkgUri, "远程更新包下载地址");
        }
        else if (IsUncPath(manifest.ResolvedPackageSource))
        {
            throw new FormatException("本地更新包不支持 UNC 网络共享路径");
        }

        var workDir = CreateSecureWorkDirectory(destDir);
        var zipPath = Path.Combine(workDir, "new.zip");
        var stagingDir = Path.Combine(workDir, "staging");

        try
        {
            // 1. Download (or copy local zip)
            progress?.Report(new UpdateProgress("downloading", 0, "正在获取更新包…"));
            if (manifest.IsRemotePackage)
            {
                await DownloadFileWithProgressAsync(
                    manifest.ResolvedPackageSource,
                    zipPath,
                    progress,
                    httpClient,
                    ct,
                    perReadTimeout ?? DefaultPerReadTimeout,
                    totalTimeout ?? DefaultDownloadTotalTimeout,
                    maxDownloadBytes).ConfigureAwait(false);
            }
            else
            {
                if (!File.Exists(manifest.ResolvedPackageSource))
                    throw new FileNotFoundException($"本地更新包不存在：{manifest.ResolvedPackageSource}", manifest.ResolvedPackageSource);

                var fi = new FileInfo(manifest.ResolvedPackageSource);
                if (fi.Length > maxDownloadBytes)
                    throw new InvalidDataException($"本地更新包体积过大（超过 {FormatBytes(maxDownloadBytes)}）");

                await CopyFileWithProgressAsync(manifest.ResolvedPackageSource, zipPath, maxDownloadBytes, progress, ct)
                    .ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            // 2. Verify SHA-256
            progress?.Report(new UpdateProgress("verifying", null, "正在校验更新包 SHA-256…"));
            var shaOk = await Task.Run(() => VerifyFileSha256(zipPath, manifest.Sha256, out var actual)
                ? (true, actual)
                : (false, actual), ct).ConfigureAwait(false);

            if (!shaOk.Item1)
            {
                throw new InvalidDataException(
                    $"更新包 SHA-256 校验失败（期望 {manifest.Sha256}，实际 {shaOk.Item2}），未对现有程序做任何改动。");
            }

            ct.ThrowIfCancellationRequested();

            // 3. Extract safely to staging and verify required files
            progress?.Report(new UpdateProgress("extracting", null, "正在解压更新包并校验文件完整性…"));
            var payloadRoot = await Task.Run(
                () => ExtractZipSafely(zipPath, stagingDir, ct: ct), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            // Remove zip immediately after extraction to reclaim disk space in workDir
            try { File.Delete(zipPath); } catch { /* best-effort */ }

            return new PreparedUpdate(manifest.Version, Path.GetFullPath(destDir), workDir, payloadRoot);
        }
        catch
        {
            TryDeleteDirectory(workDir);
            throw;
        }
    }

    /// <summary>
    /// Formats an exception for UI display, ALWAYS including the exception type name and useful diagnostics
    /// even when <see cref="Exception.Message"/> is empty (e.g. single-file bundle probe FileNotFoundException).
    /// </summary>
    public static string FormatExceptionForUi(Exception? ex)
    {
        if (ex is null)
            return "[UnknownException] (无异常对象)";

        var typeName = ex.GetType().Name;
        var msg = ex.Message?.Trim() ?? string.Empty;
        var extra = new List<string>();

        if (ex is FileNotFoundException fnf && !string.IsNullOrWhiteSpace(fnf.FileName) &&
            !msg.Contains(fnf.FileName, StringComparison.OrdinalIgnoreCase))
        {
            extra.Add($"FileName={fnf.FileName}");
        }
        else if (ex is FileLoadException fl && !string.IsNullOrWhiteSpace(fl.FileName) &&
                 !msg.Contains(fl.FileName, StringComparison.OrdinalIgnoreCase))
        {
            extra.Add($"FileName={fl.FileName}");
        }
        else if (ex is BadImageFormatException bif && !string.IsNullOrWhiteSpace(bif.FileName) &&
                 !msg.Contains(bif.FileName, StringComparison.OrdinalIgnoreCase))
        {
            extra.Add($"FileName={bif.FileName}");
        }

        if (string.IsNullOrWhiteSpace(msg))
        {
            extra.Insert(0, $"HResult=0x{ex.HResult:X8}");
            if (ex.InnerException is not null)
            {
                var innerMsg = string.IsNullOrWhiteSpace(ex.InnerException.Message)
                    ? $"HResult=0x{ex.InnerException.HResult:X8}"
                    : ex.InnerException.Message.Trim();
                extra.Add($"Inner={ex.InnerException.GetType().Name}: {innerMsg}");
            }
            return $"[{typeName}] ({string.Join(", ", extra)})";
        }

        return extra.Count > 0
            ? $"[{typeName}] {msg} ({string.Join(", ", extra)})"
            : $"[{typeName}] {msg}";
    }

    /// <summary>
    /// Appends a structured diagnostic record to <c>update-trace.log</c> inside <paramref name="destDir"/>.
    /// Never throws; safe to call during post-apply error handling and shutdown.
    /// </summary>
    public static void AppendUpdateTrace(string? destDir, string step, string message, Exception? ex = null)
    {
        if (string.IsNullOrWhiteSpace(destDir))
            return;

        try
        {
            if (!Directory.Exists(destDir))
                return;

            var logPath = Path.Combine(destDir, UpdateTraceLogFileName);
            var sb = new StringBuilder(512);
            sb.Append('[')
              .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
              .Append("] [PID=")
              .Append(Environment.ProcessId)
              .Append("] [")
              .Append(step)
              .Append("] ")
              .AppendLine(message);

            if (ex is not null)
            {
                sb.Append("  ExceptionType: ").AppendLine(ex.GetType().FullName ?? ex.GetType().Name);
                sb.Append("  HResult: 0x").AppendLine(ex.HResult.ToString("X8", CultureInfo.InvariantCulture));
                sb.Append("  Message: ").AppendLine(string.IsNullOrWhiteSpace(ex.Message) ? "<empty>" : ex.Message);

                if (ex is FileNotFoundException fnf && !string.IsNullOrWhiteSpace(fnf.FileName))
                    sb.Append("  FileName: ").AppendLine(fnf.FileName);
                else if (ex is FileLoadException fl && !string.IsNullOrWhiteSpace(fl.FileName))
                    sb.Append("  FileName: ").AppendLine(fl.FileName);
                else if (ex is BadImageFormatException bif && !string.IsNullOrWhiteSpace(bif.FileName))
                    sb.Append("  FileName: ").AppendLine(bif.FileName);

                var inner = ex.InnerException;
                var depth = 0;
                while (inner is not null && depth < 8)
                {
                    sb.Append("  Inner[").Append(depth).Append("]: ")
                      .Append(inner.GetType().FullName ?? inner.GetType().Name)
                      .Append(" (HResult=0x").Append(inner.HResult.ToString("X8", CultureInfo.InvariantCulture))
                      .Append(") Message=").AppendLine(string.IsNullOrWhiteSpace(inner.Message) ? "<empty>" : inner.Message);
                    inner = inner.InnerException;
                    depth++;
                }

                sb.AppendLine("  ToString:");
                sb.AppendLine(ex.ToString());
            }

            lock (TraceLogLock)
            {
                try
                {
                    var fi = new FileInfo(logPath);
                    if (fi.Exists && fi.Length > MaxTraceLogBytes)
                    {
                        var backup = logPath + ".1";
                        File.Move(logPath, backup, overwrite: true);
                    }
                }
                catch
                {
                    // Ignore rotation failure
                }

                File.AppendAllText(logPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }
        catch
        {
            // Trace logging must never break update execution
        }
    }

    /// <summary>
    /// Preloads managed assemblies and prepares post-apply/restart/shutdown methods BEFORE
    /// <c>ESNetauth_Pro.exe</c> is replaced on disk.
    /// Critical for PublishSingleFile=true: once the running .exe is moved and overwritten with a new bundle,
    /// lazy on-demand assembly loads (such as System.Diagnostics.Process or System.Console) probe the replaced
    /// .exe path and fail with an empty-message FileNotFoundException (0x80070002).
    /// </summary>
    public static void PreloadPostApplyDependencies(string? traceDir = null)
    {
        var loadedCount = 0;
        var failedLoads = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryLoadReferenced(Assembly? root, bool recurseSystemDeps)
        {
            if (root is null)
                return;

            AssemblyName[] refs;
            try
            {
                refs = root.GetReferencedAssemblies();
            }
            catch
            {
                return;
            }

            foreach (var asmName in refs)
            {
                var key = asmName.Name ?? asmName.FullName;
                if (string.IsNullOrWhiteSpace(key) || !visited.Add(key))
                    continue;

                try
                {
                    var loaded = Assembly.Load(asmName);
                    loadedCount++;
                    if (recurseSystemDeps &&
                        (key.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)))
                    {
                        TryLoadReferenced(loaded, recurseSystemDeps: false);
                    }
                }
                catch (Exception ex)
                {
                    failedLoads.Add($"{key}:{ex.GetType().Name}");
                }
            }
        }

        try
        {
            TryLoadReferenced(typeof(UpdateService).Assembly, recurseSystemDeps: false);
            var entry = Assembly.GetEntryAssembly();
            if (entry is not null && entry != typeof(UpdateService).Assembly)
                TryLoadReferenced(entry, recurseSystemDeps: false);

            // Explicitly load 1-hop dependencies of post-apply / restart / shutdown BCL assemblies
            TryLoadReferenced(typeof(Process).Assembly, recurseSystemDeps: false);
            TryLoadReferenced(typeof(JsonSerializer).Assembly, recurseSystemDeps: false);
            TryLoadReferenced(typeof(Console).Assembly, recurseSystemDeps: false);
        }
        catch (Exception ex)
        {
            AppendUpdateTrace(traceDir, "PreloadPostApplyDependencies", "Assembly graph preload encountered error", ex);
        }

        // Warm up exact types, serializers, encodings, and JIT methods used after ESNetauth_Pro.exe is replaced
        try
        {
            _ = GetCurrentProcessIdentity();

            var warmupPsi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory
            };
            warmupPsi.ArgumentList.Add("-NoProfile");
            warmupPsi.Environment["ESN_UPD_WARMUP"] = "1";

            _ = JsonSerializer.Serialize(
                new RestartHelperParams(0, 0, string.Empty, string.Empty, string.Empty, string.Empty, []),
                RestartParamsJsonOptions);
            _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            _ = Convert.ToBase64String(Encoding.Unicode.GetBytes("exit 0"));
            _ = new InvalidOperationException("warmup").ToString();
            _ = FormatExceptionForUi(new FileNotFoundException(string.Empty, "warmup"));

            string[] methodsToPrepare =
            [
                nameof(WriteRestartHelperFiles),
                nameof(LaunchRestartHelper),
                nameof(LaunchFallbackRestartHelper),
                nameof(LaunchRestartHelperForResult),
                nameof(CleanupWorkDirectory),
                nameof(AppendUpdateTrace),
                nameof(FormatExceptionForUi)
            ];
            foreach (var name in methodsToPrepare)
            {
                foreach (var mi in typeof(UpdateService).GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (string.Equals(mi.Name, name, StringComparison.Ordinal) && !mi.IsGenericMethodDefinition)
                    {
                        try { RuntimeHelpers.PrepareMethod(mi.MethodHandle); } catch { /* best-effort */ }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppendUpdateTrace(traceDir, "PreloadPostApplyDependencies", "Type/JIT warmup encountered error", ex);
        }

        if (!string.IsNullOrWhiteSpace(traceDir))
        {
            var note = failedLoads.Count > 0
                ? $"Preloaded {loadedCount} assemblies (non-fatal skipped: {string.Join(", ", failedLoads.Take(8))})"
                : $"Preloaded {loadedCount} assemblies cleanly";
            AppendUpdateTrace(traceDir, "PreloadPostApplyDependencies", note);
        }
    }

    /// <summary>
    /// Phase 2 of GUI update (run AFTER host & mihomo are cleanly stopped):
    /// preloads post-apply dependencies and captures process identity BEFORE replacing <c>ESNetauth_Pro.exe</c>,
    /// replaces whitelisted files with rollback protection, then finalizes static restart.ps1 + restart-params.json.
    /// Once <see cref="ApplyStagedUpdate"/> succeeds, post-apply cleanup/helper errors NEVER roll back or throw;
    /// they are logged to <c>update-trace.log</c> and recorded on <see cref="ApplyUpdateResult.PostApplyWarning"/>.
    /// </summary>
    public static ApplyUpdateResult ApplyPreparedUpdate(
        PreparedUpdate prepared,
        IProgress<UpdateProgress>? progress = null,
        int restartTimeoutSeconds = 45,
        bool showDialogOnTimeout = true,
        Func<string, int, long, string, string, string, IEnumerable<string>, int, bool, (string ScriptPath, string ParamsPath)>? writeRestartHelperOverride = null)
    {
        var effectiveTimeout = restartTimeoutSeconds > 0 ? restartTimeoutSeconds : 45;
        AppendUpdateTrace(
            prepared.DestDir,
            "ApplyPreparedUpdate.Start",
            $"Version={prepared.Version}, DestDir={prepared.DestDir}, WorkDir={prepared.WorkDir}, PayloadRoot={prepared.PayloadRoot}");

        // 1. Preload ALL single-file assemblies & JIT post-apply methods BEFORE ESNetauth_Pro.exe is moved/replaced.
        PreloadPostApplyDependencies(prepared.DestDir);

        // 2. Capture our own process identity BEFORE replacing ESNetauth_Pro.exe (avoids lazy Process load after replace).
        var targetExe = Path.Combine(prepared.DestDir, "ESNetauth_Pro.exe");
        var (pid, startTicks, procName) = GetCurrentProcessIdentity();
        AppendUpdateTrace(
            prepared.DestDir,
            "GetCurrentProcessIdentity",
            $"PID={pid}, StartTimeUtcTicks={startTicks}, ProcessName={procName}");

        var helperWriter = writeRestartHelperOverride ?? WriteRestartHelperFiles;

        // The helper is written only after replacement, when its complete backup list is known.
        try
        {
            progress?.Report(new UpdateProgress("applying", null, "正在替换程序文件（保留所有用户配置与数据）…"));
        }
        catch (Exception ex)
        {
            AppendUpdateTrace(prepared.DestDir, "ProgressReport.Applying", "Non-fatal progress callback error", ex);
        }

        // 3. Replace whitelisted program files with full rollback protection.
        IReadOnlyList<string> replaced;
        IReadOnlyList<string> backups;
        try
        {
            (replaced, backups) = ApplyStagedUpdate(prepared.PayloadRoot, prepared.DestDir);
        }
        catch (Exception ex)
        {
            AppendUpdateTrace(prepared.DestDir, "ApplyStagedUpdate", "File replacement failed", ex);
            throw;
        }

        AppendUpdateTrace(
            prepared.DestDir,
            "ApplyStagedUpdate",
            $"File replacement succeeded: replaced=[{string.Join(", ", replaced)}], backups={backups.Count}");

        // === POINT OF NO RETURN: Program files are now updated on disk. ===
        // Never throw or claim rollback from here on; log any post-apply issue and degrade gracefully.
        var postApplyWarnings = new List<string>();

        // 4. Reclaim extracted staging files immediately (best-effort).
        var stagingDir = Path.Combine(prepared.WorkDir, "staging");
        if (!TryDeleteDirectory(stagingDir, prepared.DestDir, "CleanupStagingDir"))
        {
            postApplyWarnings.Add("清理 staging 临时目录失败（将在重启后继续清理）");
        }

        // 5. Finalize restart.ps1 + restart-params.json with actual backup file paths.
        var scriptPath = string.Empty;
        var paramsPath = string.Empty;
        try
        {
            (scriptPath, paramsPath) = helperWriter(
                prepared.WorkDir,
                pid,
                startTicks,
                procName,
                targetExe,
                prepared.DestDir,
                backups,
                effectiveTimeout,
                showDialogOnTimeout);
            AppendUpdateTrace(
                prepared.DestDir,
                "WriteRestartHelperFiles",
                $"Finalized helper files: script={scriptPath}, params={paramsPath}, backups={backups.Count}");
        }
        catch (Exception ex)
        {
            AppendUpdateTrace(
                prepared.DestDir,
                "WriteRestartHelperFiles",
                "Failed to finalize restart helper files after files were replaced; preserving replaced files",
                ex);
            postApplyWarnings.Add($"写入重启辅助文件失败：{FormatExceptionForUi(ex)}");

            // A partial file is unusable. Leave the helper paths empty to select the fallback.
        }

        try
        {
            progress?.Report(new UpdateProgress("restarting", 100, $"更新已就绪（共替换 {replaced.Count} 个文件），正在自动重启…"));
        }
        catch (Exception ex)
        {
            AppendUpdateTrace(prepared.DestDir, "ProgressReport.Restarting", "Non-fatal progress callback error after apply", ex);
            postApplyWarnings.Add($"更新进度回调异常：{FormatExceptionForUi(ex)}");
        }

        var warningText = postApplyWarnings.Count > 0 ? string.Join("；", postApplyWarnings) : null;
        return new ApplyUpdateResult(
            ReplacedFiles: replaced,
            BackupPaths: backups,
            TempWorkDir: prepared.WorkDir,
            RestartScriptPath: scriptPath,
            RestartParamsPath: paramsPath,
            PostApplyWarning: warningText,
            DestDir: prepared.DestDir,
            ProcessId: pid,
            ProcessStartTimeUtcTicks: startTicks,
            ProcessName: procName,
            RestartTimeoutSeconds: effectiveTimeout,
            ShowDialogOnTimeout: showDialogOnTimeout);
    }

    public static async Task<ApplyUpdateResult> DownloadVerifyAndApplyAsync(
        UpdateManifest manifest,
        string destDir,
        IProgress<UpdateProgress>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default,
        TimeSpan? perReadTimeout = null,
        TimeSpan? totalTimeout = null,
        long maxDownloadBytes = MaxPackageBytes)
    {
        var prepared = await PrepareUpdateAsync(
            manifest, destDir, progress, httpClient, ct, perReadTimeout, totalTimeout, maxDownloadBytes)
            .ConfigureAwait(false);

        try
        {
            return await Task.Run(() => ApplyPreparedUpdate(prepared, progress), ct).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteDirectory(prepared.WorkDir);
            throw;
        }
    }

    public static string GetStaticRestartHelperScript() => StaticRestartHelperScript;

    public static string GetStaticFallbackRestartCommand() => StaticFallbackRestartCommand;

    public static (string ScriptPath, string ParamsPath) WriteRestartHelperFiles(
        string workDir,
        int currentPid,
        long startTimeUtcTicks,
        string processName,
        string targetExePath,
        string workingDirectory,
        IEnumerable<string> backupFiles,
        int timeoutSeconds = 45,
        bool showDialogOnTimeout = true)
    {
        Directory.CreateDirectory(workDir);

        var cleanBackups = backupFiles
            .Where(bf => !string.IsNullOrWhiteSpace(bf))
            .ToList();

        var helperParams = new RestartHelperParams(
            WaitPid: currentPid,
            WaitStartTimeUtcTicks: startTimeUtcTicks,
            WaitProcessName: processName ?? string.Empty,
            TargetExe: targetExePath,
            WorkDir: workingDirectory,
            CleanupDir: workDir,
            BackupFiles: cleanBackups,
            TimeoutSeconds: timeoutSeconds > 0 ? timeoutSeconds : 45,
            ShowDialogOnTimeout: showDialogOnTimeout);

        var paramsPath = Path.Combine(workDir, "restart-params.json");
        var paramsJson = JsonSerializer.Serialize(helperParams, RestartParamsJsonOptions) + Environment.NewLine;
        File.WriteAllText(paramsPath, paramsJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var scriptPath = Path.Combine(workDir, "restart.ps1");
        File.WriteAllText(scriptPath, StaticRestartHelperScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        return (scriptPath, paramsPath);
    }

    public static void LaunchRestartHelper(string scriptPath, string? paramsPath = null)
    {
        if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
            throw new FileNotFoundException($"重启辅助脚本不存在：{scriptPath}", scriptPath);

        var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var psExe = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(psExe))
            psExe = "powershell.exe";

        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Use System32 as working directory (admin-only, and ensures PowerShell holds no handle on cleanupDir)
            WorkingDirectory = Directory.Exists(systemDir) ? systemDir : Environment.CurrentDirectory
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        if (!string.IsNullOrWhiteSpace(paramsPath))
        {
            psi.ArgumentList.Add("-ParamsPath");
            psi.ArgumentList.Add(paramsPath);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
            throw new InvalidOperationException("无法启动自动重启辅助进程");
    }

    /// <summary>
    /// Launches the restart helper for an <see cref="ApplyUpdateResult"/>: prefers the written
    /// <c>restart.ps1</c> + <c>restart-params.json</c> files, and automatically falls back to the
    /// static env-var PowerShell helper if helper files could not be written or launched.
    /// </summary>
    public static void LaunchRestartHelperForResult(ApplyUpdateResult result)
    {
        var traceDir = !string.IsNullOrWhiteSpace(result.DestDir)
            ? result.DestDir
            : Path.GetDirectoryName(result.TempWorkDir);

        if (result.HasRestartHelperFiles)
        {
            try
            {
                LaunchRestartHelper(result.RestartScriptPath, result.RestartParamsPath);
                AppendUpdateTrace(
                    traceDir,
                    "LaunchRestartHelper",
                    $"Launched restart helper cleanly: script={result.RestartScriptPath}");
                return;
            }
            catch (Exception ex)
            {
                AppendUpdateTrace(
                    traceDir,
                    "LaunchRestartHelper",
                    "File-based restart helper failed; attempting static env-var fallback helper",
                    ex);
            }
        }
        else
        {
            AppendUpdateTrace(
                traceDir,
                "LaunchRestartHelper",
                "Restart helper files unavailable; attempting static env-var fallback helper");
        }

        var destDir = !string.IsNullOrWhiteSpace(result.DestDir)
            ? result.DestDir
            : (Path.GetDirectoryName(result.TempWorkDir) ?? AppContext.BaseDirectory);
        var targetExe = Path.Combine(destDir, "ESNetauth_Pro.exe");
        var pid = result.ProcessId > 0 ? result.ProcessId : Environment.ProcessId;

        LaunchFallbackRestartHelper(
            waitPid: pid,
            startTimeUtcTicks: result.ProcessStartTimeUtcTicks,
            processName: string.IsNullOrWhiteSpace(result.ProcessName) ? "ESNetauth_Pro" : result.ProcessName,
            targetExePath: targetExe,
            workingDirectory: destDir,
            cleanupDir: result.TempWorkDir,
            timeoutSeconds: result.RestartTimeoutSeconds,
            showDialogOnTimeout: result.ShowDialogOnTimeout,
            backupFiles: result.BackupPaths);

        AppendUpdateTrace(
            traceDir,
            "LaunchFallbackRestartHelper",
            $"Launched static env-var fallback restart helper cleanly: target={targetExe}");
    }

    /// <summary>
    /// Launches a 100% static PowerShell restart helper (encoded command, zero string interpolation)
    /// that reads all parameters from <c>ESN_UPD_*</c> environment variables.
    /// </summary>
    public static void LaunchFallbackRestartHelper(
        int waitPid,
        long startTimeUtcTicks,
        string processName,
        string targetExePath,
        string workingDirectory,
        string? cleanupDir = null,
        int timeoutSeconds = 45,
        bool showDialogOnTimeout = true,
        IReadOnlyList<string>? backupFiles = null)
    {
        if (string.IsNullOrWhiteSpace(targetExePath) || !File.Exists(targetExePath))
            throw new FileNotFoundException($"目标重启程序不存在：{targetExePath}", targetExePath);

        var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var psExe = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(psExe))
            psExe = "powershell.exe";

        var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(StaticFallbackRestartCommand));
        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Directory.Exists(systemDir) ? systemDir : Environment.CurrentDirectory
        };
        psi.Environment["ESN_UPD_WAIT_PID"] = waitPid.ToString(CultureInfo.InvariantCulture);
        psi.Environment["ESN_UPD_WAIT_TICKS"] = startTimeUtcTicks.ToString(CultureInfo.InvariantCulture);
        psi.Environment["ESN_UPD_WAIT_NAME"] = processName ?? string.Empty;
        psi.Environment["ESN_UPD_TARGET_EXE"] = targetExePath;
        psi.Environment["ESN_UPD_WORK_DIR"] = workingDirectory ?? string.Empty;
        psi.Environment["ESN_UPD_CLEANUP_DIR"] = cleanupDir ?? string.Empty;
        psi.Environment["ESN_UPD_TIMEOUT"] = (timeoutSeconds > 0 ? timeoutSeconds : 45).ToString(CultureInfo.InvariantCulture);
        psi.Environment["ESN_UPD_SHOW_DIALOG"] = showDialogOnTimeout ? "1" : "0";
        psi.Environment["ESN_UPD_BACKUPS"] = JsonSerializer.Serialize(backupFiles ?? []);

        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encodedCommand);

        using var proc = Process.Start(psi);
        if (proc is null)
            throw new InvalidOperationException("无法启动兜底自动重启辅助进程");
    }

    public static void CleanupStaleWorkDirectories(string? directory, TimeSpan? staleWorkDirMinAge = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;

        try
        {
            // Only the helper that observed successful startup may delete its exact backup set.
            var minAge = staleWorkDirMinAge ?? TimeSpan.FromDays(7);
            var cutoffUtc = DateTime.UtcNow - minAge;
            foreach (var subDir in Directory.EnumerateDirectories(directory, $"{UpdateWorkDirPrefix}*"))
            {
                try
                {
                    if (!Guid.TryParseExact(Path.GetFileName(subDir)[UpdateWorkDirPrefix.Length..], "N", out _) ||
                        File.GetAttributes(subDir).HasFlag(FileAttributes.ReparsePoint)) continue;
                    var lastWriteUtc = Directory.GetLastWriteTimeUtc(subDir);
                    if (lastWriteUtc <= cutoffUtc)
                        Directory.Delete(subDir, recursive: true);
                }
                catch
                {
                    // Ignore active or inaccessible work dirs
                }
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    public static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            // Timeouts are enforced explicitly via linked CancellationTokenSources covering both headers and body reads
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ESNetauth_Pro/{GetCurrentAppVersion()}");
        return client;
    }

    private static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        TimeSpan perHopTimeout,
        CancellationToken totalCt,
        CancellationToken callerCt)
    {
        var currentUri = initialUri;
        ValidateRemoteUrl(currentUri, "远程更新地址");

        for (var redirectCount = 0; ; redirectCount++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            using var hopCts = CancellationTokenSource.CreateLinkedTokenSource(totalCt);
            hopCts.CancelAfter(perHopTimeout);

            HttpResponseMessage resp;
            try
            {
                resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hopCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
            {
                throw new TimeoutException($"请求远程更新服务器超时（{(int)Math.Ceiling(perHopTimeout.TotalSeconds)} 秒无响应）");
            }

            if (!IsRedirectStatus(resp.StatusCode))
                return resp;

            var location = resp.Headers.Location;
            resp.Dispose();
            if (req.Headers.Authorization is not null || req.Headers.Contains("X-ESNetauth-Token") ||
                req.Headers.Contains("Cookie") || req.Headers.ProxyAuthorization is not null)
                throw new InvalidOperationException("禁止转发带有凭据的更新请求。");

            if (redirectCount >= MaxRedirects)
                throw new InvalidOperationException($"更新源重定向次数过多（超过 {MaxRedirects} 次），已中止");

            if (location is null)
                throw new InvalidOperationException("更新源返回了重定向状态码，但缺少 Location 响应头");

            Uri nextUri;
            if (location.IsAbsoluteUri)
            {
                nextUri = location;
            }
            else if (!Uri.TryCreate(currentUri, location, out nextUri!))
            {
                throw new InvalidOperationException($"无法解析重定向目标地址：{location}");
            }

            var currentIsHttps = currentUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            if (currentIsHttps && !nextUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"已拦截不安全的协议降级重定向（HTTPS -> {nextUri.Scheme.ToUpperInvariant()}）：{nextUri.AbsoluteUri}");
            }

            try
            {
                ValidateRemoteUrl(nextUri, "重定向后的更新地址", disallowHttpEvenIfLoopback: currentIsHttps);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException(ex.Message, ex);
            }

            currentUri = nextUri;
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task DownloadFileWithProgressAsync(
        string url,
        string destPath,
        IProgress<UpdateProgress>? progress,
        HttpClient? httpClient,
        CancellationToken ct,
        TimeSpan perReadTimeout,
        TimeSpan totalTimeout,
        long maxBytes)
    {
        var initialUri = new Uri(url, UriKind.Absolute);
        ValidateRemoteUrl(initialUri, "远程更新包下载地址");

        if (perReadTimeout > totalTimeout)
            perReadTimeout = totalTimeout;

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        totalCts.CancelAfter(totalTimeout);

        var ownsClient = httpClient is null;
        var client = httpClient ?? CreateHttpClient();
        try
        {
            using var resp = await SendWithSafeRedirectsAsync(
                client, initialUri, perReadTimeout, totalCts.Token, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength;
            if (totalBytes is > 0 && totalBytes.Value > maxBytes)
            {
                throw new InvalidDataException(
                    $"更新包体积超出安全上限（{FormatBytes(totalBytes.Value)} > {FormatBytes(maxBytes)}）");
            }

            await using var src = await resp.Content.ReadAsStreamAsync(totalCts.Token).ConfigureAwait(false);
            await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await CopyStreamWithProgressAsync(
                src, dst, totalBytes, maxBytes, "下载", progress, perReadTimeout, totalCts.Token, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"下载更新包超时（超过 {(int)Math.Ceiling(totalTimeout.TotalSeconds)} 秒）");
        }
        finally
        {
            if (ownsClient)
                client.Dispose();
        }
    }

    private static async Task CopyFileWithProgressAsync(
        string sourcePath,
        string destPath,
        long maxBytes,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct)
    {
        var totalBytes = new FileInfo(sourcePath).Length;
        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await CopyStreamWithProgressAsync(
            src, dst, totalBytes, maxBytes, "读取本地包", progress, Timeout.InfiniteTimeSpan, ct, ct).ConfigureAwait(false);
    }

    private static async Task CopyStreamWithProgressAsync(
        Stream src,
        Stream dst,
        long? totalBytes,
        long maxBytes,
        string verb,
        IProgress<UpdateProgress>? progress,
        TimeSpan perReadTimeout,
        CancellationToken totalCt,
        CancellationToken callerCt)
    {
        var buffer = new byte[81920];
        long totalRead = 0;
        var lastReportedPct = -1;
        var lastReportTick = Environment.TickCount64;

        while (true)
        {
            int read;
            if (perReadTimeout != Timeout.InfiniteTimeSpan)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(totalCt);
                readCts.CancelAfter(perReadTimeout);
                try
                {
                    read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        totalCt.IsCancellationRequested
                            ? $"更新包{verb}总时间超时"
                            : $"更新包{verb}流读取超时（{(int)Math.Ceiling(perReadTimeout.TotalSeconds)} 秒无数据），连接可能已中断");
                }
            }
            else
            {
                read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), totalCt).ConfigureAwait(false);
            }

            if (read == 0)
                break;

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidDataException(
                    $"更新包体积超出安全上限（超过 {FormatBytes(maxBytes)}），已中止{verb}");
            }

            await dst.WriteAsync(buffer.AsMemory(0, read), totalCt).ConfigureAwait(false);

            if (totalBytes is > 0)
            {
                var pct = (int)Math.Clamp((totalRead * 100L) / totalBytes.Value, 0, 100);
                var now = Environment.TickCount64;
                if (pct != lastReportedPct && (pct == 100 || now - lastReportTick >= 80))
                {
                    lastReportedPct = pct;
                    lastReportTick = now;
                    progress?.Report(new UpdateProgress(
                        "downloading",
                        pct,
                        $"正在{verb}更新包… {pct}% ({FormatBytes(totalRead)} / {FormatBytes(totalBytes.Value)})"));
                }
            }
            else
            {
                var now = Environment.TickCount64;
                if (now - lastReportTick >= 200)
                {
                    lastReportTick = now;
                    progress?.Report(new UpdateProgress(
                        "downloading",
                        null,
                        $"正在{verb}更新包… {FormatBytes(totalRead)}"));
                }
            }
        }

        await dst.FlushAsync(totalCt).ConfigureAwait(false);
        progress?.Report(new UpdateProgress("downloading", 100, $"{verb}完成（{FormatBytes(totalRead)}）"));
    }

    private static async Task<string> ReadBoundedTextAsync(
        Stream stream,
        long maxBytes,
        TimeSpan perReadTimeout,
        CancellationToken totalCt,
        CancellationToken callerCt)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        long total = 0;
        while (true)
        {
            int n;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(totalCt))
            {
                readCts.CancelAfter(perReadTimeout);
                try
                {
                    n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        totalCt.IsCancellationRequested
                            ? "读取更新清单超时"
                            : $"读取更新清单流超时（{(int)Math.Ceiling(perReadTimeout.TotalSeconds)} 秒无数据）");
                }
            }

            if (n == 0)
                break;
            total += n;
            if (total > maxBytes)
                throw new InvalidDataException($"更新清单体积过大（超过 {maxBytes / 1024} KB）");
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static (int Pid, long StartTimeUtcTicks, string ProcessName) GetCurrentProcessIdentity()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return (proc.Id, proc.StartTime.ToUniversalTime().Ticks, proc.ProcessName);
        }
        catch
        {
            return (Environment.ProcessId, 0L, "ESNetauth_Pro");
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    private static bool TryDeleteDirectory(string path, string? traceDir = null, string? traceStep = null)
    {
        try
        {
            if (!Directory.Exists(path))
                return true;

            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                    }
                    catch
                    {
                        // Best-effort attribute normalization
                    }
                }
            }
            catch
            {
                // Ignore enumeration error and still attempt recursive delete
            }

            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(traceDir))
            {
                AppendUpdateTrace(
                    traceDir,
                    traceStep ?? "TryDeleteDirectory",
                    $"Failed to delete directory (best-effort): {path}",
                    ex);
            }
            return false;
        }
    }

    internal static bool IsRunningAsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var tokenHandle))
            return false;

        try
        {
            var elevationSize = Marshal.SizeOf<TokenElevation>();
            var elevationPtr = Marshal.AllocHGlobal(elevationSize);
            try
            {
                if (!GetTokenInformation(tokenHandle, TokenInformationClassElevation, elevationPtr, (uint)elevationSize, out _))
                    return false;
                var elevation = Marshal.PtrToStructure<TokenElevation>(elevationPtr);
                return elevation.TokenIsElevated != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(elevationPtr);
            }
        }
        finally
        {
            _ = CloseHandle(tokenHandle);
        }
    }

    private static void ApplyAdminOnlyAcl(string directoryPath)
    {
        // Protected DACL: Full Access ONLY for SYSTEM (SY) and Built-in Administrators (BA), inherited by children
        const string sddl = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl, SddlRevision1, out var pSd, out _))
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException($"无法构造管理员独占 ACL（错误码 {err}）");
        }

        try
        {
            if (!GetSecurityDescriptorDacl(pSd, out var daclPresent, out var pDacl, out _) ||
                !daclPresent || pDacl == IntPtr.Zero)
            {
                throw new IOException("无法提取管理员独占 DACL");
            }

            var rc = SetNamedSecurityInfoW(
                directoryPath,
                SeFileObject,
                DaclSecurityInformation | ProtectedDaclSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                pDacl,
                IntPtr.Zero);
            if (rc != 0)
            {
                throw new IOException($"设置更新工作目录管理员独占权限失败（错误码 {rc}）");
            }
        }
        finally
        {
            _ = LocalFree(pSd);
        }
    }

    private const uint TokenQuery = 0x0008;
    private const int TokenInformationClassElevation = 20;
    private const uint SddlRevision1 = 1;
    private const int SeFileObject = 1;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public uint TokenIsElevated;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        out bool lpbDaclPresent,
        out IntPtr pDacl,
        out bool lpbDaclDefaulted);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);
}
