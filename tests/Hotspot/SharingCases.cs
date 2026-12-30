using System.Net;
using ESNetauthPro.Gui.Services;
using Adapter = ESNetauthPro.Gui.Services.WindowsHotspotPlatform.Adapter;

internal static class SharingCases
{
    private static readonly Adapter Ap = new(Guid.NewGuid(), "本地连接* 7",
        "Microsoft Wi-Fi Direct Virtual Adapter #3", false, IPAddress.Parse("192.168.137.1"), 24);
    private static readonly Adapter Wan = new(Guid.NewGuid(), "以太网",
        "Ethernet", true, IPAddress.Parse("10.0.0.5"), 24);
    private static readonly Adapter Tun = new(Guid.NewGuid(), "ESNetauth-Hotspot",
        "Wintun Userspace Tunnel", false, IPAddress.Parse("198.19.254.1"), 30);
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly HotspotNetwork Network = new(Ap.Id.ToString("B"), "192.168.137.1", 24, Ap.Name);
    private static readonly SharingBinding Original = new(Wan.Id, Ap.Id, Tun.Id);
    private static readonly SharingState Ready = new([Ap, Wan, Tun], [Wan.Id, Ap.Id, Tun.Id], [Wan.Id], [Ap.Id]);

    public static void Run()
    {
        var dynamicTun=Tun with { Address=IPAddress.Parse("198.19.253.1") };
        var alternative=Ready with { Adapters=[Ap,Wan,dynamicTun,Wan with {Id=Other,Address=Tun.Address}] };
        Check(alternative.Tun == Tun.Id, "网段冲突后未识别备用地址");
        var switched = new Fixture { State=alternative };
        var dynamicShare = switched.Start();
        Reject(() => dynamicShare.Attach(Network), "网卡和进程的专用网段不同");
        Check(switched.Writes.Count==0 && !dynamicShare.Pending, "验证失败不应写入共享或备份");
        dynamicShare.Attach(Network,dynamicTun.Address.ToString());
        Check(dynamicShare.IsAttached(Network),"备用地址接管");
        dynamicShare.Restore();
        Check(!dynamicShare.Pending,"备用地址恢复");
        Check((Ready with { Adapters=[Ap,Wan,Tun with { Address=IPAddress.Parse("198.19.254.2") }] }).Tun==null,
            "不得接管同网段其他地址");
        var f = new Fixture();
        var service = f.Start();
        service.Restore();
        Check(!service.Pending && !service.IsAttached(Network) && f.Reads == 0, "默认关闭时不得探测 ICS");
        service.Attach(Network);
        Check(service.Pending && f.Saved == Original && service.IsAttached(Network), "写前备份与切换复核");
        Check(!service.IsAttached(Network with { Address = "192.168.137.2" }), "旧热点地址失效");
        Reject(() => service.Attach(Network), "重复接管不可覆盖备份");
        service.Restore();
        service.Restore();
        Check(!service.Pending && f.Writes.SequenceEqual([Tun.Id, Wan.Id]), "仅切换公网且只恢复一次");

        foreach (var invalid in new[]
        {
            Ready with { Public = [] }, Ready with { Public = [Wan.Id, Other] },
            Ready with { Public = [Tun.Id] }, Ready with { Public = [Ap.Id] },
            Ready with { Private = [] }, Ready with { Private = [Other] },
            Ready with { Private = [Ap.Id, Other] }, Ready with { HasMappings = true },
            Ready with { Connections = [Ap.Id, Wan.Id] },
            Ready with { Adapters = [Wan, Ap with { Description = "Hyper-V" }, Tun] },
            Ready with { Adapters = [Wan, Ap, Ap with { Id = Other }, Tun] },
            Ready with { Adapters = [Wan, Ap, Tun, Tun with { Id = Other }] },
            Ready with { Adapters = [Wan, Ap, Tun with { Name = "ESNetauth-TUN" }] },
            Ready with { Adapters = [Wan, Ap, Tun with { Description = "Realtek Ethernet" }] },
            Ready with { Adapters = [Wan, Ap, Tun with { Address = IPAddress.Parse("198.18.0.1") }] },
            Ready with { Adapters = [Wan, Ap, Tun with { HasGateway = true }] },
            Ready with { Adapters = [Wan, Ap, Tun with { PrefixLength = 24 }] }
        })
        {
            f = new() { State = invalid };
            Reject(() => f.Start().Attach(Network), "有歧义、已有映射或身份不符");
            Check(!f.Pending && f.Writes.Count == 0, "无效配置不得写入或接管");
        }

        f = new() { FailSave = true };
        Reject(() => f.Start().Attach(Network), "保存失败");
        Check(f.Writes.Count == 0, "日志持久化是切换前提");

        var registering = Ready with { Connections = [Wan.Id, Ap.Id] };
        f = new() { State = registering };
        f.BeforeRead = n => { if (n == 3) f.State = Ready; };
        service = f.Start();
        service.Attach(Network);
        Check(service.IsAttached(Network) && f.Writes.Count == 1, "网卡先于 ICS 连接注册");
        service.Restore();

        f = new() { State = registering };
        f.BeforeRead = n =>
        {
            if (n == 2) f.State = Ready with
            {
                Adapters = [Wan with { Id = Other }, Ap, Tun],
                Public = [Other], Connections = [Other, Ap.Id, Tun.Id]
            };
        };
        Reject(() => f.Start().Attach(Network), "等待注册期间用户改变共享源");
        Check(!f.Pending && f.Writes.Count == 0, "注册等待不得越过用户改动");

        f = new() { BeforeWrite = () => f.State = Ready with { Public = [Other] } };
        Reject(() => f.Start().Attach(Network), "写前手动改动");
        Check(f.Writes.Count == 0 && !f.Pending, "写前再次校验");

        f = new() { BeforeWrite = () => f.State = Ready with { HasMappings = true } };
        Reject(() => f.Start().Attach(Network), "写前检测到端口映射");
        Check(f.Writes.Count == 0 && !f.Pending, "已有端口映射不得切换");

        f = new() { FailAfterSwitch = true };
        Reject(() => f.Start().Attach(Network), "COM 已生效但返回错误");
        Check(f.Writes.SequenceEqual([Tun.Id, Wan.Id]) && !f.Pending, "切换报错后回滚");

        f = new() { AfterWrite = id => { if (id == Tun.Id) f.Now += TimeSpan.FromMinutes(1); } };
        Reject(() => f.Start().Attach(Network), "COM 写入超时");
        Check(f.Writes.SequenceEqual([Tun.Id, Wan.Id]) && !f.Pending, "迟到的切换应在同一操作内恢复");

        foreach (bool timeout in new[] { false, true })
        {
            f = new() { FailAfterSwitch = !timeout };
            f.AfterWrite = id =>
            {
                if (id != Tun.Id) return;
                if (timeout) f.Now += TimeSpan.FromMinutes(1);
                f.State = Ready;
                int visibleAt = f.Reads + 6;
                f.BeforeRead = n =>
                {
                    Check(f.Pending, "等待迟到切换时必须保留日志");
                    if (timeout && n == visibleAt - 3) f.State = Ready with { Public = [] };
                    if (n == visibleAt) f.State = Ready with { Public = [Tun.Id] };
                };
            };
            Reject(() => f.Start().Attach(Network), "写入报错或超时后，ICS 延迟显示新共享源");
            Check(f.Writes.SequenceEqual([Tun.Id, Wan.Id]) && !f.Pending && f.State.IsPublic(Wan.Id),
                "不能凭仍显示原共享源的第一次读取清理日志");
        }

        f = new() { FailAfterSwitch = true, IgnoreWrites = true };
        f.BeforeRead = n => { if (n == 5) f.State = Ready with { Public = [Other] }; };
        Reject(() => f.Start().Attach(Network), "回滚复核期间出现其他共享源");
        Check(f.Pending && f.Writes.SequenceEqual([Tun.Id]), "迟到的第三方改动不得被覆盖");

        f = new() { FailAfterSwitch = true };
        f.AfterWrite = id =>
        {
            if (id != Wan.Id) return;
            int changedAt = f.Reads + 2;
            f.BeforeRead = n => { if (n == changedAt) f.State = Ready with { Public = [Other] }; };
        };
        Reject(() => f.Start().Attach(Network), "恢复后只短暂显示了原共享源");
        Check(f.Pending && f.Writes.SequenceEqual([Tun.Id, Wan.Id]), "恢复不稳定时保留日志，不重复写入");

        f = new() { AfterWrite = id => { if (id == Tun.Id) f.State = Ready with { Public = [Other] }; } };
        Reject(() => f.Start().Attach(Network), "复核发现第三方改动");
        Check(f.Writes.SequenceEqual([Tun.Id]) && f.Pending, "回滚不得覆盖第三方改动");

        f = new() { IgnoreWrites = true };
        Reject(() => f.Start().Attach(Network), "COM 成功返回但状态未变");
        Check(!f.Pending && f.Writes.SequenceEqual([Tun.Id]), "复核有界且不重复写");

        f = new() { BeforeWrite = () => f.Now += TimeSpan.FromMinutes(1) };
        Reject(() => f.Start().Attach(Network), "ICS 写前超时");
        Check(f.Writes.Count == 0 && !f.Pending, "超时探测不得迟到写入");

        f = new();
        service = f.Start();
        service.Attach(Network);
        foreach (var changed in new[]
        {
            f.State with { Public = [Other] }, f.State with { Private = [Other] },
            f.State with { Public = [] }, f.State with { HasMappings = true },
            f.State with { Adapters = [Ap, Wan, Tun with { Name = "第三方" }] },
            f.State with { Adapters = [Ap, Tun] }
        })
        {
            f.State = changed;
            Reject(service.Restore, "不可覆盖第三方状态");
            Check(f.Writes.Count == 1 && service.Pending, "冲突保留恢复记录");
        }
        f.State = Ready;
        service.Restore();
        Check(!service.Pending && f.Writes.Count == 1, "用户已恢复原共享，清理日志即可");

        f = new() { Saved = Original, State = Ready with { Public = [Tun.Id] } };
        service = f.Start();
        Check(service.Pending && f.Reads == 0 && !service.IsAttached(Network), "重启仅报告待恢复");
        Reject(() => service.Attach(Network), "重启不可覆盖日志");
        f.IgnoreWrites = true;
        Reject(service.Restore, "恢复必须复核");
        Check(service.Pending, "恢复未完成时保留记录");
        f.IgnoreWrites = false;
        var gone = Ready with
        {
            Public = [], Connections = [Wan.Id, Ap.Id], Adapters = [Wan, Ap],
            AllInterfaceIds = new HashSet<Guid> { Wan.Id, Ap.Id }
        };
        f.State = gone;
        service.Restore();
        Check(!service.Pending && f.State.Public.Single() == Wan.Id, "崩溃后 TUN 已消失");

        var stale = gone with { Public = [Tun.Id], Connections = Ready.Connections };
        f = new() { Saved = Original, State = stale };
        f.Start().Restore();
        Check(!f.Pending && f.State.Public.Single() == Wan.Id, "TUN 已退出，ICS 暂时仍显示记录中的 GUID");

        foreach (var state in new[] { gone, stale })
        {
            var inactive = state with { AllInterfaceIds = new HashSet<Guid> { Wan.Id, Ap.Id, Tun.Id } };
            foreach (var uncertain in new[]
            {
                inactive, state with { AllInterfaceIds = null },
                state with { AllInterfaceIds = new HashSet<Guid> { Wan.Id } }
            })
            {
                f = new() { Saved = Original, State = uncertain };
                Reject(f.Start().Restore, "无首选 IPv4、停用或枚举不完整时不能认定 TUN 已消失");
                Check(f.Pending && f.Writes.Count == 0, "网卡身份未确认时不得恢复");
            }
            f = new() { Saved = Original, State = state };
            f.BeforeWrite = () => f.State = inactive;
            Reject(f.Start().Restore, "恢复写入前 TUN 的 GUID 再次出现");
            Check(f.Pending && f.Writes.Count == 0, "写入前必须再次检查完整网卡清单");
        }

        f = new() { Saved = Original with { Previous = Ap.Id } };
        Reject(f.Start().Restore, "日志角色冲突");
        Check(f.Writes.Count == 0, "无效记录不得驱动 ICS");
    }

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("应拒绝操作：" + reason);
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception("模拟共享测试失败：" + reason);
    }

    private sealed class Fixture : TimeProvider, ISharingConnections, ISharingJournal
    {
        public SharingState State = Ready;
        public SharingBinding? Saved;
        public readonly List<Guid> Writes = [];
        public int Reads;
        public bool FailAfterSwitch, IgnoreWrites, FailSave;
        public Action? BeforeWrite;
        public Action<int>? BeforeRead;
        public Action<Guid>? AfterWrite;
        public TimeSpan Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
        public HotspotSharing Start() => new(this, this, this, () => Now += TimeSpan.FromMilliseconds(200));

        public bool Pending => Saved != null;
        public SharingBinding Load() => Saved ?? throw new IOException();
        public void Save(SharingBinding value)
        {
            if (FailSave || Saved != null) throw new IOException();
            Saved = value;
        }
        public void Clear() => Saved = null;
        public SharingState Inspect()
        {
            if (++Reads > 100) throw new Exception("复核次数超限");
            BeforeRead?.Invoke(Reads);
            return State;
        }
        public void EnablePublic(Guid target, Action<SharingState> confirm)
        {
            BeforeWrite?.Invoke();
            confirm(Inspect());
            Check(Saved == Original, "切换前已写入原共享 GUID 对");
            Writes.Add(target);
            if (!IgnoreWrites) State = State with { Public = [target] };
            AfterWrite?.Invoke(target);
            if (FailAfterSwitch && target == Tun.Id) throw new IOException();
        }
    }
}
