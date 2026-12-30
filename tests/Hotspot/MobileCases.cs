using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

// All operations, including adapter identity and the Windows bridge, are fake.
internal static class MobileCases
{
    private static readonly Guid Uplink = new("4b65b450-3623-4d92-a021-19ee5df7c150");
    private static readonly HotspotNetwork Ap = new("{1924bc8f-70bb-418c-987d-52c1eba06bcc}", "192.168.137.1", 24, "AP");

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Windows 移动热点：" + reason);
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        const string script = HotspotMobile.Script;
        Check(!script.Contains("GetInternetConnectionProfile") && script.Contains("NetworkAdapterId"),
            "启动热点必须根据物理网卡 GUID 选择共享来源，不能使用当前 TUN 出口");
        Check(script.Contains("$state -ne 'Off'") && script.Contains("$state -ne 'On'") &&
              script.Contains("$manager.StartTetheringAsync()") && script.Contains("$manager.StopTetheringAsync()") &&
              script.Contains("[Console]::ReadLine()") && script.Contains("GetTetheringCapabilityFromConnectionProfile"),
              "只允许确认后按当前状态执行启动或停止");
        foreach (var forbidden in new[] { "AccessPointConfiguration", "ConfigureAccessPoint", "Passphrase" })
            Check(!script.Contains(forbidden, StringComparison.OrdinalIgnoreCase), "禁止读取或重置热点配置");

        var primary = new LinkDto { Id = Uplink.ToString("B"), Name = "Ethernet", Physical = true,
            Up = true, Present = true, Enabled = true, Online = true, Aggregate = true, EffectiveWeight = 20 };
        var wifi = primary with { Id = "{12345678-0000-0000-0000-000000000000}", Name = "Wi-Fi" };
        var tun = primary with { Id = "{22222222-0000-0000-0000-000000000000}", Name = WindowsHotspotPlatform.TunName, Physical = false };
        LinksSnapshot links = new() { PrimaryId = primary.Id, Links = [tun, wifi, primary] };
        var plan = GatewayPlan.Create(links, new() { TunNow = true }, new(), 0);
        await ReadinessCases.Run(links);
        var f = new Fake { Network = Ap };
        var s = f.Session();
        Check(f.Inspections == 0 && !s.State.Enabled, "系统自行开启时不接管");
        await s.RefreshAsync(() => plan);
        Check(f.Inspections == 0 && f.Events.Count == 0, "后台刷新不能启动");
        await s.ApplyAsync(plan, links, default);
        Check(s.State.Enabled && f.Events.SequenceEqual(["open"]), "已有热点只接管");
        await s.StopAsync();
        Check(f.Events.SequenceEqual(["open", "close"]) && f.Network == Ap, "停止后保留已有热点");

        f = new Fake();
        s = f.Session();
        var through = plan with { Options = new(true,true), Revision = 1 };
        await s.ApplyAsync(plan, links, default, _ => Task.FromResult(through));
        Check(f.Last == through.Options, "使用开热点后复核的出口");
        f.RejectNext = true;
        bool changed = await s.ApplyAsync(plan, links, default);
        Check(!changed && s.State.Enabled && f.Last == through.Options && !f.Events.Contains("stop") &&
            s.State.Status.Contains("原设置") && s.State.Detail.Contains("模拟节点失效"), "失败保留原代理，不重启系统热点");
        await s.RefreshAsync(null);
        Check(s.State.Enabled && f.Last == through.Options, "短暂缺少电脑状态不会拆除热点");
        await s.RefreshAsync(() => through);
        f.Generation++;
        await s.RefreshAsync(null);
        Check(!s.State.Enabled && !f.Events.Contains("stop"), "等待电脑状态期间仍校验网卡身份");
        f = new Fake { Network = Ap };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        for (int i=0;i<3;i++) await s.RefreshAsync(null);
        Check(!s.State.Enabled && f.Network == Ap, "连续失去状态后释放转发，保留外部热点");
        Console.WriteLine("PASS  rc8 recheck after AP start, rollback, bounded missing polls and lease checks (fakes)");

        f = new Fake { Wait = 2 };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(f.Events.SequenceEqual(["start", "open"]) && s.State.Enabled, "一键开启后等待就绪");
        await s.ApplyAsync(plan with { Options = new(false) }, links, default);
        Check(s.State.Enabled && f.Events.Count(e => e == "start") == 1 && !f.Events.Contains("stop"), "改策略不重启热点");
        Check(await s.StopAsync() && f.Events.TakeLast(2).SequenceEqual(["close", "stop"]), "先释放网卡再关自建热点");
        await s.StopAsync();
        Check(f.Events.Count(e => e == "stop") == 1, "重复关闭无副作用");

        foreach (bool replaced in new[] { false, true })
        {
            f = new Fake();
            s = f.Session();
            await s.ApplyAsync(plan, links, default);
            if (replaced) f.Generation++; else f.Network = null;
            await s.RefreshAsync(() => plan);
            f.Network = Ap;
            await s.RefreshAsync(() => plan);
            Check(!s.State.Enabled && f.Events.SequenceEqual(["start", "open", "close"]),
                "外部关停或同 GUID 同 IP 重开不得继续转发、自动重开或误关");
        }
        f = new Fake { Start = "on" };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        await s.StopAsync();
        Check(!f.Events.Contains("stop") && f.Events.Contains("open"), "并发启动时 Windows 已开启则不认领");
        f = new Fake { ReplaceDuringStop = true };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        await s.StopAsync();
        Check(!f.Events.Contains("stop") && f.Network == Ap, "停止前复核热点身份");
        f = new Fake { FailOpen = true };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(!s.State.Enabled && f.Events.Last() == "stop" && s.State.Detail.Contains("驱动"), "驱动失败时回滚自建热点");
        f = new Fake { FailOpen = true, Network = Ap };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(!s.State.Enabled && !f.Events.Contains("stop"), "驱动失败时保留系统热点");
        f = new Fake { Ambiguous = true };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(!s.State.Enabled && f.Events.Count == 0 && s.State.Detail.Contains("歧义"), "网卡不明确时禁止开启或切换热点");
        f = new Fake { FailClose = true };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(!await s.StopAsync() && s.OwnsSession && !f.Events.Contains("stop"), "转发未停止前不能关闭热点");
        f.FailClose = false;
        Check(await s.StopAsync(true) && f.Events.TakeLast(2).SequenceEqual(["close", "stop"]), "停止重试后再关热点");
        f = new Fake { Generation = 0, Network = Ap };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(!s.State.Enabled && f.Events.Count == 0, "地址身份未确认不得转发");
        f = new Fake { WithPending = true };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(s.State.Pending && f.Inspections == 0 && f.Events.Count == 0, "旧版日志恢复前不启用热点");
        f = new Fake { Stop = "timeout" };
        s = f.Session();
        await s.ApplyAsync(plan, links, default);
        Check(!await s.StopAsync() && s.State.Detail.Contains("超时") && !s.State.Enabled, "关闭超时有提示");
        await s.StopAsync();
        Check(f.Events.Count(e => e == "stop") == 1, "超时后不自动重试关闭");

        foreach (var (token, hint) in new[] { ("busy","稍后"), ("timeout","超时"), ("offline","共享"),
                ("wifi","WLAN"), ("unsupported","设置"), ("started\nsecret","设置"), ("error","设置") })
        {
            f = new Fake { Start = token };
            s = f.Session();
            await s.ApplyAsync(plan, links, default);
            Check(!s.State.Enabled && f.Events.SequenceEqual(["start"]) && s.State.Detail.Contains(hint) &&
                  !s.State.Detail.Contains("secret"), "启动失败或未知响应不能取得所有权");
        }
        f = new Fake();
        s = f.Session();
        await s.ApplyAsync(plan, new LinksSnapshot { PrimaryId = tun.Id, Links = [tun] }, default);
        Check(!s.State.Enabled && f.Events.Count == 0 && s.State.Detail.Contains("物理"), "无可用物理上行时不共享 TUN");
        using var cts = new CancellationTokenSource();
        f = new Fake { AfterStart = cts.Cancel };
        s = f.Session();
        await s.ApplyAsync(plan, links, cts.Token);
        Check(!s.State.Enabled && f.Events.SequenceEqual(["start", "stop"]), "启动完成时取消只回滚本次启动");
        await s.ApplyAsync(plan, links, cts.Token);
        Check(f.Events.Count == 2, "取消后不再启动");
        Console.WriteLine("PASS  One-click hotspot, physical uplink, delayed adapter, external stop, reuse, rollback, timeout and cancellation (fakes)");
    }

    private sealed class Fake : IHotspotPlatform, IHotspotSharing, IGatewayWorker
    {
        public readonly List<string> Events = [];
        public HotspotNetwork? Network;
        public int Wait, Inspections;
        public GatewayOptions? Last;
        public bool RejectNext;
        public long Generation = 42;
        public bool ReplaceDuringStop, FailOpen, FailClose, WithPending, Ambiguous;
        public string Start = "started", Stop = "stopped";
        public Action? AfterStart;
        public HotspotSession Session() => new(this, this, this, _ => Generation, CommandAsync);
        public bool Pending => WithPending;
        public void Restore() => throw new InvalidOperationException("不能更改共享源");
        public bool Running { get; private set; }
        public HotspotSnapshot Inspect()
        {
            Inspections++;
            if (Ambiguous) return new(null, false, false, "网卡歧义");
            return new(Network == null || Wait-- > 0 ? null : Network, true, false, "等待热点") { CanStart = Network == null };
        }
        private Task<string> CommandAsync(bool stop, Guid source, Func<bool> confirm, CancellationToken ct)
        {
            Check(source == Uplink, "上行网卡优先级");
            if (stop && ReplaceDuringStop) Generation++;
            if (!confirm()) return Task.FromResult("changed");
            Events.Add(stop ? "stop" : "start");
            if (stop)
            {
                if (Stop == "stopped") Network = null;
                return Task.FromResult(Stop);
            }
            if (Start == "error") throw new IOException("secret");
            if (Start is "started" or "on") Network = Ap;
            AfterStart?.Invoke();
            return Task.FromResult(Start);
        }
        void IGatewayWorker.Start(GatewayPlan plan)
        {
            Check(plan.Ingress == Ap, "缺少热点接口");
            if (RejectNext) { RejectNext = false; throw new InvalidOperationException("模拟节点失效"); }
            Last = plan.Options;
            if (FailOpen) throw new InvalidOperationException("驱动未绑定");
            Running = true;
            Events.Add("open");
        }
        void IGatewayWorker.Stop()
        {
            if (FailClose) throw new IOException();
            if (Running) Events.Add("close");
            Running = false;
        }
        public void UpdateLinks(GatewayPlan plan) { }
        public GatewayStats Read() => new(0, 0, 0, [], Ingress: new(0, 0, 0, 0, 0, 0));
    }
}
