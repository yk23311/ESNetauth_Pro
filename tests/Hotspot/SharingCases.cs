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
    private static readonly SharingBinding Original = new(Wan.Id, Ap.Id, Tun.Id);
    private static readonly SharingState Ready = new([Ap, Wan, Tun], [Wan.Id, Ap.Id, Tun.Id], [Wan.Id], [Ap.Id]);

    public static void Run()
    {
        var dynamicTun=Tun with { Address=IPAddress.Parse("198.19.253.1") };
        var alternative=Ready with { Adapters=[Ap,Wan,dynamicTun,Wan with {Id=Other,Address=Tun.Address}] };
        Check(alternative.Tun == Tun.Id, "网段冲突后未识别备用地址");
        Check((Ready with { Adapters=[Ap,Wan,Tun with { Address=IPAddress.Parse("198.19.254.2") }] }).Tun==null,
            "不得接管同网段其他地址");
        var f = new Fixture();
        var service = f.Start();
        service.Restore();
        Check(!service.Pending && f.Reads == 0, "默认关闭时不得探测 ICS");
        var attached = Ready with { Public = [Tun.Id] };
        foreach (var active in new[] { attached, alternative with { Public=[Tun.Id] } })
        {
            f = new() { Saved=Original, State=active };
            service=f.Start();
            Check(service.Pending && f.Reads==0,"重启仅报告待恢复");
            service.Restore();
            service.Restore();
            Check(!service.Pending && f.Writes.SequenceEqual([Wan.Id]),"原版地址、备用地址均可显式恢复且只写一次");
        }

        foreach (var changed in new[]
        {
            attached with { Public = [Other] }, attached with { Private = [Other] },
            attached with { Public = [] }, attached with { HasMappings = true },
            attached with { Adapters = [Ap, Wan, Tun with { Name = "第三方" }] },
            attached with { Adapters = [Ap, Tun] },
            attached with { Public = [Wan.Id, Other] }, attached with { Public = [Ap.Id] },
            attached with { Private = [] }, attached with { Private = [Ap.Id, Other] },
            attached with { Connections = [Ap.Id, Wan.Id] },
            attached with { Adapters = [Wan, Ap with { Description = "Hyper-V" }, Tun] },
            attached with { Adapters = [Wan, Ap, Ap with { Id = Other }, Tun] },
            attached with { Adapters = [Wan, Ap, Tun, Tun with { Id = Other }] },
            attached with { Adapters = [Wan, Ap, Tun with { Name = "ESNetauth-TUN" }] },
            attached with { Adapters = [Wan, Ap, Tun with { Description = "Realtek Ethernet" }] },
            attached with { Adapters = [Wan, Ap, Tun with { Address = IPAddress.Parse("198.18.0.1") }] },
            attached with { Adapters = [Wan, Ap, Tun with { HasGateway = true }] },
            attached with { Adapters = [Wan, Ap, Tun with { PrefixLength = 24 }] }
        })
        {
            f = new() { Saved=Original, State=changed };
            Reject(f.Start().Restore, "不能覆盖第三方状态");
            Check(f.Writes.Count == 0 && f.Pending, "冲突保留恢复记录");
        }

        f = new() { Saved=Original, State=Ready };
        f.Start().Restore();
        Check(!f.Pending && f.Writes.Count == 0, "用户已恢复原共享，清理日志即可");
        foreach (var changed in new[] { attached with { Public = [Other] }, attached with { HasMappings = true } })
        {
            f = new() { Saved=Original, State=attached };
            f.BeforeWrite = () => f.State = changed;
            Reject(f.Start().Restore, "写入前发生手动改动或检测到端口映射");
            Check(f.Pending && f.Writes.Count == 0, "再次检查失败应保持原状");
        }
        f = new() { Saved=Original, State=attached };
        f.BeforeWrite = () => f.Now += TimeSpan.FromMinutes(1);
        Reject(f.Start().Restore, "ICS 写前超时");
        Check(f.Writes.Count==0 && f.Pending,"超时探测不得迟到写入");
        f = new() { Saved=Original, State=attached };
        f.AfterWrite = id =>
        {
            int changedAt = f.Reads + 2;
            f.BeforeRead = n => { if (n == changedAt) f.State = Ready with { Public = [Other] }; };
        };
        Reject(f.Start().Restore, "恢复后只短暂显示原共享源");
        Check(f.Pending && f.Writes.SequenceEqual([Wan.Id]), "恢复不稳定时保留日志，不重复写入");
        f = new() { Saved=Original, State=Ready };
        f.BeforeRead = n => { if (n==4) f.State=attached; };
        f.Start().Restore();
        Check(!f.Pending && f.Writes.SequenceEqual([Wan.Id]),"等待旧版延迟切换，不能在第一次读取后清理日志");

        f = new() { Saved = Original, State = attached, IgnoreWrites=true };
        service = f.Start();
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
        public bool IgnoreWrites;
        public Action? BeforeWrite;
        public Action<int>? BeforeRead;
        public Action<Guid>? AfterWrite;
        public TimeSpan Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
        public HotspotSharing Start() => new(this, this, this, () => Now += TimeSpan.FromMilliseconds(200));

        public bool Pending => Saved != null;
        public SharingBinding Load() => Saved ?? throw new IOException();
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
            Check(Saved == Original && target==Saved.Previous, "仅允许恢复日志中的原共享源");
            Writes.Add(target);
            if (!IgnoreWrites) State = State with { Public = [target] };
            AfterWrite?.Invoke(target);
        }
    }
}
