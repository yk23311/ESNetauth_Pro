using System.Diagnostics;

namespace ESNetauthPro.Gui.Services;

// Explicit button only. The desktop target has no WinRT projections, so use the
// inbox Windows PowerShell 5.1 bridge. Do not take ownership of the OS hotspot.
internal static class HotspotMobile
{
    private const string Busy = "Windows 移动热点正在切换，请稍后查看。";
    private const string Fallback = "无法确认热点已开启，请在 Windows 移动热点设置中检查。";
    private static int _starting;

    public static Task<string> StartAsync(CancellationToken ct) => StartAsync(ct, RunAsync);

    internal static async Task<string> StartAsync(CancellationToken ct, Func<CancellationToken, Task<string>> run)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0) return Busy;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            var token = await run(limit.Token).ConfigureAwait(false);
            return token.Trim() switch
            {
                "on" => "Windows 移动热点已开启，保留现有连接。",
                "started" => "Windows 移动热点开启成功，沿用系统热点设置。",
                "busy" => Busy,
                "timeout" => "等待热点开启超时，请在 Windows 移动热点设置中查看当前状态。",
                "offline" => "Windows 未找到可共享的网络，请在移动热点设置中检查共享来源。",
                "wifi" => "请先打开 WLAN，再到 Windows 移动热点设置中检查。",
                "unsupported" => "当前设备、系统策略或权限不支持一键开启，请使用 Windows 移动热点设置。",
                _ => Fallback
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return "等待热点开启超时，请在 Windows 移动热点设置中查看当前状态。"; }
        catch (Exception) { return Fallback; }
        finally { Volatile.Write(ref _starting, 0); }
    }

    private static async Task<string> RunAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(Environment.SystemDirectory))
            return "unsupported";
        var home = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
        var info = new ProcessStartInfo(Path.Combine(home, "powershell.exe"))
        {
            WorkingDirectory = home,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", StartScript }
        };
        info.Environment["PSModulePath"] = Path.Combine(home, "Modules");
        ct.ThrowIfCancellationRequested();
        using var helper = Process.Start(info) ?? throw new IOException();
        try
        {
            var stdout = helper.StandardOutput.ReadToEndAsync(ct);
            var stderr = helper.StandardError.ReadToEndAsync(ct);
            await helper.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            return helper.ExitCode == 0 ? stdout.Result : "failed";
        }
        finally
        {
            // A pending Windows operation can still complete. Never try to undo it.
            if (!helper.HasExited) helper.Kill();
        }
    }

    // Fixed input and an allowlist of result tokens. Only the no-argument call
    // uses the saved system configuration without needing to inspect credentials.
    internal const string StartScript = """
        $ErrorActionPreference = 'Stop'
        try {
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $network = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType=WindowsRuntime]
            $tethering = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime]
            $connection = $network::GetInternetConnectionProfile()
            if ($null -eq $connection) { 'offline'; return }
            $capability = [string]$tethering::GetTetheringCapabilityFromConnectionProfile($connection)
            if ($capability -ne 'Enabled') { 'unsupported'; return }
            $manager = $tethering::CreateFromConnectionProfile($connection)
            $result = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime]
            $bridge = $null
            foreach ($method in [System.WindowsRuntimeSystemExtensions].GetMethods()) {
                if ($method.Name -eq 'AsTask' -and $method.IsGenericMethodDefinition -and
                    $method.GetGenericArguments().Length -eq 1 -and $method.GetParameters().Length -eq 1 -and
                    $method.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1') {
                    $bridge = $method.MakeGenericMethod($result)
                    break
                }
            }
            if ($null -eq $bridge) { 'unsupported'; return }
            $state = [string]$manager.TetheringOperationalState
            if ($state -eq 'On') { 'on'; return }
            if ($state -eq 'InTransition') { 'busy'; return }
            if ($state -ne 'Off') { 'failed'; return }
            $operation = $manager.StartTetheringAsync()
            $task = $bridge.Invoke($null, @($operation))
            if (-not $task.Wait(15000)) { 'timeout'; return }
            switch ([string]$task.Result.Status) {
                'Success' { 'started' }
                'OperationInProgress' { 'busy' }
                'WiFiDeviceOff' { 'wifi' }
                default { 'failed' }
            }
        } catch { 'failed' }
        """;
}
