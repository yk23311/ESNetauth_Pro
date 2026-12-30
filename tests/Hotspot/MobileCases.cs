using ESNetauthPro.Gui.Services;

// Exercise the process boundary with fake responses. Never launch PowerShell or WinRT.
internal static class MobileCases
{
    public static void Run()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Windows 移动热点：" + message);
        }

        static string Simulate(string token) =>
            HotspotMobile.StartAsync(default, _ => Task.FromResult(token)).GetAwaiter().GetResult();

        Check(Simulate("on\r\n").Contains("已开启"), "已开启保持原样");
        Check(Simulate("started").Contains("开启成功"), "按现有配置启动成功");
        Check(Simulate("busy").Contains("稍后"), "状态切换中");
        Check(Simulate("timeout").Contains("超时"), "未确认成功");
        Check(Simulate("offline").Contains("共享的网络"), "无可用连接");
        Check(Simulate("wifi").Contains("WLAN"), "无线设备关闭");
        foreach (var token in new[] { "unsupported", "failed", "", "started\nsecret" })
        {
            var text = Simulate(token);
            Check(text.Contains("设置") && !text.Contains("secret"), "失败时只显示安全的系统设置提示");
        }

        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = HotspotMobile.StartAsync(default, _ => gate.Task);
        Check(Simulate("started").Contains("稍后"), "重复点击不能启动第二个进程");
        gate.SetResult("on");
        Check(pending.GetAwaiter().GetResult().Contains("已开启"), "完成后解除并发限制");

        var calls = 0;
        try
        {
            HotspotMobile.StartAsync(new CancellationToken(true), _ =>
            {
                calls++;
                return Task.FromResult("started");
            }).GetAwaiter().GetResult();
            throw new InvalidOperationException("忽略了取消信号");
        }
        catch (OperationCanceledException) { }
        Check(calls == 0, "已取消不得启动");
        var error = HotspotMobile.StartAsync(default, _ => throw new IOException("secret")).GetAwaiter().GetResult();
        Check(error.Contains("设置") && !error.Contains("secret"), "系统异常脱敏");
        Check(Simulate("started").Contains("开启成功"), "失败后允许用户手动重试");

        const string script = HotspotMobile.StartScript;
        var start = script.IndexOf("$manager.StartTetheringAsync()", StringComparison.Ordinal);
        Check(start >= 0 && script.LastIndexOf("StartTetheringAsync", StringComparison.Ordinal) == start + 9 &&
              script[..start].Contains("$state -ne 'Off'") && script[..start].Contains("$capability -ne 'Enabled'"),
              "仅允许已关闭且系统支持的热点调用一次无参启动");
        foreach (var forbidden in new[] { "StopTethering", "AccessPointConfiguration", "ConfigureAccessPoint", "Passphrase" })
            Check(!script.Contains(forbidden, StringComparison.OrdinalIgnoreCase), "不重置或读取热点配置");
    }
}
