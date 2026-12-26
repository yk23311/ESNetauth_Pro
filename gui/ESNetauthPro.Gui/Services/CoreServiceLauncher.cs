using System.Text.Json;
using ESNetauthPro.Gui.Models;

namespace ESNetauthPro.Gui.Services;

public sealed record CoreLaunchResult(bool Connected, SysStatusDto? SysStatus, string Message);

public static class CoreServiceLauncher
{
    private const string ConfigFileName = "config.json";
    private static int _stopAttempted;

    public static bool StopAlreadyAttempted => Volatile.Read(ref _stopAttempted) != 0;

    public static bool IsHostRunning
    {
        get
        {
            try { return NativeHost.IsRunning; }
            catch { return false; }
        }
    }

    public static bool IsHostExitRequested
    {
        get
        {
            try { return NativeHost.ExitRequested; }
            catch { return false; }
        }
    }

    public static string LastHostError
    {
        get
        {
            try { return NativeHost.LastError; }
            catch { return string.Empty; }
        }
    }

    public static async Task<CoreLaunchResult> EnsureRunningAsync(
        ApiClient api,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var configPath = ResolveConfigPath();
        var workDir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir))
        {
            try
            {
                Environment.CurrentDirectory = workDir;
            }
            catch
            {
                // Ignore if working directory cannot be updated
            }
        }

        var configuredPort = TryReadConfiguredWebPort(configPath);
        if (configuredPort.HasValue)
            api.SetPort(configuredPort.Value);

        if (!IsHostRunning)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _stopAttempted, 0);
            onProgress?.Invoke("正在启动内置核心服务…");

            int rc;
            string startError;
            try
            {
                (rc, startError) = await Task.Run(() =>
                {
                    var code = NativeHost.Start(configPath, probeUrl: null, out var err);
                    return (code, err);
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (DllNotFoundException ex)
            {
                return new CoreLaunchResult(false, null, $"无法加载核心组件 {NativeHost.DllName}：{ex.Message}");
            }
            catch (Exception ex)
            {
                return new CoreLaunchResult(false, null, $"启动内置核心服务失败：{ex.Message}");
            }

            if (rc != 0)
            {
                var detail = string.IsNullOrWhiteSpace(startError)
                    ? $"错误码 {rc}"
                    : startError;
                return new CoreLaunchResult(false, null, $"启动内置核心服务失败：{detail}");
            }
        }

        var boundPort = NativeHost.Port;
        if (boundPort is >= 1 and <= 65535)
            api.SetPort(boundPort);

        onProgress?.Invoke($"正在连接内置核心服务（127.0.0.1:{api.CurrentPort}）…");

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            var probe = await TryProbeAsync(api, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
            if (probe is not null)
                return new CoreLaunchResult(true, probe, "核心服务已连接");

            if (!IsHostRunning)
            {
                var lastErr = NativeHost.LastError;
                var suffix = string.IsNullOrWhiteSpace(lastErr) ? string.Empty : $"：{lastErr}";
                return new CoreLaunchResult(false, null, $"内置核心服务启动后已停止{suffix}");
            }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        return new CoreLaunchResult(false, null, "等待内置核心服务响应超时（15 秒）");
    }

    public static async Task<CoreLaunchResult> RestartAsync(
        ApiClient api,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        onProgress?.Invoke("正在停止内置核心服务…");
        await StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        return await EnsureRunningAsync(api, onProgress, ct).ConfigureAwait(false);
    }

    public static Task StopAsync()
    {
        return Task.Run(StopSync);
    }

    public static Task<bool> StopAsync(TimeSpan timeout)
    {
        return Task.Run(() => StopSync(timeout));
    }

    public static void StopSync()
    {
        Interlocked.Exchange(ref _stopAttempted, 1);
        try
        {
            NativeHost.Stop();
        }
        catch
        {
            // Ignore if native host DLL was never loaded
        }
    }

    public static bool StopSync(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _stopAttempted, 1);
        try
        {
            var ms = (uint)Math.Clamp((long)timeout.TotalMilliseconds, 0, int.MaxValue);
            return NativeHost.Stop(ms);
        }
        catch
        {
            // Ignore if native host DLL was never loaded
            return true;
        }
    }

    private static async Task<SysStatusDto?> TryProbeAsync(ApiClient api, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await api.GetSysStatusAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public static string GetConfigDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        var targetDir = !string.IsNullOrWhiteSpace(baseDir) ? baseDir : Environment.CurrentDirectory;
        return Path.GetFullPath(targetDir);
    }

    private static string ResolveConfigPath()
    {
        return Path.Combine(GetConfigDirectory(), ConfigFileName);
    }

    private static int? TryReadConfiguredWebPort(string configPath)
    {
        if (!File.Exists(configPath))
            return null;

        try
        {
            var json = File.ReadAllText(configPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            if (doc.RootElement.TryGetProperty("web_port", out var portEl) &&
                portEl.ValueKind == JsonValueKind.Number &&
                portEl.TryGetInt32(out var port) &&
                port is >= 1 and <= 65535)
            {
                return port;
            }
        }
        catch
        {
            // Ignore unreadable or corrupt config.json and fall back to default port.
        }

        return null;
    }
}
