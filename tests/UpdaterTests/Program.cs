using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ESNetauthPro.Gui.Services;

// Run this test apphost as a dummy replacement. This exercises the real
// acknowledgement protocol without cmd.exe, path quoting or code-page changes.
if (args.Any(x => x.StartsWith("--update-ready=", StringComparison.Ordinal)))
{
    if (File.Exists("simulate-init-failure")) return 12;
    if (!UpdateService.SignalReady(args)) return 13;
    File.WriteAllText("fallback_launched.txt", "ok");
    return 0;
}
var dummyExe = Path.Combine(AppContext.BaseDirectory, "UpdaterTests.exe");
var passed = 0;
var failed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception($"Assertion failed: {message}");
}

void AssertThrows<TEx>(Action action, string message) where TEx : Exception
{
    try
    {
        action();
    }
    catch (TEx)
    {
        return;
    }
    catch (Exception ex)
    {
        throw new Exception($"Expected {typeof(TEx).Name} ({message}), got {ex.GetType().Name}: {ex.Message}");
    }
    throw new Exception($"Expected {typeof(TEx).Name} ({message}), but no exception was thrown");
}

async Task AssertThrowsAsync<TEx>(Func<Task> action, string message) where TEx : Exception
{
    try
    {
        await action();
    }
    catch (TEx)
    {
        return;
    }
    catch (Exception ex)
    {
        throw new Exception($"Expected {typeof(TEx).Name} ({message}), got {ex.GetType().Name}: {ex.Message}");
    }
    throw new Exception($"Expected {typeof(TEx).Name} ({message}), but no exception was thrown");
}

async Task RunTest(string name, Func<Task> body)
{
    try
    {
        await body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

string MakeTempDir()
{
    var dir = Path.Combine(Path.GetTempPath(), $"esnetauth-updater-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    return dir;
}

void CreateZip(string zipPath, Dictionary<string, string> entries)
{
    using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write);
    using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
    foreach (var (entryName, content) in entries)
    {
        var e = archive.CreateEntry(entryName);
        using var writer = new StreamWriter(e.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}

await RunTest("rc2_rules_offline_staging_and_recovery", async () =>
{
    var dir = MakeTempDir();
    try
    {
        var initial = new RulePack(new DateOnly(2026, 1, 1), "domain"u8.ToArray(), "address"u8.ToArray());
        var store = new RuleDataService(dir, () => initial);
        var path = Path.Combine(dir, "GeoSite.dat");
        var ip = Path.Combine(dir, "geoip.metadb");
        File.WriteAllText(Path.Combine(dir,"rules.txt"),"custom");
        Assert(store.Prepare().Date == initial.Date && File.ReadAllText(path) == "domain", "cold startup");
        bool corrupt = true, hostile = false;
        static object Asset(string name, int id, byte[] data) => new {
            name, id, size = data.Length, digest = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))
        };
        using var client = new HttpClient(new StubRedirectHandler(req =>
        {
            var u = req.RequestUri!;
            Assert(u.Host == "api.github.com", "unexpected source");
            if (u.AbsolutePath.EndsWith("/tags/latest"))
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
                    published_at = "2026-01-02T00:00:00Z",
                    assets = new[] { Asset("geosite.dat",1,"NEW"u8.ToArray()), Asset("geoip.metadb",2,"IP2"u8.ToArray()) }
                })) };
            if (hostile) return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://attacker.example/redirect") } };
            return new(HttpStatusCode.OK) { Content = new StringContent(u.AbsolutePath.EndsWith("/1") ? "NEW" : corrupt ? "BAD" : "IP2") };
        }));
        await AssertThrowsAsync<InvalidDataException>(() => store.StageAsync(false,client,default),"second digest");
        hostile = true;
        await AssertThrowsAsync<InvalidDataException>(() => store.StageAsync(false,client,default),"asset source");
        hostile = corrupt = false;
        await store.StageAsync(false,client,default);
        Assert(File.ReadAllText(path) == "domain" && File.ReadAllText(ip) == "address", "active pair unchanged");
        Assert(store.Prepare().Date == initial.Date.AddDays(1) && File.ReadAllText(ip) == "IP2", "next launch");
        Assert(store.Prepare().Date == initial.Date.AddDays(1) && File.ReadAllText(path) == "NEW", "keep update");
        File.WriteAllText(ip, "BAD");
        Assert(store.Prepare().Date == initial.Date && File.ReadAllText(path) == "domain", "corruption recovery");
        await store.StageAsync(false,client,default);
        store.Prepare();
        await store.StageAsync(true,client,default);
        Assert(File.ReadAllText(path) == "NEW" && store.Prepare().Date == initial.Date, "restore on restart");
        Assert(File.ReadAllText(Path.Combine(dir,"rules.txt")) == "custom", "preserve user exceptions");
    }
    finally { Directory.Delete(dir,true); }
});

await RunTest("rc2_daily_traffic_sources_and_reset", () =>
{
    var dir = MakeTempDir();
    try
    {
        var date = new DateOnly(2026,1,2);
        var meter = new RouteMeter(dir, date);
        long stamp = new DateTimeOffset(date.ToDateTime(new TimeOnly(12,0), DateTimeKind.Local)).ToUnixTimeSeconds();
        long tomorrow = new DateTimeOffset(date.AddDays(1).ToDateTime(new TimeOnly(12,0), DateTimeKind.Local)).ToUnixTimeSeconds();
        meter.RecordLoops(date,false,5,stamp);
        meter.RecordLoops(date,false,5,stamp);
        meter.RecordLoops(date,true,2,stamp+1);
        Assert(meter.Blocked==7 && meter.LastBlocked==stamp+1,"loop stats without duplication");
        meter.Record(date, false, 100, 40);
        meter.Record(date, true, 10, 20);
        meter.Record(date, false, 120, 40);
        meter.Record(date, true, 10, 20);
        Assert(meter.Direct == 130 && meter.Proxied == 60,"monotonic + independent sources");
        meter.ResetGateway();
        meter.Record(date,true,30,5);
        meter.RecordLoops(date,true,2,stamp+2);
        meter.Save();
        var other = new RouteMeter(dir,date);
        Assert(other.Blocked==9 && other.LastBlocked==stamp+2,"restore loop stats");
        Assert(other.Direct == 160 && other.Proxied == 65,"resume today");
        meter.Record(date.AddDays(1),false,121,43);
        Assert(meter.Blocked==0 && meter.LastBlocked==0,"reset loop stats");
        meter.RecordLoops(date.AddDays(1),false,5,stamp);
        meter.RecordLoops(date.AddDays(1),true,2,stamp+2);
        meter.RecordLoops(date.AddDays(1),false,6,stamp+5); // Last poll missed an event before midnight.
        Assert(meter.Blocked==0 && meter.LastBlocked==0,"no stale events at midnight");
        meter.ResetGateway();
        meter.RecordLoops(date.AddDays(1),true,2,tomorrow);
        Assert(meter.Blocked==2 && meter.LastBlocked==tomorrow,"new worker with same count");
        Assert(meter.Direct == 1 && meter.Proxied == 3,"midnight delta");
        Assert(new RouteMeter(dir,date.AddDays(1)).Direct == 0,"ignore yesterday");
    }
    finally { Directory.Delete(dir,true); }
    return Task.CompletedTask;
});

// 1. SemVer parsing & comparison (including hyphenated pre-release and 4-part versions)
await RunTest("rc7_official_driver_consent_hash_signature_install", DriverCases.Run);
await RunTest("rc7_driver_official_download_allowlist_and_limits", DriverCases.Download);
await RunTest("rc7_hotspot_preferences_without_session", () =>
{
    var json = """{"dark_mode":true,"hotspot_aggregate":false,"hotspot_proxy":true,"hotspot_strict_udp":true,"hotspot_global":true,"hotspot_node":"模拟节点","hotspot_enabled":true}""";
    var parsed = JsonSerializer.Deserialize<GuiSettings>(json)!;
    using var copy = JsonDocument.Parse(JsonSerializer.Serialize(GuiSettingsService.Normalize(parsed)));
    var settings = copy.RootElement;
    Assert(settings.TryGetProperty("hotspot_proxy",out var proxy) && proxy.GetBoolean(), "keep hotspot proxy settings");
    Assert(!settings.GetProperty("hotspot_aggregate").GetBoolean() && settings.GetProperty("hotspot_global").GetBoolean() &&
           settings.GetProperty("hotspot_strict_udp").GetBoolean() && settings.GetProperty("hotspot_node").GetString()=="模拟节点",
           "preference roundtrip");
    Assert(!settings.TryGetProperty("hotspot_enabled",out _) && settings.GetProperty("dark_mode").GetBoolean(), "no automatic takeover");
    using var defaults = JsonDocument.Parse(JsonSerializer.Serialize(GuiSettingsService.Normalize(new())));
    Assert(defaults.RootElement.GetProperty("hotspot_aggregate").GetBoolean() &&
          !defaults.RootElement.GetProperty("hotspot_proxy").GetBoolean(), "defaults");
    return Task.CompletedTask;
});

await RunTest("semver_compare", () =>
{
    Assert(UpdateService.IsNewerVersion("3.1.0-rc7","3.1.0-rc6"), "upgrade rc6 to rc7");
    Assert(!UpdateService.IsNewerVersion("3.1.0-rc6","3.1.0-rc7"), "no downgrade to rc6");
    Assert(UpdateService.IsNewerVersion("3.1.0","3.1.0-rc7"), "release supersedes rc7");
    Assert(UpdateService.IsNewerVersion("3.1.0-rc8","3.1.0-rc7"), "upgrade rc7 to rc8");
    Assert(!UpdateService.IsNewerVersion("3.1.0-rc7","3.1.0-rc8"), "no downgrade to rc7");
    Assert(UpdateService.IsNewerVersion("3.1.0","3.1.0-rc8"), "release supersedes rc8");
    Assert(UpdateService.IsNewerVersion("3.1.0-rc9","3.1.0-rc8"), "upgrade rc8 to rc9");
    Assert(!UpdateService.IsNewerVersion("3.1.0-rc8","3.1.0-rc9"), "no downgrade to rc8");
    Assert(UpdateService.IsNewerVersion("3.1.0","3.1.0-rc9"), "release supersedes rc9");
    Assert(UpdateService.IsNewerVersion("3.1.0-rc6","3.1.0-rc5"), "upgrade rc5 to rc6");
    Assert(!UpdateService.IsNewerVersion("3.1.0-rc5","3.1.0-rc6"), "no downgrade to rc5");
    Assert(UpdateService.IsNewerVersion("3.1.0","3.1.0-rc6"), "release supersedes rc6");
    Assert(UpdateService.IsNewerVersion("3.1.0-rc5","3.1.0-rc4"), "upgrade rc4 to rc5");
    Assert(!UpdateService.IsNewerVersion("3.1.0-rc4","3.1.0-rc5"), "no downgrade to rc4");
    Assert(UpdateService.IsNewerVersion("3.1.0","3.1.0-rc5"), "release supersedes rc5");
    Assert(UpdateService.IsNewerVersion("3.1.0-rc4","3.1.0-rc3"), "upgrade rc3 to rc4");
    Assert(UpdateService.IsNewerVersion("3.1.0-rc3","3.1.0-rc2"), "upgrade rc2 to rc3");
    Assert(UpdateService.IsNewerVersion("3.1.0-rc2","3.1.0-rc1"), "upgrade rc1 to rc2");
    Assert(UpdateService.CompareSemVer("2.2.0", "2.1.0") > 0, "2.2.0 > 2.1.0");
    Assert(UpdateService.CompareSemVer("v2.2.0", "2.2.0") == 0, "v prefix ignored");
    Assert(UpdateService.CompareSemVer("2.2.0+abc123", "2.2.0") == 0, "build metadata ignored");
    Assert(UpdateService.CompareSemVer("2.2.0-beta.1", "2.2.0") < 0, "prerelease < release");
    Assert(UpdateService.CompareSemVer("2.2.0-beta.2", "2.2.0-beta.10") < 0, "numeric prerelease");
    Assert(UpdateService.CompareSemVer("2.2.0-1", "2.2.0--1") < 0, "numeric 1 < non-numeric -1 per SemVer 2.0.0");
    Assert(UpdateService.CompareSemVer("2.2.0--1", "2.2.0-alpha") < 0, "lexical '-' < 'a'");
    Assert(UpdateService.CompareSemVer("2.2.0.1", "2.2.0") > 0, "4th version segment preserved (2.2.0.1 > 2.2.0)");
    Assert(UpdateService.CompareSemVer("2.2.0.0", "2.2.0") == 0, "2.2.0.0 == 2.2.0");
    Assert(UpdateService.CompareSemVer("2.10.0", "2.2.9") > 0, "minor numeric");
    Assert(UpdateService.CompareSemVer("3.0.0", "2.99.99") > 0, "major numeric");
    Assert(UpdateService.IsNewerVersion("2.2.1", "2.2.0"), "2.2.1 newer than 2.2.0");
    Assert(!UpdateService.IsNewerVersion("2.2.0", "2.2.0"), "equal not newer");
    Assert(!UpdateService.IsNewerVersion("2.1.9", "2.2.0"), "older not newer");
    Assert(!SemVer.TryParse("", out _), "empty invalid");
    Assert(!SemVer.TryParse("abc", out _), "non-numeric invalid");
    Assert(!SemVer.TryParse("2.-1.0", out _), "negative invalid");
    Assert(!SemVer.TryParse("2.2.0-", out _), "empty prerelease invalid");
    return Task.CompletedTask;
});

// 2. SHA-256 validation & verification (uppercase/lowercase normalization)
await RunTest("sha256_verify", () =>
{
    var dir = MakeTempDir();
    try
    {
        var file = Path.Combine(dir, "sample.bin");
        File.WriteAllText(file, "hello ESNetauth_Pro v2.2.0");
        var actual = UpdateService.ComputeFileSha256(file);
        Assert(actual.Length == 64, "64 hex chars");
        Assert(actual == actual.ToLowerInvariant(), "lowercase output");
        Assert(UpdateService.VerifyFileSha256(file, actual.ToUpperInvariant(), out var got), "uppercase accepted");
        Assert(got == actual, "actual matches");
        Assert(!UpdateService.VerifyFileSha256(file, new string('0', 64), out _), "mismatch detected");
        Assert(!UpdateService.IsValidSha256Hex("1234"), "short hex rejected");
        Assert(!UpdateService.IsValidSha256Hex(new string('g', 64)), "non-hex rejected");
    }
    finally { Directory.Delete(dir, true); }
    return Task.CompletedTask;
});

// 3. Manifest parsing, HTTPS enforcement, downgrade blocking, and UNC rejection
await RunTest("manifest_parse_and_security", () =>
{
    var validSha = new string('A', 64);
    var json = JsonSerializer.Serialize(new
    {
        version = "2.3.0",
        url = "ESNetauth_Pro-v2.3.0-win-x64.zip",
        sha256 = validSha,
        notes = "bugfix & speed",
        date = "2026-12-26"
    });

    // Remote HTTPS relative
    var m1 = UpdateService.ParseManifest(json, "https://example.com/releases/update.json");
    Assert(m1.Version == "2.3.0", "version parsed");
    Assert(m1.IsRemotePackage, "remote flag");
    Assert(m1.ResolvedPackageSource == "https://example.com/releases/ESNetauth_Pro-v2.3.0-win-x64.zip", "remote relative resolved");
    Assert(m1.Sha256 == new string('a', 64), "sha256 lowercased");

    // Loopback HTTP allowed for local test
    var mLoop = UpdateService.ParseManifest(json, "http://127.0.0.1:8080/update.json");
    Assert(mLoop.ResolvedPackageSource == "http://127.0.0.1:8080/ESNetauth_Pro-v2.3.0-win-x64.zip", "loopback http allowed");
    var mLocalhost = UpdateService.ParseManifest(json, "http://localhost:8080/update.json");
    Assert(mLocalhost.IsRemotePackage, "localhost http allowed");
    var mIpv6Loop = UpdateService.ParseManifest(json, "http://[::1]:8080/update.json");
    Assert(mIpv6Loop.IsRemotePackage, "::1 http allowed");

    // Non-loopback HTTP MUST be rejected
    AssertThrows<FormatException>(
        () => UpdateService.ParseManifest(json, "http://example.com/releases/update.json"),
        "reject non-loopback http manifest");

    // HTTPS manifest pointing to HTTP package MUST be rejected (even for loopback!)
    var downgradeJson = JsonSerializer.Serialize(new
    {
        version = "2.3.0",
        url = "http://example.com/pkg.zip",
        sha256 = validSha
    });
    AssertThrows<FormatException>(
        () => UpdateService.ParseManifest(downgradeJson, "https://example.com/update.json"),
        "reject https->http remote manifest url");

    var downgradeLoopJson = JsonSerializer.Serialize(new
    {
        version = "2.3.0",
        url = "http://127.0.0.1:8080/pkg.zip",
        sha256 = validSha
    });
    AssertThrows<FormatException>(
        () => UpdateService.ParseManifest(downgradeLoopJson, "https://example.com/update.json"),
        "reject https->http even to loopback");

    // Local relative
    var m2 = UpdateService.ParseManifest(json, @"D:\tmp\pkg\update.json");
    Assert(!m2.IsRemotePackage, "local flag");
    Assert(m2.ResolvedPackageSource.Equals(@"D:\tmp\pkg\ESNetauth_Pro-v2.3.0-win-x64.zip", StringComparison.OrdinalIgnoreCase), "local relative resolved");

    // Local manifest pointing to remote non-loopback HTTP rejected
    AssertThrows<FormatException>(
        () => UpdateService.ParseManifest(downgradeJson, @"D:\tmp\pkg\update.json"),
        "reject local manifest with non-loopback http url");

    // Local manifest rejecting UNC paths (\\host\share, //host/share, file://host/share)
    foreach (var uncUrl in new[] { @"\\evil\share\pkg.zip", "//evil/share/pkg.zip", "file://evil/share/pkg.zip" })
    {
        var uncJson = JsonSerializer.Serialize(new { version = "2.3.0", url = uncUrl, sha256 = validSha });
        AssertThrows<FormatException>(
            () => UpdateService.ParseManifest(uncJson, @"D:\tmp\pkg\update.json"),
            $"reject UNC url: {uncUrl}");
    }
    AssertThrows<FormatException>(
        () => UpdateService.ParseManifest(json, @"\\evil\share\update.json"),
        "reject UNC manifestSource");

    // Remote manifest attempting file:// URL must be rejected
    var badSchemeJson = JsonSerializer.Serialize(new
    {
        version = "2.3.0",
        url = "file:///C:/Windows/win.ini",
        sha256 = validSha
    });
    AssertThrows<FormatException>(() => UpdateService.ParseManifest(badSchemeJson, "https://example.com/update.json"), "block file:// in remote manifest");

    // Invalid sha256 rejected
    var badShaJson = JsonSerializer.Serialize(new { version = "2.3.0", url = "a.zip", sha256 = "short" });
    AssertThrows<FormatException>(() => UpdateService.ParseManifest(badShaJson, "https://example.com/update.json"), "reject invalid sha256");

    return Task.CompletedTask;
});

// 4. Whitelist & user data protection invariants
await RunTest("whitelist_and_user_data_guard", () =>
{
    foreach (var f in UpdateService.ReplaceableFileWhitelist)
    {
        Assert(UpdateService.IsWhitelistedProgramFile(f), $"whitelisted: {f}");
        Assert(!UpdateService.IsProtectedUserDataFile(f), $"whitelist never overlaps user data: {f}");
    }

    string[] userFiles =
    [
        "config.json", "proxy.json", "gui-settings.json", "wifi.json",
        "sessions.json", "session.json", "session.json.na-owner",
        "rules.txt", "bypass_processes.txt",
        "proxy-runtime.yaml", "proxy-sub.yaml", "netauth.log", "error.log"
    ];
    foreach (var uf in userFiles)
    {
        Assert(!UpdateService.IsWhitelistedProgramFile(uf), $"not whitelisted: {uf}");
        Assert(UpdateService.IsProtectedUserDataFile(uf), $"protected user data: {uf}");
    }
    return Task.CompletedTask;
});

// 5. Zip Slip, ADS, drive letter, Zip Bomb, entry limit, and required files validation
await RunTest("zip_security_and_limits", () =>
{
    var dir = MakeTempDir();
    try
    {
        var evilZip = Path.Combine(dir, "evil.zip");
        CreateZip(evilZip, new Dictionary<string, string>
        {
            ["../escape.txt"] = "pwned",
            ["ESNetauth_Pro.exe"] = "exe",
            ["ESNetauthProHost.dll"] = "dll"
        });
        AssertThrows<InvalidDataException>(
            () => UpdateService.ExtractZipSafely(evilZip, Path.Combine(dir, "stage1")),
            "reject ../ traversal");

        // ADS / colon path
        var adsZip = Path.Combine(dir, "ads.zip");
        CreateZip(adsZip, new Dictionary<string, string>
        {
            ["ESNetauth_Pro.exe:hidden"] = "ads",
            ["ESNetauth_Pro.exe"] = "exe",
            ["ESNetauthProHost.dll"] = "dll"
        });
        AssertThrows<InvalidDataException>(
            () => UpdateService.ExtractZipSafely(adsZip, Path.Combine(dir, "stage_ads")),
            "reject ADS colon path");

        // Drive-letter path
        var driveZip = Path.Combine(dir, "drive.zip");
        CreateZip(driveZip, new Dictionary<string, string>
        {
            ["C:/Windows/evil.dll"] = "drive",
            ["ESNetauth_Pro.exe"] = "exe",
            ["ESNetauthProHost.dll"] = "dll"
        });
        AssertThrows<InvalidDataException>(
            () => UpdateService.ExtractZipSafely(driveZip, Path.Combine(dir, "stage_drive")),
            "reject drive-letter path");

        // Zip bomb / max uncompressed bytes limit
        var bombZip = Path.Combine(dir, "bomb.zip");
        CreateZip(bombZip, new Dictionary<string, string>
        {
            ["ESNetauth_Pro.exe"] = new string('A', 4096),
            ["ESNetauthProHost.dll"] = new string('B', 4096)
        });
        AssertThrows<InvalidDataException>(
            () => UpdateService.ExtractZipSafely(bombZip, Path.Combine(dir, "stage_bomb"), maxUncompressedBytes: 2048),
            "reject zip exceeding uncompressed size cap");

        // Entry count limit
        AssertThrows<InvalidDataException>(
            () => UpdateService.ExtractZipSafely(bombZip, Path.Combine(dir, "stage_entries"), maxEntries: 1),
            "reject zip exceeding entry count cap");

        var missingDllZip = Path.Combine(dir, "missing.zip");
        CreateZip(missingDllZip, new Dictionary<string, string>
        {
            ["ESNetauth_Pro.exe"] = "exe"
        });
        AssertThrows<InvalidDataException>(
            () => UpdateService.ExtractZipSafely(missingDllZip, Path.Combine(dir, "stage2")),
            "reject zip missing ESNetauthProHost.dll");

        // Nested single top-level directory zip should work cleanly
        var nestedZip = Path.Combine(dir, "nested.zip");
        CreateZip(nestedZip, new Dictionary<string, string>
        {
            ["ESNetauth_Pro-v2.3.0/ESNetauth_Pro.exe"] = "new-exe",
            ["ESNetauth_Pro-v2.3.0/ESNetauthProHost.dll"] = "new-dll"
        });
        var payloadRoot = UpdateService.ExtractZipSafely(nestedZip, Path.Combine(dir, "stage3"));
        Assert(File.ReadAllText(Path.Combine(payloadRoot, "ESNetauth_Pro.exe")) == "new-exe", "nested zip payload resolved");
    }
    finally { Directory.Delete(dir, true); }
    return Task.CompletedTask;
});

// 6. End-to-end local update apply: workDir is hidden inside destDir (NOT %TEMP%), whitelist only, preserves user data
await RunTest("apply_whitelist_and_secure_workdir", async () =>
{
    var dir = MakeTempDir();
    try
    {
        var destDir = Path.Combine(dir, "app");
        var pkgDir = Path.Combine(dir, "pkg");
        Directory.CreateDirectory(destDir);
        Directory.CreateDirectory(pkgDir);

        // Existing install (program files + user data)
        File.WriteAllText(Path.Combine(destDir, "ESNetauth_Pro.exe"), "old-exe");
        File.WriteAllText(Path.Combine(destDir, "ESNetauthProHost.dll"), "old-dll");
        File.WriteAllText(Path.Combine(destDir, "rules.default.txt"), "old-default-rules");
        File.WriteAllText(Path.Combine(destDir, "config.json"), "{\"user\":\"keep\"}");
        File.WriteAllText(Path.Combine(destDir, "proxy.json"), "{\"sub\":\"keep\"}");
        File.WriteAllText(Path.Combine(destDir, "gui-settings.json"), "{\"update_url\":\"keep\"}");
        File.WriteAllText(Path.Combine(destDir, "wifi.json"), "{\"wifi\":\"keep\"}");
        File.WriteAllText(Path.Combine(destDir, "sessions.json"), "{\"main\":\"keep\"}");
        File.WriteAllText(Path.Combine(destDir, "rules.txt"), "CUSTOM_USER_RULE");
        File.WriteAllText(Path.Combine(destDir, "bypass_processes.txt"), "custom.exe");
        File.WriteAllText(Path.Combine(destDir, "proxy-runtime.yaml"), "port: 7899");
        File.WriteAllText(Path.Combine(destDir, "netauth.log"), "keep log");

        var zipPath = Path.Combine(pkgDir, "ESNetauth_Pro-v2.3.0-win-x64.zip");
        CreateZip(zipPath, new Dictionary<string, string>
        {
            ["ESNetauth_Pro.exe"] = "new-exe-2.3.0",
            ["ESNetauthProHost.dll"] = "new-dll-2.3.0",
            ["mihomo.dll"] = "new-mihomo",
            ["rules.default.txt"] = "new-default-rules",
            ["bypass_processes.default.txt"] = "new-default-bypass",
            ["使用说明.txt"] = "new-readme",
            ["SHA256SUMS.txt"] = "new-sums",
            ["LICENSE"] = "license",
            ["THIRD-PARTY-NOTICES.txt"] = "notices",
            // Must be ignored by updater even if present in zip:
            ["ndisrd.sys"] = "external driver",
            ["ndisapi.dll"] = "external library",
            ["rules.txt"] = "OVERWRITTEN_BAD",
            ["bypass_processes.txt"] = "OVERWRITTEN_BAD",
            ["config.json"] = "OVERWRITTEN_BAD"
        });

        var sha = UpdateService.ComputeFileSha256(zipPath);
        var manifestPath = Path.Combine(pkgDir, "update.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            version = "2.3.0",
            url = "ESNetauth_Pro-v2.3.0-win-x64.zip",
            sha256 = sha,
            notes = "test release",
            date = "2026-12-26"
        }));

        var check = await UpdateService.CheckForUpdateAsync(manifestPath, currentVersionOverride: "2.2.0");
        Assert(check.UpdateAvailable, "2.3.0 > 2.2.0");

        var applyResult = await UpdateService.DownloadVerifyAndApplyAsync(check.Manifest, destDir);
        try
        {
            // Verify work dir is inside destDir (NOT directly in %TEMP%), hidden, and uses .esn-update- prefix
            var fullDest = Path.GetFullPath(destDir);
            var fullWork = Path.GetFullPath(applyResult.TempWorkDir);
            Assert(fullWork.StartsWith(fullDest + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                $"workDir must live inside destDir: {fullWork} vs {fullDest}");
            Assert(Path.GetFileName(fullWork).StartsWith(UpdateService.UpdateWorkDirPrefix, StringComparison.Ordinal),
                "workDir uses .esn-update- prefix");
            if (OperatingSystem.IsWindows())
            {
                var attrs = File.GetAttributes(fullWork);
                Assert((attrs & FileAttributes.Hidden) != 0, "workDir is hidden");
            }

            Assert(File.ReadAllText(Path.Combine(destDir, "ESNetauth_Pro.exe")) == "new-exe-2.3.0", "exe replaced");
            Assert(File.ReadAllText(Path.Combine(destDir, "ESNetauthProHost.dll")) == "new-dll-2.3.0", "dll replaced");
            Assert(File.ReadAllText(Path.Combine(destDir, "mihomo.dll")) == "new-mihomo", "new whitelisted file copied");
            Assert(!File.Exists(Path.Combine(destDir, "ndisrd.sys")) && !File.Exists(Path.Combine(destDir, "ndisapi.dll")),
                "updating the desktop app must not deploy an external packet driver or library");
            Assert(File.ReadAllText(Path.Combine(destDir, "rules.default.txt")) == "new-default-rules", "rules.default replaced");
            Assert(File.ReadAllText(Path.Combine(destDir, "使用说明.txt")) == "new-readme", "readme replaced");

            Assert(File.ReadAllText(Path.Combine(destDir, "LICENSE")) == "license", "license installed");
            Assert(File.ReadAllText(Path.Combine(destDir, "THIRD-PARTY-NOTICES.txt")) == "notices", "notices installed");

            // User data untouched
            Assert(File.ReadAllText(Path.Combine(destDir, "config.json")) == "{\"user\":\"keep\"}", "config.json preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "proxy.json")) == "{\"sub\":\"keep\"}", "proxy.json preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "gui-settings.json")) == "{\"update_url\":\"keep\"}", "gui-settings.json preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "wifi.json")) == "{\"wifi\":\"keep\"}", "wifi.json preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "sessions.json")) == "{\"main\":\"keep\"}", "sessions.json preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "rules.txt")) == "CUSTOM_USER_RULE", "rules.txt preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "bypass_processes.txt")) == "custom.exe", "bypass_processes.txt preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "proxy-runtime.yaml")) == "port: 7899", "proxy yaml preserved");
            Assert(File.ReadAllText(Path.Combine(destDir, "netauth.log")) == "keep log", "log preserved");

            // Unique backup names with .old-upd-<ticks>
            Assert(applyResult.BackupPaths.Count == 3, "3 existing whitelisted files backed up");
            foreach (var bp in applyResult.BackupPaths)
            {
                Assert(bp.Contains(".old-upd-"), $"backup uses unique marker: {bp}");
                Assert(File.Exists(bp), $"backup exists: {bp}");
            }

            Assert(File.Exists(applyResult.RestartScriptPath), "restart helper written");
            Assert(File.Exists(applyResult.RestartParamsPath), "restart params json written");
            Assert(!Directory.Exists(Path.Combine(applyResult.TempWorkDir, "staging")), "staging dir cleaned up immediately after apply");

            // Startup cleanup cannot assume a previous upgrade succeeded.
            var unrelated = Directory.CreateDirectory(Path.Combine(destDir, ".esn-update-user"));
            UpdateService.CleanupStaleWorkDirectories(destDir, staleWorkDirMinAge: TimeSpan.Zero);
            foreach (var bp in applyResult.BackupPaths)
                Assert(File.Exists(bp), $"unconfirmed backup retained: {bp}");
            Assert(Directory.Exists(unrelated.FullName), "unrelated directory preserved");
            Assert(!Directory.Exists(applyResult.TempWorkDir), "stale workDir cleaned up");
        }
        finally
        {
            UpdateService.CleanupWorkDirectory(applyResult.TempWorkDir);
        }
    }
    finally { Directory.Delete(dir, true); }
});

// 7. Pre-apply SHA-256 mismatch leaves destDir completely untouched and cleans workDir
await RunTest("pre_apply_sha_mismatch_no_changes", async () =>
{
    var dir = MakeTempDir();
    try
    {
        var destDir = Path.Combine(dir, "app");
        var pkgDir = Path.Combine(dir, "pkg");
        Directory.CreateDirectory(destDir);
        Directory.CreateDirectory(pkgDir);

        File.WriteAllText(Path.Combine(destDir, "ESNetauth_Pro.exe"), "orig-exe");
        File.WriteAllText(Path.Combine(destDir, "ESNetauthProHost.dll"), "orig-dll");

        var zipPath = Path.Combine(pkgDir, "bad.zip");
        CreateZip(zipPath, new Dictionary<string, string>
        {
            ["ESNetauth_Pro.exe"] = "tampered-exe",
            ["ESNetauthProHost.dll"] = "tampered-dll"
        });

        var manifest = UpdateService.ParseManifest(JsonSerializer.Serialize(new
        {
            version = "2.3.0",
            url = "bad.zip",
            sha256 = new string('f', 64)
        }), Path.Combine(pkgDir, "update.json"));

        await AssertThrowsAsync<InvalidDataException>(
            () => UpdateService.DownloadVerifyAndApplyAsync(manifest, destDir),
            "sha mismatch must throw");

        Assert(File.ReadAllText(Path.Combine(destDir, "ESNetauth_Pro.exe")) == "orig-exe", "exe untouched");
        Assert(File.ReadAllText(Path.Combine(destDir, "ESNetauthProHost.dll")) == "orig-dll", "dll untouched");
        Assert(Directory.GetFiles(destDir, "*.old-upd-*").Length == 0, "no backup files created");
        Assert(Directory.GetDirectories(destDir, $"{UpdateService.UpdateWorkDirPrefix}*").Length == 0, "workDir cleaned up on failure");
    }
    finally { Directory.Delete(dir, true); }
});

// 8. Mid-apply copy failure rolls back completely to original files
await RunTest("mid_apply_failure_rollback", () =>
{
    var dir = MakeTempDir();
    try
    {
        var staging = Path.Combine(dir, "staging");
        var dest = Path.Combine(dir, "dest");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(dest);

        File.WriteAllText(Path.Combine(dest, "ESNetauth_Pro.exe"), "v2.2.0-exe");
        File.WriteAllText(Path.Combine(dest, "ESNetauthProHost.dll"), "v2.2.0-dll");
        File.WriteAllText(Path.Combine(dest, "mihomo.dll"), "v2.2.0-mihomo");

        File.WriteAllText(Path.Combine(staging, "ESNetauth_Pro.exe"), "v2.3.0-exe");
        File.WriteAllText(Path.Combine(staging, "ESNetauthProHost.dll"), "v2.3.0-dll");
        File.WriteAllText(Path.Combine(staging, "mihomo.dll"), "v2.3.0-mihomo");
        File.WriteAllText(Path.Combine(staging, "geoip.metadb"), "v2.3.0-geoip");

        var copyCount = 0;
        AssertThrows<IOException>(() =>
        {
            UpdateService.ApplyStagedUpdate(staging, dest, copyFileOverride: (src, dst) =>
            {
                copyCount++;
                if (copyCount == 3)
                {
                    File.WriteAllText(dst, "PARTIAL_CORRUPT");
                    throw new IOException("simulated disk full");
                }
                File.Copy(src, dst, overwrite: false);
            });
        }, "mid-apply failure throws IOException");

        Assert(File.ReadAllText(Path.Combine(dest, "ESNetauth_Pro.exe")) == "v2.2.0-exe", "exe rolled back");
        Assert(File.ReadAllText(Path.Combine(dest, "ESNetauthProHost.dll")) == "v2.2.0-dll", "dll rolled back");
        Assert(File.ReadAllText(Path.Combine(dest, "mihomo.dll")) == "v2.2.0-mihomo", "mihomo rolled back");
        Assert(!File.Exists(Path.Combine(dest, "geoip.metadb")), "new file not left behind");
        Assert(Directory.GetFiles(dest, "*.old-upd-*").Length == 0, "no leftover backup files after rollback");
    }
    finally { Directory.Delete(dir, true); }
    return Task.CompletedTask;
});

// 9. Loopback HTTP check + safe redirect + download + apply + progress stage assertions
await RunTest("http_loopback_check_redirect_and_apply", async () =>
{
    var dir = MakeTempDir();
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;

    try
    {
        var destDir = Path.Combine(dir, "app");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "ESNetauth_Pro.exe"), "old-exe");
        File.WriteAllText(Path.Combine(destDir, "ESNetauthProHost.dll"), "old-dll");

        var zipPath = Path.Combine(dir, "pkg.zip");
        CreateZip(zipPath, new Dictionary<string, string>
        {
            ["ESNetauth_Pro.exe"] = "http-new-exe",
            ["ESNetauthProHost.dll"] = "http-new-dll"
        });
        var zipBytes = File.ReadAllBytes(zipPath);
        var sha = UpdateService.ComputeFileSha256(zipPath);
        var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            version = "2.4.0",
            url = "/dl/ESNetauth_Pro-v2.4.0-win-x64.zip",
            sha256 = sha,
            notes = "http test",
            date = "2026-12-26"
        }));

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            for (var req = 0; req < 3; req++)
            {
                using var client = await listener.AcceptTcpClientAsync(serverCts.Token);
                using var stream = client.GetStream();
                var buf = new byte[4096];
                var n = await stream.ReadAsync(buf, serverCts.Token);
                var reqText = Encoding.ASCII.GetString(buf, 0, n);

                if (reqText.StartsWith("GET /update.json "))
                {
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {manifestBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, serverCts.Token);
                    await stream.WriteAsync(manifestBytes, serverCts.Token);
                }
                else if (reqText.StartsWith("GET /dl/"))
                {
                    // Same-scheme loopback 302 redirect -> allowed
                    var header = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 302 Found\r\nLocation: /final.zip\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, serverCts.Token);
                }
                else
                {
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {zipBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, serverCts.Token);
                    await stream.WriteAsync(zipBytes, serverCts.Token);
                }
                await stream.FlushAsync(serverCts.Token);
            }
        });

        using var http = UpdateService.CreateHttpClient();
        var check = await UpdateService.CheckForUpdateAsync($"http://127.0.0.1:{port}/update.json", http, "2.2.0");
        Assert(check.UpdateAvailable && check.Manifest.Version == "2.4.0", "HTTP check detected 2.4.0");

        var stages = new ConcurrentBag<string>();
        var progress = new SyncProgress<UpdateProgress>(p => stages.Add(p.Stage));
        var res = await UpdateService.DownloadVerifyAndApplyAsync(check.Manifest, destDir, progress, http);
        try
        {
            await serverTask;
            Assert(File.ReadAllText(Path.Combine(destDir, "ESNetauth_Pro.exe")) == "http-new-exe", "HTTP exe applied");
            Assert(File.ReadAllText(Path.Combine(destDir, "ESNetauthProHost.dll")) == "http-new-dll", "HTTP dll applied");
            Assert(stages.Contains("downloading"), "downloading stage reported");
            Assert(stages.Contains("verifying"), "verifying stage reported");
            Assert(stages.Contains("extracting"), "extracting stage reported");
            Assert(stages.Contains("applying"), "applying stage reported");
            Assert(stages.Contains("restarting"), "restarting stage reported");
        }
        finally
        {
            UpdateService.CleanupWorkDirectory(res.TempWorkDir);
        }
    }
    finally
    {
        listener.Stop();
        Directory.Delete(dir, true);
    }
});

// 10. Redirect security: block HTTPS->HTTP downgrade (via stub handler), block non-loopback HTTP redirect, block >5 redirects
await RunTest("redirect_security_and_limits", async () =>
{
    // A. HTTPS -> HTTP redirect downgrade must be blocked
    using (var client = new HttpClient(new StubRedirectHandler(req =>
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Found);
        resp.Headers.Location = new Uri("http://example.com/downgraded.json");
        return resp;
    })))
    {
        await AssertThrowsAsync<InvalidOperationException>(
            () => UpdateService.CheckForUpdateAsync("https://example.com/update.json", client, "2.2.0"),
            "block https->http redirect downgrade");
    }

    // B. Loopback HTTP -> non-loopback HTTP redirect must be blocked
    using (var client = new HttpClient(new StubRedirectHandler(req =>
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Found);
        resp.Headers.Location = new Uri("http://evil.example.com/update.json");
        return resp;
    })))
    {
        await AssertThrowsAsync<InvalidOperationException>(
            () => UpdateService.CheckForUpdateAsync("http://127.0.0.1:12345/update.json", client, "2.2.0"),
            "block loopback http->external http redirect");
    }

    // C. Redirect loop (>5 hops) must be blocked
    var hopCount = 0;
    using (var client = new HttpClient(new StubRedirectHandler(req =>
    {
        hopCount++;
        var resp = new HttpResponseMessage(HttpStatusCode.Found);
        resp.Headers.Location = new Uri($"https://example.com/hop{hopCount}.json");
        return resp;
    })))
    {
        await AssertThrowsAsync<InvalidOperationException>(
            () => UpdateService.CheckForUpdateAsync("https://example.com/update.json", client, "2.2.0"),
            "block >5 redirects");
        Assert(hopCount == UpdateService.MaxRedirects + 1, $"stopped after {UpdateService.MaxRedirects} redirects (got {hopCount})");
    }
});

await RunTest("github_release_manifest_after_asset_redirects", async () =>
{
    const string download = "https://github.com/yk23311/ESNetauth_Pro/releases/download/v3.0.2/";
    var steps = new[] { GuiSettings.DefaultUpdateUrl, download + "update.json", "https://release-assets.githubusercontent.com/example/manifest?test=1" };
    var index = 0;
    using var client = new HttpClient(new StubRedirectHandler(request =>
    {
        Assert(request.RequestUri!.AbsoluteUri == steps[index++], "unexpected GitHub release redirect");
        if (index < steps.Length)
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri(steps[index]);
            return redirect;
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                version = "3.0.2", url = download + "ESNetauth_Pro-v3.0.2-win-x64.zip", sha256 = new string('a', 64)
            }))
        };
    }));
    var result = await UpdateService.CheckForUpdateAsync(GuiSettings.DefaultUpdateUrl, client, "3.0.1");
    Assert(index == 3 && result.UpdateAvailable && result.Manifest.IsRemotePackage, "release available");
    Assert(result.Manifest.ResolvedPackageSource == download + "ESNetauth_Pro-v3.0.2-win-x64.zip",
        "absolute ZIP address must survive the final CDN redirect");
});

await RunTest("separate_release_channels_and_prerelease_order", async () =>
{
    var old = JsonSerializer.Deserialize<GuiSettings>("""{"update_url":"https://legacy.example/update.json"}""")!;
    Assert(old.UpdateChannel=="stable" && old.UpdateUrl=="https://legacy.example/update.json", "migrate existing source");
    Assert(old.BetaUpdateUrl=="https://raw.githubusercontent.com/yk23311/ESNetauth_Pro/beta/updates/beta.json", "independent test default");
    old.BetaUpdateUrl=" https://beta.example/channel.json ";
    old.UpdateChannel="beta";
    var copy=JsonSerializer.Deserialize<GuiSettings>(JsonSerializer.Serialize(GuiSettingsService.Normalize(old)))!;
    Assert(copy.UpdateChannel=="beta" && copy.UpdateUrl==old.UpdateUrl && copy.BetaUpdateUrl=="https://beta.example/channel.json","save both channels");
    copy.BetaUpdateUrl="  ";
    Assert(copy.BetaUpdateUrl==GuiSettings.DefaultBetaUpdateUrl && copy.UpdateUrl==old.UpdateUrl,"reset beta only");
    var bad=JsonSerializer.Deserialize<GuiSettings>("""{"update_channel":"unknown","update_url":null,"beta_update_url":null}""")!;
    Assert(bad.UpdateChannel=="stable" && bad.UpdateUrl==GuiSettings.DefaultUpdateUrl &&
        bad.BetaUpdateUrl==GuiSettings.DefaultBetaUpdateUrl, "safe fallback");

    var seen=new List<string>();
    var beta="3.1.0-rc1";
    var stable="3.1.0";
    bool missing=false;
    using var client=new HttpClient(new StubRedirectHandler(req=>
    {
        string url=req.RequestUri!.AbsoluteUri;
        seen.Add(url);
        if(missing) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var version=url==GuiSettings.DefaultBetaUpdateUrl ? beta : stable;
        return new HttpResponseMessage(HttpStatusCode.OK){RequestMessage=req, Content=new StringContent(JsonSerializer.Serialize(new {
            version, url=$"https://github.com/yk23311/ESNetauth_Pro/releases/download/v{version}/ESNetauth_Pro-v{version}-win-x64.zip",
            sha256=new string('a',64)
        }))};
    }));
    Task<UpdateCheckResult> Check(string channel, string current) =>
        UpdateService.CheckForUpdateAsync(channel=="beta"?GuiSettings.DefaultBetaUpdateUrl:GuiSettings.DefaultUpdateUrl,
            client,current,updateChannel:channel);
    var rc=await Check("beta","3.0.2");
    Assert(rc.UpdateAvailable && rc.Manifest.Version=="3.1.0-rc1" &&
        rc.Manifest.ResolvedPackageSource.EndsWith("/v3.1.0-rc1/ESNetauth_Pro-v3.1.0-rc1-win-x64.zip"),"rc asset");
    Assert(!(await Check("beta","3.1.0")).UpdateAvailable,"no downgrade");
    Assert((await Check("stable","3.1.0-rc1")).UpdateAvailable,"same-version release supersedes rc");
    Assert(seen.SequenceEqual([GuiSettings.DefaultBetaUpdateUrl,GuiSettings.DefaultBetaUpdateUrl,GuiSettings.DefaultUpdateUrl]),"no cross-channel lookup");
    (stable,beta)=(beta,stable);
    await AssertThrowsAsync<InvalidDataException>(()=>Check("stable","3.0.2"),"stable rejects RC");
    await AssertThrowsAsync<InvalidDataException>(()=>Check("beta","3.0.2"),"beta rejects stable");
    missing=true;
    await AssertThrowsAsync<InvalidDataException>(()=>Check("beta","3.0.2"),"missing beta manifest");
    Assert(seen.Count==6 && seen.Last()==GuiSettings.DefaultBetaUpdateUrl,"no fallback request on 404");

    missing=false;
    beta="3.1.0-rc6";
    var rc6=await Check("beta","3.1.0-rc5");
    Assert(rc6.UpdateAvailable && rc6.Manifest.Version==beta && seen.Last()==GuiSettings.DefaultBetaUpdateUrl &&
        rc6.Manifest.ResolvedPackageSource.EndsWith("/v3.1.0-rc6/ESNetauth_Pro-v3.1.0-rc6-win-x64.zip"),
        "rc5 can fetch the rc6 package from beta");
    beta="3.1.0-rc7";
    var rc7=await Check("beta","3.1.0-rc6");
    Assert(rc7.UpdateAvailable && rc7.Manifest.Version==beta && seen.Last()==GuiSettings.DefaultBetaUpdateUrl &&
        rc7.Manifest.ResolvedPackageSource.EndsWith("/v3.1.0-rc7/ESNetauth_Pro-v3.1.0-rc7-win-x64.zip"),
        "rc6 can fetch the rc7 package from beta");
    beta="3.1.0-rc8";
    var rc8=await Check("beta","3.1.0-rc7");
    Assert(rc8.UpdateAvailable && rc8.Manifest.Version==beta && seen.Last()==GuiSettings.DefaultBetaUpdateUrl &&
        rc8.Manifest.ResolvedPackageSource.EndsWith("/v3.1.0-rc8/ESNetauth_Pro-v3.1.0-rc8-win-x64.zip"),
        "rc7 can fetch the rc8 package from beta");
    beta="3.1.0-rc9";
    var rc9=await Check("beta","3.1.0-rc8");
    Assert(rc9.UpdateAvailable && rc9.Manifest.Version==beta && seen.Last()==GuiSettings.DefaultBetaUpdateUrl &&
        rc9.Manifest.ResolvedPackageSource.EndsWith("/v3.1.0-rc9/ESNetauth_Pro-v3.1.0-rc9-win-x64.zip"),
        "rc8 can fetch the rc9 package from beta");
});

await RunTest("redirect_manifest_base_and_credentials", async () =>
{
    var calls = 0;
    using var client = new HttpClient(new StubRedirectHandler(request =>
    {
        calls++;
        if (request.RequestUri!.AbsolutePath == "/releases/latest.json")
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    version = "2.3.0", url = "package.zip", sha256 = new string('a', 64)
                }))
            };
        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri("https://updates.example.com/releases/latest.json");
        return redirect;
    }));
    var result = await UpdateService.CheckForUpdateAsync("https://example.com/check", client, "2.2.0");
    Assert(result.Manifest.ResolvedPackageSource == "https://updates.example.com/releases/package.zip",
        "relative package uses final manifest origin and directory");
    client.DefaultRequestHeaders.Add("X-ESNetauth-Token", "synthetic");
    await AssertThrowsAsync<InvalidOperationException>(
        () => UpdateService.CheckForUpdateAsync("https://example.com/check", client, "2.2.0"),
        "credential-bearing request must not be forwarded");
    Assert(calls == 3, "no redirect hop with credentials");
    AssertThrows<FormatException>(() => UpdateService.ValidateRemoteUrl(new Uri("https://user@example.com/")),
        "reject userinfo in update URLs");
});

// 11. Stream per-read timeout, manifest size cap, download size cap, and cancellation cleanup
await RunTest("stream_timeout_size_cap_and_cancel", async () =>
{
    var dir = MakeTempDir();
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;

    try
    {
        var destDir = Path.Combine(dir, "app");
        Directory.CreateDirectory(destDir);

        // A. Server sends headers with Content-Length: 10000, sends 10 bytes, then stalls -> per-read timeout fires quickly
        using var stallStop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stallServer = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(stallStop.Token);
                using var stream = client.GetStream();
                var buf = new byte[1024];
                _ = await stream.ReadAsync(buf, stallStop.Token);
                var header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: 10000\r\n\r\n0123456789");
                await stream.WriteAsync(header, stallStop.Token);
                await stream.FlushAsync(stallStop.Token);
                await Task.Delay(5000, stallStop.Token);
            }
            catch { /* expected disconnect/cancel */ }
        });

        var manifest = UpdateService.ParseManifest(JsonSerializer.Serialize(new
        {
            version = "2.5.0",
            url = $"http://127.0.0.1:{port}/stall.zip",
            sha256 = new string('a', 64)
        }), $"http://127.0.0.1:{port}/update.json");

        using var http = UpdateService.CreateHttpClient();
        await AssertThrowsAsync<TimeoutException>(
            () => UpdateService.PrepareUpdateAsync(
                manifest, destDir, httpClient: http,
                perReadTimeout: TimeSpan.FromMilliseconds(350),
                totalTimeout: TimeSpan.FromSeconds(3)),
            "stalled stream must trigger per-read TimeoutException");
        stallStop.Cancel();
        await stallServer;

        Assert(Directory.GetDirectories(destDir, $"{UpdateService.UpdateWorkDirPrefix}*").Length == 0,
            "workDir cleaned up after timeout");

        // B. Oversized manifest (>1MB) rejected locally
        var bigManifestPath = Path.Combine(dir, "big-update.json");
        File.WriteAllText(bigManifestPath, new string(' ', (int)UpdateService.MaxManifestBytes + 64));
        await AssertThrowsAsync<InvalidDataException>(
            () => UpdateService.CheckForUpdateAsync(bigManifestPath, currentVersionOverride: "2.2.0"),
            "reject >1MB manifest");

        // C. Download exceeding maxDownloadBytes rejected and workDir cleaned
        var oversizeServer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var buf = new byte[1024];
            _ = await stream.ReadAsync(buf);
            var body = new byte[4096];
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        });
        await AssertThrowsAsync<InvalidDataException>(
            () => UpdateService.PrepareUpdateAsync(manifest, destDir, httpClient: http, maxDownloadBytes: 1024),
            "reject download exceeding maxDownloadBytes");
        await oversizeServer;
        Assert(Directory.GetDirectories(destDir, $"{UpdateService.UpdateWorkDirPrefix}*").Length == 0,
            "workDir cleaned up after size cap failure");

        // D. User cancellation during stalled stream throws OperationCanceledException and cleans workDir
        using var cancelServerStop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancelServer = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(cancelServerStop.Token);
                using var stream = client.GetStream();
                var buf = new byte[1024];
                _ = await stream.ReadAsync(buf, cancelServerStop.Token);
                var header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: 10000\r\n\r\n0123456789");
                await stream.WriteAsync(header, cancelServerStop.Token);
                await stream.FlushAsync(cancelServerStop.Token);
                await Task.Delay(5000, cancelServerStop.Token);
            }
            catch { /* expected */ }
        });
        using var userCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await AssertThrowsAsync<OperationCanceledException>(
            () => UpdateService.PrepareUpdateAsync(
                manifest, destDir, httpClient: http, ct: userCts.Token,
                perReadTimeout: TimeSpan.FromSeconds(5),
                totalTimeout: TimeSpan.FromSeconds(10)),
            "user cancel throws OperationCanceledException");
        cancelServerStop.Cancel();
        await cancelServer;
        Assert(Directory.GetDirectories(destDir, $"{UpdateService.UpdateWorkDirPrefix}*").Length == 0,
            "workDir cleaned up after cancellation");
    }
    finally
    {
        listener.Stop();
        Directory.Delete(dir, true);
    }
});

// 12. Static restart helper + JSON params: PowerShell 5.1 syntax parse, Unicode smart-quote/injection resistance,
//     PID reuse StartTime check, and timeout refusal
await RunTest("restart_script_static_json_and_ps51_execution", async () =>
{
    var dir = MakeTempDir();
    try
    {
        // Construct adversarial directory name with ASCII ', Unicode smart quotes ‘’‚‛, $, [brackets], Chinese
        var trickyName = "O'Brien‘s’‚‛$env[1]练习";
        var appDir = Path.Combine(dir, trickyName);
        Directory.CreateDirectory(appDir);
        var workDir = UpdateService.CreateSecureWorkDirectory(appDir);

        var markerFile = Path.Combine(appDir, "pwned_injection.txt");
        var backupFile = Path.Combine(appDir, "ESNetauth_Pro.exe.old-upd-1");
        File.WriteAllText(backupFile, "old-backup");
        // Dummy non-existent target exe so Start-Process won't spawn anything unwanted, while still testing full script run
        var fakeExe = Path.Combine(appDir, "missing_target.exe");

        // A. Write static restart.ps1 + restart-params.json with a BOGUS StartTime for our own PID
        //    -> verifies PID-reuse detection does NOT wait 45s even though waitPid is alive!
        var (scriptPath, paramsPath) = UpdateService.WriteRestartHelperFiles(
            workDir: workDir,
            currentPid: Environment.ProcessId,
            startTimeUtcTicks: 1000L, // intentionally mismatched StartTime -> simulates PID reuse
            processName: "DifferentProcess",
            targetExePath: fakeExe,
            workingDirectory: appDir,
            backupFiles: [backupFile, $"abc’ ; Set-Content '{markerFile}' 'INJECTED' #"],
            timeoutSeconds: 10,
            showDialogOnTimeout: false);

        // Static script must contain ZERO interpolated user paths!
        var scriptText = File.ReadAllText(scriptPath, Encoding.UTF8);
        Assert(!scriptText.Contains(trickyName), "static restart.ps1 must NOT interpolate user paths");
        Assert(!scriptText.Contains("INJECTED"), "static restart.ps1 must NOT contain user backup strings");
        Assert(scriptText.Contains("ConvertFrom-Json"), "restart.ps1 reads parameters via ConvertFrom-Json");

        if (OperatingSystem.IsWindows())
        {
            var psExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");

            // 1) Parse script syntax with real PowerShell 5.1 AST parser (pass path via env var so -Command doesn't concatenate it)
            var parsePsi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            parsePsi.Environment["ESN_TEST_SCRIPT_PATH"] = scriptPath;
            parsePsi.ArgumentList.Add("-NoProfile");
            parsePsi.ArgumentList.Add("-Command");
            parsePsi.ArgumentList.Add(
                "$e = $null; [void][System.Management.Automation.Language.Parser]::ParseFile($env:ESN_TEST_SCRIPT_PATH, [ref]$null, [ref]$e); if ($e.Count -gt 0) { $e | Out-String | Write-Error; exit 1 }");
            using (var parseProc = Process.Start(parsePsi)!)
            {
                var stderr = await parseProc.StandardError.ReadToEndAsync();
                await parseProc.WaitForExitAsync();
                Assert(parseProc.ExitCode == 0, $"PowerShell 5.1 parser failed: {stderr}");
            }

            // 2) Execute restart.ps1 for real against mismatched StartTime (PID reuse): must finish quickly (<5s),
            //    the missing replacement must keep the backup. Never execute user-supplied data.
            var sw = Stopwatch.StartNew();
            var runPsi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory
            };
            runPsi.ArgumentList.Add("-NoProfile");
            runPsi.ArgumentList.Add("-ExecutionPolicy");
            runPsi.ArgumentList.Add("Bypass");
            runPsi.ArgumentList.Add("-File");
            runPsi.ArgumentList.Add(scriptPath);
            using (var runProc = Process.Start(runPsi)!)
            {
                await runProc.WaitForExitAsync();
                sw.Stop();
                Assert(runProc.ExitCode == 4, $"restart.ps1 PID-reuse case exited with {runProc.ExitCode}");
                Assert(sw.Elapsed < TimeSpan.FromSeconds(6), $"PID-reuse should exit immediately, took {sw.Elapsed}");
            }
            Assert(!File.Exists(markerFile), "smart-quote injection must NEVER execute");
            Assert(File.Exists(backupFile), "backup preserved when new executable is missing");
            Assert(File.ReadAllText(Path.Combine(appDir, "update-trace.log")).Contains("[Restart]"), "restart failure logged");
            UpdateService.CleanupWorkDirectory(workDir);

            // 3) Timeout refusal test: wait for OUR REAL PID + REAL StartTime with 1s timeout;
            //    also populate a nested staging/ folder with a read-only file inside hidden workDir2;
            //    since we stay alive, restart.ps1 MUST refuse to launch targetExe, exit with code 3, and clean workDir2!
            var workDir2 = UpdateService.CreateSecureWorkDirectory(appDir);
            var nestedStaging = Path.Combine(workDir2, "staging", "sub");
            Directory.CreateDirectory(nestedStaging);
            var roFile = Path.Combine(nestedStaging, "readonly_dummy.bin");
            File.WriteAllText(roFile, "dummy-payload");
            File.SetAttributes(roFile, FileAttributes.ReadOnly);

            var launchedFlag = Path.Combine(appDir, "fallback_launched.txt");
            using var curProc = Process.GetCurrentProcess();
            var (scriptPath2, _) = UpdateService.WriteRestartHelperFiles(
                workDir: workDir2,
                currentPid: curProc.Id,
                startTimeUtcTicks: curProc.StartTime.ToUniversalTime().Ticks,
                processName: curProc.ProcessName,
                targetExePath: dummyExe,
                workingDirectory: appDir,
                backupFiles: [],
                timeoutSeconds: 1,
                showDialogOnTimeout: false);

            var timeoutPsi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory
            };
            timeoutPsi.ArgumentList.Add("-NoProfile");
            timeoutPsi.ArgumentList.Add("-ExecutionPolicy");
            timeoutPsi.ArgumentList.Add("Bypass");
            timeoutPsi.ArgumentList.Add("-File");
            timeoutPsi.ArgumentList.Add(scriptPath2);
            using (var timeoutProc = Process.Start(timeoutPsi)!)
            {
                await timeoutProc.WaitForExitAsync();
                Assert(timeoutProc.ExitCode == 3, $"timeout refusal must exit with 3, got {timeoutProc.ExitCode}");
            }
            Assert(!File.Exists(launchedFlag), "must NOT silently launch target when old process did not exit");
            Assert(!Directory.Exists(workDir2), "workDir2 (with hidden/nested/readonly files) cleaned up even on timeout");

            // Process creation alone is insufficient. The same executable first
            // exits before initialization and then sends the ready acknowledgement.
            var failureFlag = Path.Combine(appDir, "simulate-init-failure");
            foreach (var fail in new[] { true, false })
            {
                if (fail) File.WriteAllText(failureFlag, "fail");
                else File.Delete(failureFlag);
                var wd = UpdateService.CreateSecureWorkDirectory(appDir);
                var (script, _) = UpdateService.WriteRestartHelperFiles(
                    wd, curProc.Id, 1000L, "OtherProcess", dummyExe, appDir, [backupFile], 5, false);
                runPsi.ArgumentList[^1] = script;
                using var helper = Process.Start(runPsi)!;
                await helper.WaitForExitAsync();
                Assert(helper.ExitCode == (fail ? 4 : 0), $"restart confirmation result: {helper.ExitCode}");
                Assert(File.Exists(backupFile) == fail, "delete backup only on ready acknowledgement");
                Assert(File.Exists(launchedFlag) == !fail, "child acknowledged only after successful initialization");
                UpdateService.CleanupWorkDirectory(wd);
            }
        }
    }
    finally { Directory.Delete(dir, true); }
});

// 13. Unique backup name avoids collision even when same backupTag already exists
await RunTest("unique_backup_collision_avoidance", () =>
{
    var dir = MakeTempDir();
    try
    {
        var staging = Path.Combine(dir, "staging");
        var dest = Path.Combine(dir, "dest");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(dest);

        File.WriteAllText(Path.Combine(dest, "ESNetauth_Pro.exe"), "orig");
        File.WriteAllText(Path.Combine(dest, "ESNetauth_Pro.exe.old-upd-fixed"), "previous-locked-backup");
        File.WriteAllText(Path.Combine(dest, "ESNetauthProHost.dll"), "orig-dll");

        File.WriteAllText(Path.Combine(staging, "ESNetauth_Pro.exe"), "new");
        File.WriteAllText(Path.Combine(staging, "ESNetauthProHost.dll"), "new-dll");

        var (replaced, backups) = UpdateService.ApplyStagedUpdate(staging, dest, backupTag: "old-upd-fixed");
        Assert(replaced.Count == 2, "2 files replaced");
        Assert(backups.Any(b => b.EndsWith("ESNetauth_Pro.exe.old-upd-fixed-1", StringComparison.OrdinalIgnoreCase)), "collision avoided with -1 suffix");
        Assert(File.ReadAllText(Path.Combine(dest, "ESNetauth_Pro.exe.old-upd-fixed")) == "previous-locked-backup", "pre-existing backup untouched");
    }
    finally { Directory.Delete(dir, true); }
    return Task.CompletedTask;
});

// 14. GuiSettings update_url serialization & Task Scheduler auto-start XML builder/parser
await RunTest("gui_settings_and_task_scheduler_xml", () =>
{
    var def = new GuiSettings();
    Assert(def.UpdateUrl == "https://github.com/yk23311/ESNetauth_Pro/releases/latest/download/update.json", "official default update source");
    foreach (var saved in new[] { "{}", "{\"update_url\":null}", "{\"update_url\":\"  \"}", "{\"update_url\":\"\"}" })
        Assert(JsonSerializer.Deserialize<GuiSettings>(saved)?.UpdateUrl == def.UpdateUrl, "existing blank source uses default");
    Assert(new GuiSettings { UpdateUrl = "  https://example.com/custom.json  " }.UpdateUrl == "https://example.com/custom.json",
        "preserve custom update sources");
    Assert(GuiSettingsService.Normalize(new GuiSettings { UpdateUrl = "" }).UpdateUrl == def.UpdateUrl, "reset to default");
    var json = JsonSerializer.Serialize(new GuiSettings { UpdateUrl = "https://example.com/update.json" });
    Assert(json.Contains("\"update_url\":\"https://example.com/update.json\""), "serialized as update_url");
    var parsed = JsonSerializer.Deserialize<GuiSettings>(json);
    Assert(parsed is not null && parsed.UpdateUrl == "https://example.com/update.json", "round-trip ok");

    // Task Scheduler XML generation & verification (spaces, Chinese, XML special chars '&')
    var exePath = @"C:\Program Files\ESNetauth & Pro\练习\ESNetauth_Pro.exe";
    var xml = GuiSettingsService.BuildAutoStartTaskXml(exePath, "S-1-5-21-1000-2000-3000-1001");
    Assert(xml.Contains("<RunLevel>HighestAvailable</RunLevel>"), "RunLevel is HighestAvailable");
    Assert(xml.Contains("<LogonTrigger>"), "has LogonTrigger");
    Assert(xml.Contains("<LogonType>InteractiveToken</LogonType>"), "uses InteractiveToken");
    Assert(xml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"), "runs on battery");
    Assert(GuiSettingsService.ParseAutoStartTaskXmlMatchesExe(xml, exePath), "XML matches expected exe");
    Assert(!GuiSettingsService.ParseAutoStartTaskXmlMatchesExe(xml, @"C:\Other\ESNetauth_Pro.exe"), "XML rejects different exe");
    Assert(!GuiSettingsService.ParseAutoStartTaskXmlMatchesExe(xml.Replace("HighestAvailable", "LeastPrivilege"), exePath),
        "XML rejects LeastPrivilege task");
    Assert(!GuiSettingsService.ParseAutoStartTaskXmlMatchesExe(xml.Replace("<Enabled>true</Enabled>", "<Enabled>false</Enabled>"), exePath),
        "XML rejects disabled task");

    return Task.CompletedTask;
});

// 15. FormatExceptionForUi & update-trace.log diagnostics (including empty-message FileNotFoundException)
await RunTest("format_exception_and_trace_log", () =>
{
    var dir = MakeTempDir();
    try
    {
        Assert(UpdateService.IsProtectedUserDataFile(UpdateService.UpdateTraceLogFileName),
            "update-trace.log is protected user data");
        Assert(!UpdateService.IsWhitelistedProgramFile(UpdateService.UpdateTraceLogFileName),
            "update-trace.log is not replaceable whitelist file");

        var emptyFNF = new FileNotFoundException(
            string.Empty,
            "System.Diagnostics.Process, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");
        var uiMsg = UpdateService.FormatExceptionForUi(emptyFNF);
        Assert(uiMsg.Contains("FileNotFoundException", StringComparison.Ordinal), $"must contain exception type: {uiMsg}");
        Assert(uiMsg.Contains("0x80070002", StringComparison.OrdinalIgnoreCase), $"must contain HResult: {uiMsg}");
        Assert(uiMsg.Contains("System.Diagnostics.Process", StringComparison.Ordinal), $"must contain FileName: {uiMsg}");

        var wrapped = new InvalidOperationException(string.Empty, new IOException("inner disk io"));
        var wrappedUi = UpdateService.FormatExceptionForUi(wrapped);
        Assert(wrappedUi.Contains("InvalidOperationException", StringComparison.Ordinal), "outer type present");
        Assert(wrappedUi.Contains("IOException", StringComparison.Ordinal), "inner type present");
        Assert(wrappedUi.Contains("inner disk io", StringComparison.Ordinal), "inner message present");

        UpdateService.AppendUpdateTrace(dir, "TestStep.EmptyMsg", "Simulated single-file probe failure", emptyFNF);
        var logPath = Path.Combine(dir, UpdateService.UpdateTraceLogFileName);
        Assert(File.Exists(logPath), "update-trace.log created");
        var logText = File.ReadAllText(logPath, Encoding.UTF8);
        Assert(logText.Contains("[TestStep.EmptyMsg]", StringComparison.Ordinal), "step name logged");
        Assert(logText.Contains("System.IO.FileNotFoundException", StringComparison.Ordinal), "full exception type logged");
        Assert(logText.Contains("0x80070002", StringComparison.OrdinalIgnoreCase), "HResult logged");
        Assert(logText.Contains("Message: <empty>", StringComparison.Ordinal), "empty message marked");
        Assert(logText.Contains("FileName: System.Diagnostics.Process", StringComparison.Ordinal), "FileName logged");
        Assert(logText.Contains("ToString:", StringComparison.Ordinal), "ToString section logged");
    }
    finally { Directory.Delete(dir, true); }
    return Task.CompletedTask;
});

// 16. Post-apply finalization failure preserves replaced files, never claims rollback, and supports fallback restart
await RunTest("post_apply_failure_preserves_files_and_fallback", () =>
{
    var dir = MakeTempDir();
    try
    {
        // Case A: post-apply WriteRestartHelperFiles throws empty-message FileNotFoundException
        var destA = Path.Combine(dir, "appA");
        var workA = Path.Combine(destA, ".esn-update-caseA");
        var stageA = Path.Combine(workA, "staging");
        Directory.CreateDirectory(destA);
        Directory.CreateDirectory(stageA);
        File.WriteAllText(Path.Combine(destA, "ESNetauth_Pro.exe"), "old-exe");
        File.WriteAllText(Path.Combine(destA, "ESNetauthProHost.dll"), "old-dll");
        File.WriteAllText(Path.Combine(stageA, "ESNetauth_Pro.exe"), "new-exe-A");
        File.WriteAllText(Path.Combine(stageA, "ESNetauthProHost.dll"), "new-dll-A");

        var preparedA = new PreparedUpdate("2.3.0", destA, workA, stageA);
        var resA = UpdateService.ApplyPreparedUpdate(
            preparedA,
            writeRestartHelperOverride: (wd, pid, ticks, name, exe, runDir, backups, timeout, dialog) =>
            {
                throw new FileNotFoundException(string.Empty, "SimulatedLazyAssembly");
            });

        Assert(File.ReadAllText(Path.Combine(destA, "ESNetauth_Pro.exe")) == "new-exe-A", "Case A: new exe preserved");
        Assert(File.ReadAllText(Path.Combine(destA, "ESNetauthProHost.dll")) == "new-dll-A", "Case A: new dll preserved");
        Assert(resA.ReplacedFiles.Count == 2, "Case A: 2 replaced files reported");
        Assert(!resA.HasRestartHelperFiles, "Case A: no stale restart helper files");
        Assert(!string.IsNullOrWhiteSpace(resA.PostApplyWarning) &&
               resA.PostApplyWarning.Contains("FileNotFoundException", StringComparison.Ordinal),
            $"Case A: warning includes exception type: {resA.PostApplyWarning}");
        var traceA = File.ReadAllText(Path.Combine(destA, UpdateService.UpdateTraceLogFileName), Encoding.UTF8);
        Assert(traceA.Contains("[WriteRestartHelperFiles]", StringComparison.Ordinal), "Case A: trace records failing step");
        Assert(traceA.Contains("SimulatedLazyAssembly", StringComparison.Ordinal), "Case A: trace records FileName");

        // Case B: restart helper write fails -> replaced files still preserved, HasRestartHelperFiles == false
        var destB = Path.Combine(dir, "appB");
        var workB = Path.Combine(destB, ".esn-update-caseB");
        var stageB = Path.Combine(workB, "staging");
        Directory.CreateDirectory(destB);
        Directory.CreateDirectory(stageB);
        File.WriteAllText(Path.Combine(destB, "ESNetauth_Pro.exe"), "old-exe");
        File.WriteAllText(Path.Combine(destB, "ESNetauthProHost.dll"), "old-dll");
        File.WriteAllText(Path.Combine(stageB, "ESNetauth_Pro.exe"), "new-exe-B");
        File.WriteAllText(Path.Combine(stageB, "ESNetauthProHost.dll"), "new-dll-B");

        var preparedB = new PreparedUpdate("2.3.0", destB, workB, stageB);
        var resB = UpdateService.ApplyPreparedUpdate(
            preparedB,
            writeRestartHelperOverride: (_, _, _, _, _, _, _, _, _) => throw new IOException("simulated disk error"));

        Assert(File.ReadAllText(Path.Combine(destB, "ESNetauth_Pro.exe")) == "new-exe-B", "Case B: new exe preserved");
        Assert(File.ReadAllText(Path.Combine(destB, "ESNetauthProHost.dll")) == "new-dll-B", "Case B: new dll preserved");
        Assert(!resB.HasRestartHelperFiles, "Case B: helper files absent as expected");
        Assert(resB.ProcessId == Environment.ProcessId, "Case B: captured PID before replace");
        Assert(resB.DestDir == destB, "Case B: DestDir recorded for fallback launch");
        Assert(!string.IsNullOrWhiteSpace(resB.PostApplyWarning) &&
               resB.PostApplyWarning.Contains("IOException", StringComparison.Ordinal),
            $"Case B: warning includes IOException: {resB.PostApplyWarning}");
    }
    finally { Directory.Delete(dir, true); }
    return Task.CompletedTask;
});

// 17. Fallback static env-var restart helper: PS 5.1 syntax parse + real execution
await RunTest("fallback_restart_helper_ps51_and_execution", async () =>
{
    var dir = MakeTempDir();
    try
    {
        var fallbackScript = UpdateService.GetStaticFallbackRestartCommand();
        Assert(fallbackScript.Contains("$env:ESN_UPD_TARGET_EXE", StringComparison.Ordinal),
            "fallback reads target from environment variable");

        if (OperatingSystem.IsWindows())
        {
            var psExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");

            // 1) Parse syntax with real PS 5.1 AST parser
            var tempScript = Path.Combine(dir, "fallback-check.ps1");
            File.WriteAllText(tempScript, fallbackScript, new UTF8Encoding(true));
            var parsePsi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            parsePsi.Environment["ESN_TEST_FALLBACK_PATH"] = tempScript;
            parsePsi.ArgumentList.Add("-NoProfile");
            parsePsi.ArgumentList.Add("-Command");
            parsePsi.ArgumentList.Add(
                "$e = $null; [void][System.Management.Automation.Language.Parser]::ParseFile($env:ESN_TEST_FALLBACK_PATH, [ref]$null, [ref]$e); if ($e.Count -gt 0) { $e | Out-String | Write-Error; exit 1 }");
            using (var p = Process.Start(parsePsi)!)
            {
                var err = await p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync();
                Assert(p.ExitCode == 0, $"Fallback PS 5.1 syntax error: {err}");
            }

            // 2) Execute LaunchFallbackRestartHelper with mismatched StartTime (immediate launch) and verify marker + cleanup
            var appDir = Path.Combine(dir, "app 'tricky' [1]");
            Directory.CreateDirectory(appDir);
            var cleanupDir = UpdateService.CreateSecureWorkDirectory(appDir);
            var marker = Path.Combine(appDir, "fallback_launched.txt");
            var backup = Path.Combine(appDir, "app.exe.old-upd-verified");
            var other = Path.Combine(appDir, "app.exe.old-upd-previous");
            File.WriteAllText(backup, "old");
            File.WriteAllText(other, "unconfirmed");

            UpdateService.LaunchFallbackRestartHelper(
                waitPid: Environment.ProcessId,
                startTimeUtcTicks: 1000L, // mismatched -> does not wait
                processName: "DifferentProcess",
                targetExePath: dummyExe,
                workingDirectory: appDir,
                cleanupDir: cleanupDir,
                timeoutSeconds: 10,
                showDialogOnTimeout: false,
                backupFiles: [backup]);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && (!File.Exists(marker) || Directory.Exists(cleanupDir)))
            {
                await Task.Delay(150);
            }
            Assert(File.Exists(marker), "fallback helper launched target");
            Assert(!Directory.Exists(cleanupDir), "fallback helper cleaned up workDir");
            Assert(!File.Exists(backup) && File.Exists(other), "only confirmed backup removed");
        }
    }
    finally { Directory.Delete(dir, true); }
});

await RunTest("host_api_requires_binding_on_every_request", async () =>
{
    var binding = (Port: 0, Token: "");
    int calls = 0, observedPort = 0;
    using var client = new HttpClient(new HostApiHandler(new StubRedirectHandler(request =>
    {
        var uri = request.RequestUri!;
        Assert(uri.Host == "127.0.0.1" && uri.Port == binding.Port, "only use current host");
        Assert(uri.PathAndQuery == "/api/status/sys?q=1", "preserve api path and query");
        Assert(request.Headers.GetValues("X-ESNetauth-Token").Single() == binding.Token, "use current token");
        calls++;
        return new HttpResponseMessage(HttpStatusCode.OK);
    }), () => binding, p => observedPort = p));
    foreach (var next in new[] { (0, ""), (5001, "one"), (5002, "two"), (5002, ""), (0, "expired") })
    {
        binding = next;
        try
        {
            using var result = await client.GetAsync("http://127.0.0.1:8080/api/status/sys?q=1");
            Assert(observedPort == binding.Port, "port reported to GUI");
        }
        catch (InvalidOperationException) when (binding.Port == 0 || binding.Token == "") { }
    }
    Assert(calls == 2, "no requests before host starts or after it stops");
});

await RunTest("proxy_poll_retries_only_status_until_deadline", async () =>
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    int reads = 0;
    var result = await ProxyJobPoller.WaitAsync(9, _ => ++reads switch
    {
        1 => throw new TaskCanceledException("single status GET timed out"),
        2 => Task.FromResult("""{"job_id":9,"pending":true}"""),
        _ => Task.FromResult("""{"job_id":9,"pending":false,"error":"","result":{"node":19}}""")
    }, deadline.Token);
    Assert(reads == 3 && result == """{"node":19}""", "return only completed matching result");
    await AssertThrowsAsync<InvalidOperationException>(() => ProxyJobPoller.WaitAsync(9,
        _ => Task.FromResult("""{"job_id":10,"pending":true}"""), deadline.Token),
        "never consume another job");
    deadline.Cancel();
    await AssertThrowsAsync<OperationCanceledException>(() => ProxyJobPoller.WaitAsync(9,
        _ => throw new Exception("cancelled poll should not run"), deadline.Token), "stop on overall cancellation");
});

Console.WriteLine($"UpdaterTests finished: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

sealed class StubRedirectHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(responder(request));
}
