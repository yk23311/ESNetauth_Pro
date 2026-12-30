using System.Diagnostics;

namespace ESNetauthPro.Gui.Services;

// The desktop build has no WinRT projection. Pass only a validated adapter GUID
// and a verb to inbox PowerShell. Never interpolate a connection name or SSID.
internal static class HotspotMobile
{
    internal delegate Task<string> Command(bool stop, Guid source, Func<bool> confirm, CancellationToken ct);

    internal static async Task<bool> ChangeAsync(bool stop, Guid source, Func<bool> confirm, Command run)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(stop ? 10 : 22));
        string token;
        try
        {
            token = (await run(stop, source, confirm, timeout.Token).ConfigureAwait(false)).Trim();
        }
        catch (OperationCanceledException) { token = "timeout"; }
        catch (Exception) { token = "failed"; }
        return (stop, token) switch
        {
            (false, "started") => true,
            (false, "on") => false,
            (true, "off" or "stopped" or "changed") => true,
            (_, "timeout") => throw new InvalidOperationException("操作超时，请在 Windows 设置中检查移动热点状态。"),
            (_, "busy") => throw new InvalidOperationException("Windows 正在切换移动热点，请稍后检查。"),
            (false, "offline") => throw new InvalidOperationException("Windows 未找到可共享的物理网络，请检查上行网卡。"),
            (false, "wifi") => throw new InvalidOperationException("请先打开 WLAN，再重试热点共享。"),
            (false, "changed") => throw new InvalidOperationException("热点状态已变化，请在 Windows 设置中检查。"),
            (true, _) => throw new InvalidOperationException("未确认热点关闭，请在 Windows 设置中检查移动热点。"),
            _ => throw new InvalidOperationException("未能开启移动热点，请检查 Windows 移动热点设置、系统权限和所选上行网卡。")
        };
    }

    internal static async Task<string> RunAsync(bool stop, Guid source, Func<bool> confirm, CancellationToken ct)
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
            RedirectStandardInput = true,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Script }
        };
        info.Environment["PSModulePath"] = Path.Combine(home, "Modules");
        info.Environment["ESN_MOBILE_SOURCE"] = source.ToString("D");
        info.Environment["ESN_MOBILE_ACTION"] = stop ? "stop" : "start";
        ct.ThrowIfCancellationRequested();
        using var helper = Process.Start(info) ?? throw new IOException();
        try
        {
            var stderr = helper.StandardError.ReadToEndAsync(ct);
            var reply = await helper.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            if (reply == "confirm")
            {
                // Process startup may have overlapped a manual change. Confirm
                // as close to the WinRT call as possible, not before launching.
                var approved = confirm() && !ct.IsCancellationRequested;
                await helper.StandardInput.WriteLineAsync(approved ? "yes" : "no").ConfigureAwait(false);
                helper.StandardInput.Close();
                reply = await helper.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            }
            var extra = await helper.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await helper.WaitForExitAsync(ct).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            return helper.ExitCode == 0 && extra.Length == 0 && reply != null ? reply : "failed";
        }
        finally
        {
            // Never issue an opposite operation on an unconfirmed result.
            if (!helper.HasExited) helper.Kill();
        }
    }

    internal const string Script = """
        $ErrorActionPreference = 'Stop'
        try {
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $network = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType=WindowsRuntime]
            $tethering = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime]
            $stop = $env:ESN_MOBILE_ACTION -eq 'stop'
            if (!$stop -and $env:ESN_MOBILE_ACTION -ne 'start') { 'failed'; return }
            $source = [guid]$env:ESN_MOBILE_SOURCE
            $connection = $null
            foreach ($profile in $network::GetConnectionProfiles()) {
                if ($null -ne $profile.NetworkAdapter -and $profile.NetworkAdapter.NetworkAdapterId -eq $source -and
                    ($stop -or [string]$profile.GetNetworkConnectivityLevel() -ne 'None')) {
                    $connection = $profile
                    break
                }
            }
            if ($null -eq $connection) { 'offline'; return }
            if (!$stop -and [string]$tethering::GetTetheringCapabilityFromConnectionProfile($connection) -ne 'Enabled') {
                'unsupported'; return
            }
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
            [Console]::WriteLine('confirm')
            if ([Console]::ReadLine() -ne 'yes') { 'changed'; return }
            $state = [string]$manager.TetheringOperationalState
            if ($state -eq 'InTransition') { 'busy'; return }
            if ($stop) {
                if ($state -eq 'Off') { 'off'; return }
                if ($state -ne 'On') { 'failed'; return }
                $operation = $manager.StopTetheringAsync()
            } else {
                if ($state -eq 'On') { 'on'; return }
                if ($state -ne 'Off') { 'failed'; return }
                $operation = $manager.StartTetheringAsync()
            }
            $task = $bridge.Invoke($null, @($operation))
            $limit = if ($stop) { 7000 } else { 15000 }
            if (-not $task.Wait($limit)) { 'timeout'; return }
            switch ([string]$task.Result.Status) {
                'Success' { if ($stop) { 'stopped' } else { 'started' } }
                'OperationInProgress' { 'busy' }
                'WiFiDeviceOff' { 'wifi' }
                default { 'failed' }
            }
        } catch { 'failed' }
        """;
}
