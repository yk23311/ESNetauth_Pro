using System.Net;
using System.Runtime.InteropServices;
using ESNetauthPro.Gui.Services;
using Adapter = ESNetauthPro.Gui.Services.WindowsHotspotPlatform.Adapter;
using static ESNetauthPro.Gui.Services.HotspotRoute;

// Every operation below uses a fake clock and an in-memory routing table.
internal static class RouteCases
{
    private static readonly Tunnel Target = new(new Guid("cbe77fa7-e92e-4ed0-a185-90276ca9a100"), 27, 7);
    private static readonly Adapter Tun = new(Target.Id, "ESNetauth-Hotspot", "Wintun Userspace Tunnel",
        false, IPAddress.Parse("198.19.254.1"), 30);
    private static readonly Row Internet = new()
    {
        Luid = 34, Index = 4, Destination = Address.V4(0), NextHop = Address.V4(0x0100000a),
        Valid = uint.MaxValue, Preferred = uint.MaxValue, Metric = 10, Protocol = 19
    };

    public static void Run()
    {
        Check(Marshal.SizeOf<Address>() == 28 && Marshal.SizeOf<Row>() == 104 &&
            Marshal.SizeOf<InterfaceRow>() == 168 && Marshal.OffsetOf<Row>(nameof(Row.Valid)) == 76 &&
            Marshal.OffsetOf<InterfaceRow>(nameof(InterfaceRow.Metric)) == 148, "Windows SDK 布局");
        Check(Identify([Tun]) == Target.Id, "只匹配热点专用网卡");
        foreach (var invalid in new[]
        {
            Tun with { Name = "ESNetauth-TUN" }, Tun with { PrefixLength = 24 },
            Tun with { HasGateway = true }, Tun with { Address = IPAddress.Parse("198.19.254.2") },
            Tun with { Description = "Ethernet" }, Tun with { Id = Guid.Empty }
        }) Reject(() => Identify([invalid]), "冒用名称、其他地址或非专用接口");
        Reject(() => Identify([Tun, Tun with { Name = "other" }]), "同地址多个接口");

        var fake = new Table();
        var service = fake.Start();
        service.Dispose();
        Reject(service.Renew, "无租约不能续期");
        Check(fake.Reads == 0 && fake.Writes == 0, "默认关闭不访问路由表");
        service.Acquire();
        var ours = fake.Live!.Value;
        Check(ours.IsDefault && ours.NextHop.IP == 0 && ours.Metric == 9999 && ours.Valid == 25 &&
              ours.Preferred == 25 && ours.Luid == Target.Luid && ours.Index == Target.Index &&
              ours.Protocol == 3 && ours.Immortal == 0 && ours.Publish == 0, "临时 on-link 路由");
        Reject(service.Acquire, "持有租约时不可重复创建");
        service.Renew();
        service.Recheck();
        Check(fake.Updates == 0, "短间隔轮询和后台检查不会写入新租期");
        fake.Seconds = 9;
        fake.Live = ours with { Valid = 16, Preferred = 16, Age = 9 };
        service.Renew();
        Check(fake.Live is { Valid: 25, Preferred: 25 } && fake.Updates == 1, "重新延长有限租约");
        service.Dispose();
        service.Dispose();
        Check(fake.Removes == 1 && fake.Live == null && fake.Writes == 3, "只清理自己的路由一次");

        foreach (var invalid in new[]
        {
            new Table { Uplinks = [] }, new Table { Uplinks = [Internet with { Metric = 9979 }] },
            new Table { Uplinks = [Internet with { Metric = uint.MaxValue }] },
            new Table { Uplinks = [Internet with { Valid = 10 }] }, new Table { HasLink = false },
            new Table { TunMetric = uint.MaxValue }, new Table { Live = ours },
            new Table { Live = ours with { NextHop = Address.V4(12) } }, new Table { NoPermission = true }
        })
        {
            Reject(invalid.Start().Acquire, "无可信更优出口、既有路由或权限不足");
            Check(invalid.Writes == 0, "预检失败不得修改路由");
        }

        fake = new() { CreateConflict = true };
        Reject(fake.Start().Acquire, "创建时出现同键路由");
        Check(fake.Live.HasValue && fake.Updates == 0 && fake.Removes == 0, "创建冲突不接管或删除");

        foreach (var changed in new[]
        {
            new Table { Hijacked = true }, new Table { UpperChanged = true },
            new Table { WrongBestRoute = true }, new Table { GatewayChanged = true }
        })
        {
            Reject(changed.Start().Acquire, "电脑出口变化或专用路由无法选中");
            Check(changed.Removes == 1 && changed.Live == null, "创建后验证不通过立即清理");
        }

        foreach (var foreign in new[]
        {
            ours with { Metric = 5 }, ours with { Publish = 1 }, ours with { Protocol = 19 },
            ours with { NextHop = Address.V4(1) }, ours with { Immortal = 1 },
            ours with { Valid = uint.MaxValue }, ours with { Preferred = 5 },
            ours with { Luid = 32 }, ours with { Origin = 1 }, ours with { Index = 6 }
        })
        {
            fake = new();
            service = fake.Start();
            service.Acquire();
            fake.Live = foreign;
            Reject(service.Renew, "拒绝更新第三方路由");
            service.Dispose();
            Check(fake.Updates == 0 && fake.Removes == 0, "不清理已改变的路由");
        }

        fake = new();
        service = fake.Start();
        service.Acquire();
        fake.Seconds = 26;
        Reject(service.Renew, "休眠超过租期");
        Check(fake.Removes == 0 && fake.Updates == 0, "过期后不接管同键路由");

        fake = new();
        service = fake.Start();
        service.Acquire();
        fake.Uplinks = [];
        Reject(service.Recheck, "失去原有出口时后台监控立即撤销路由");
        Reject(service.Renew, "原有出口失效");
        Check(fake.Updates == 0 && fake.Removes == 1, "唯一剩余出口是热点时立即清理");

        fake = new();
        service = fake.Start();
        service.Acquire();
        fake.Identity = Target with { Id = Guid.Empty };
        service.Dispose();
        Check(fake.Removes == 0, "接口身份变化后不删除路由");
    }

    private static void Check(bool valid, string reason)
    {
        if (!valid) throw new Exception("模拟热点路由检查失败：" + reason);
    }

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("应拒绝路由操作：" + reason);
    }

    private sealed class Table : TimeProvider, ITable
    {
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
        public long Seconds;
        public Tunnel Identity = RouteCases.Target;
        public Row? Live;
        public Row[] Uplinks = [Internet];
        public uint TunMetric = 15;
        public bool HasLink = true;
        public bool NoPermission, CreateConflict, Hijacked, UpperChanged, WrongBestRoute, GatewayChanged;
        public int Reads, Writes, Updates, Removes;
        public HotspotRoute Start() => new(this, this);
        public Tunnel Target() { Reads++; return Identity; }
        public InterfaceRow Interface(ulong luid) => new()
        {
            Family = 2, Luid = luid, Index = luid == Identity.Luid ? Identity.Index : Internet.Index,
            Connected = (byte)(luid == Identity.Luid || HasLink ? 1 : 0),
            Metric = luid == Identity.Luid ? TunMetric : 20
        };
        public Row[] Defaults()
        {
            if (NoPermission) throw new UnauthorizedAccessException();
            if (Live is not { } route) return Uplinks;
            if (GatewayChanged) return [Internet with { NextHop = Address.V4(2) }, route];
            return [.. Uplinks, route];
        }
        public uint BestInterface(uint destination) => Live == null ? Internet.Index :
            Hijacked ? Identity.Index : UpperChanged && destination == 0x017100cb ? 88u : Internet.Index;
        public Row BestRoute(uint index, uint source, uint destination) =>
            !WrongBestRoute && index == Identity.Index && source == 0x01fe13c6 ? Live!.Value : Internet;
        public Row Initialize() => default;
        public Row? Find(Row key) => Live;
        public void Create(Row row)
        {
            Live = row;
            if (CreateConflict) throw new InvalidOperationException("模拟路由已存在。");
            Writes++;
        }
        public void Set(Row row) { Updates++; Writes++; Live = row; }
        public void Delete(Row row) { Removes++; Writes++; Live = null; }
    }
}
