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
        const string alternate = "198.19.253.1";
        var moved = Tun with { Address = IPAddress.Parse(alternate) };
        Check(Identify([moved], alternate) == Target.Id, "识别本次选定的备用网段");
        Reject(() => Identify([Tun], alternate), "禁止误用旧地址");
        Reject(() => Identify([moved]), "专用网卡地址须与本次计划一致");
        foreach (var invalidAddress in new[] { "198.18.254.1", "198.19.0.2", "10.0.0.1", "::1" })
            Reject(() => Identify([Tun with { Address = IPAddress.Parse(invalidAddress) }], invalidAddress),
                "禁止越过预留范围或使用错误的主机偏移");
        foreach (var invalid in new[]
        {
            Tun with { Name = "ESNetauth-TUN" }, Tun with { PrefixLength = 24 },
            Tun with { HasGateway = true }, Tun with { Address = IPAddress.Parse("198.19.254.2") },
            Tun with { Description = "Ethernet" }, Tun with { Id = Guid.Empty }
        }) Reject(() => Identify([invalid]), "冒用名称、其他地址或非专用接口");
        Reject(() => Identify([Tun, Tun with { Name = "other" }]), "同地址多个接口");

        DualTunnel();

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

        fake = new() { Misses = 2 };
        service = fake.Start();
        service.Acquire();
        Check(fake.Delays == 2 && fake.Writes == 1, "等待 Windows 选路就绪只读重查，不重建路由");
        fake.Misses = 1;
        Reject(service.Renew, "已启用后选路失败不能延迟清理");
        Check(fake.Delays == 2 && fake.Removes == 1, "续期失败立即清理");

        fake = new() { Misses = 8 };
        try { fake.Start().Acquire(); throw new Exception("选路超出重试上限"); }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("1168") && ex.Message.Contains("接口 7"), "超时保留系统错误和接口号");
        }
        Check(fake.Delays == 3 && fake.Writes == 2 && fake.Removes == 1, "有界等待后撤销唯一一次创建");

        fake = new() { Misses = 1 };
        fake.OnDelay = () => fake.UpperChanged = true;
        Reject(fake.Start().Acquire, "重试前核对桌面出口");
        Check(fake.Delays == 1 && fake.Removes == 1 && fake.Probes.Count == 1, "出口变化时不再探测");

        fake = new() { Misses = 1 };
        fake.OnDelay = () => fake.Live = ours with { Protocol = 19 };
        Reject(fake.Start().Acquire, "等待期间路由被其他软件接管");
        Check(fake.Delays == 1 && fake.Writes == 1 && fake.Removes == 0, "不触碰重试时出现的其他租约");

        // The routing table retains the lease. A constrained best-path query
        // can describe the on-link destination rather than repeat that row.
        foreach (var view in new Func<Row,uint,Row>[]
        {
            (route, destination) => route with { NextHop = Address.V4(destination) },
            (route, _) => route with { NextHop = default },
            (route, destination) => route with
            {
                Destination = Address.V4(destination), PrefixLength = 32,
                NextHop = Address.V4(destination), Metric = 10014, Protocol = 2, Origin = 1,
                Preferred = 0, Valid = 0, SitePrefixLength = 32
            },
            (route, _) => route with { Metric = 0, Protocol = 0, Publish = 1, Immortal = 1 }
        })
        {
            fake = new() { View = view };
            service = fake.Start();
            service.Acquire();
            service.Recheck();
            fake.Seconds = 9;
            fake.Live = ours with { Valid = 16, Preferred = 16, Age = 9 };
            service.Renew();
            Check(fake.Updates == 1 && fake.Live is { Metric: 9999, Protocol: 3, Valid: 25, Immortal: 0 },
                "选路结果和实际租约分开验证");
            service.Dispose();
            Check(fake.Removes == 1 && fake.Live == null, "只删除实际持有的临时路由");
        }

        fake = new() { ExpectedSource = 0x01fd13c6 };
        service = new(fake, fake, alternate);
        service.Acquire();
        Check(fake.Probes.SetEquals([0x01010101, 0x017100cb]), "备用地址必须核验两段 IPv4 的选路");
        service.Dispose();

        foreach (var invalidView in new Func<Row,uint,Row>[]
        {
            (row, _) => row with { Luid = 33 },
            (row, _) => row with { Index = 8 },
            (row, _) => row with { Loopback = 1 },
            (row, _) => row with { NextHop = Address.V4(0x0100000a) },
            (row, _) => row with { NextHop = new Address { Family = 23 } },
            (row, _) => row with { Destination = Address.V4(0x0200000a), PrefixLength = 32 },
            (row, _) => row with { Destination = Address.V4(0), PrefixLength = 1 },
            (row, _) => row with { Destination = new Address { Family = 23 } }
        })
        {
            fake = new() { View = (row, dst) => dst == 0x01010101 ? invalidView(row, dst) : row };
            Reject(fake.Start().Acquire, "低半段专用网卡选路不正确");
            Check(fake.Removes == 1 && fake.Live == null, "选路失败后清理自己的租约");
        }

        fake = new() { WrongSource = true };
        Reject(fake.Start().Acquire, "专用网卡源地址不正确");
        Check(fake.Removes == 1, "源地址不符后回滚");

        var localSubnet = ours with { Destination = Address.V4(0x00fe13c6), PrefixLength = 30, Protocol = 2 };
        fake = new() { Uplinks = [Internet, localSubnet] };
        service = fake.Start();
        service.Acquire();
        fake.Uplinks = [Internet, localSubnet, ours with { Destination = Address.V4(0x017100cb), PrefixLength = 32 }];
        Reject(service.Recheck, "专用网卡已出现更具体的探测目标路由");
        Check(fake.Removes == 1 && fake.Uplinks.Length == 3, "不干预系统子网路由和第三方主机路由");

        fake = new();
        fake.View = (route, _) => { fake.Live = route with { Metric = 15 }; return route; };
        Reject(fake.Start().Acquire, "选路过程中替换租约");
        Check(fake.Removes == 0 && fake.Updates == 0, "选路结果不能替代对实际表项的所有权验证");

        foreach (var invalid in new[]
        {
            new Table { Uplinks = [] }, new Table { Uplinks = [Internet with { Metric = 9979 }] },
            new Table { Uplinks = [Internet with { Metric = uint.MaxValue }] },
            new Table { Uplinks = [Internet with { Valid = 10 }] }, new Table { HasLink = false },
            new Table { TunMetric = uint.MaxValue }, new Table { TunMetric = 0x80000000 }, new Table { Live = ours },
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

    // Keep the routing lease real in the model. Only Windows' selected
    // path differs for a query with a preferred source on a forwarding TUN.
    internal static Table WithDesktop()
    {
        var pc = Internet with { Index = 41, Luid = 4100, Metric = 0, NextHop = Address.V4(0) };
        return new()
        {
            Identity = Target with { Index = 58, Luid = 5800 },
            Uplinks = [pc, Internet], Desktop = pc, View = (_, _) => pc
        };
    }

    private static void DualTunnel()
    {
        var desktopNic = Tun with { Name = WindowsHotspotPlatform.TunName, Description = "Meta Tunnel" };
        Check(IsDesktopAdapter(desktopNic) && !IsDesktopAdapter(Tun) &&
              !IsDesktopAdapter(desktopNic with { Description = "Intel Ethernet" }) &&
              !IsDesktopAdapter(desktopNic with { Id = Guid.Empty }),
            "仅接受桌面隧道驱动及真实接口名");
        var fake = WithDesktop();
        var service = fake.Start();
        service.Acquire();
        Check(fake.Scoped.SequenceEqual([0x01010101u,0x017100cbu]) &&
              fake.Live is { Index: 58, Metric: 9999 } && fake.Writes == 1 && fake.Removes == 0,
            "桌面 41 与专用 58 共存，必须以同一种接口限定查询验证两段目标");
        Check(service.RouteDetail.Contains("58") && service.RouteDetail.Contains("41") &&
              service.RouteDetail.Contains("接口限定"),"诊断记录专用接口和原电脑 TUN");
        service.Recheck();
        fake.Seconds = 9;
        fake.Live = fake.Live!.Value with { Valid = 16, Preferred = 16 };
        service.Renew();
        Check(fake.Updates == 1 && fake.Delays == 0 && fake.Live is { Index: 58, Valid: 25 },
            "运行期保持专用校验，不重建路由");
        service.Dispose();

        fake = WithDesktop();
        fake.ScopedView = (_, _) => fake.Desktop!.Value;
        try { fake.Start().Acquire(); throw new Exception("不能用桌面 TUN 代替热点出口"); }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("58") && ex.Message.Contains("41") && ex.Message.Contains("电脑 TUN") &&
                ex.Message.Contains("4 次"), "保留冲突原因和次数");
        }
        Check(fake.Delays == 3 && fake.Writes == 2 && fake.Removes == 1 && fake.Live == null,
            "持续错口有界重查，只创建和清理一次");

        fake = WithDesktop();
        fake.ScopedView = (_, _) => fake.Desktop!.Value;
        fake.OnDelay = () => fake.ScopedView = (row, _) => row;
        service = fake.Start();
        service.Acquire();
        Check(fake.Delays == 1 && fake.Writes == 1, "短暂错口后安全恢复");
        fake.ScopedView = (_, _) => fake.Desktop!.Value;
        Reject(service.Recheck,"运行期错口立即回滚");
        Check(fake.Delays == 1 && fake.Removes == 1 && fake.Live == null, "运行期不等待");

        fake = WithDesktop();
        fake.View = (row, dst) => dst == 0x01010101 ? row : fake.Desktop!.Value;
        fake.ScopedView = (row, dst) => dst == 0x01010101 ? fake.Desktop!.Value : row;
        Reject(fake.Start().Acquire, "不能拼接两种方式验证两段目标");
        Check(fake.Live == null && fake.Removes == 1, "分段冲突后撤销");

        fake = WithDesktop();
        fake.ScopedView = (_, _) => fake.Desktop!.Value;
        fake.OnDelay = () => fake.UpperChanged = true;
        Reject(fake.Start().Acquire,"重试前出口发生变化");
        Check(fake.Delays == 1 && fake.Scoped.Count == 1 && fake.Removes == 1, "出口变化立即中止");
        fake = WithDesktop();
        fake.ScopedView = (_, _) => fake.Desktop!.Value;
        fake.OnDelay = () => fake.Live = fake.Live!.Value with { Metric = 12 };
        Reject(fake.Start().Acquire,"重查期间租约被替换");
        Check(fake.Delays == 1 && fake.Writes == 1 && fake.Removes == 0, "重查不得删除外部路由");

        foreach (var corrupt in new Func<Row,Row>[]
        {
            row => row with { Luid = 17 }, row => row with { Index = 99 },
            row => row with { NextHop = Address.V4(0x0100000a) },
            row => row with { Loopback = 1 }, row => row with { PrefixLength = 1 },
        })
        {
            fake = WithDesktop();
            fake.ScopedView = (row, _) => corrupt(row);
            Reject(fake.Start().Acquire, "接口查询须完整核验");
            Check(fake.Delays == 0 && fake.Removes == 1,"无效路由立即撤销");
        }
        fake = WithDesktop();
        fake.WrongScopedSource = true;
        Reject(fake.Start().Acquire,"限定接口选择的源地址必须属于专用网卡");
        Check(fake.Delays == 0 && fake.Removes == 1, "源地址错误不等待");

        fake = WithDesktop();
        fake.View = (_, _) => fake.Desktop!.Value with { Luid = 123 };
        Reject(fake.Start().Acquire, "冒用桌面接口编号");
        Check(fake.Scoped.Count == 0 && fake.Delays == 0, "非桌面冲突不得补查");

        fake = WithDesktop();
        fake.ScopedView = (row, _) => { fake.UpperChanged = true; return row; };
        Reject(fake.Start().Acquire, "查询期间桌面出口变化");
        Check(fake.Removes == 1 && fake.Delays == 0, "退出前再次核对桌面出口");
        fake = WithDesktop();
        fake.WrongSource = true;
        Reject(fake.Start().Acquire,"首选源地址有误不能放宽");
        Check(fake.Scoped.Count == 0 && fake.Delays == 0 && fake.Removes == 1, "源地址冲突立即撤销");

        fake = WithDesktop();
        fake.ScopedView = (_, _) => throw new RouteQueryException(1168, 58);
        fake.OnDelay = () => fake.ScopedView = (row, _) => row;
        service = fake.Start();
        service.Acquire();
        Check(service.RouteDetail.Contains("2 次") && fake.Writes == 1, "接口限定查询暂未就绪后恢复");
        service.Dispose();

        fake = WithDesktop();
        fake.ScopedView = (_, _) => throw new RouteQueryException(87, 58);
        try { fake.Start().Acquire(); throw new Exception("禁止忽略接口限定查询失败"); }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("58") && ex.Message.Contains("41") && ex.Message.Contains("87"),
                "保留原始冲突和补查状态");
        }
        Check(fake.Delays == 0 && fake.Removes == 1, "非暂态错误不等待");

        fake = WithDesktop();
        fake.ScopedView = (_, _) => fake.Desktop!.Value;
        fake.WrongScopedSource = true;
        Reject(fake.Start().Acquire,"补查仍选中电脑 TUN 的源地址和接口");
        Check(fake.Delays == 3 && fake.Live == null && fake.Removes == 1,"多次错误不可放行");
        Console.WriteLine("PASS  Dual TUN 58/41, scoped source, strong lease checks, retry, split routes, renewal and rollback (in memory)");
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

    internal sealed class Table : TimeProvider, ITable
    {
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
        public long Seconds;
        public Tunnel Identity = RouteCases.Target;
        public Row? Live;
        public Row[] Uplinks = [Internet];
        public uint TunMetric = 15;
        public Row? Desktop;
        public List<uint> Scoped = [];
        public Func<Row,uint,Row> ScopedView = (row, _) => row;
        public bool WrongScopedSource;
        public bool IsDesktopTunnel(ulong luid, uint index) =>
            Desktop is { } pc && pc.Luid == luid && pc.Index == index;
        public (Row Route, Address Source) BestRouteForInterface(Tunnel tun, uint destination)
        {
            Check(tun == Identity, "限定查询必须指定专用接口");
            Scoped.Add(destination);
            return (ScopedView(Live!.Value, destination), Address.V4(WrongScopedSource ? 0x0100000a : ExpectedSource));
        }
        public bool HasLink = true;
        public bool NoPermission, CreateConflict, Hijacked, UpperChanged, WrongBestRoute, GatewayChanged;
        public Func<Row,uint,Row> View = (route, _) => route;
        public HashSet<uint> Probes { get; } = [];
        public uint ExpectedSource = 0x01fe13c6;
        public bool WrongSource;
        public int Misses, Delays;
        public Action? OnDelay;
        public void WaitForSelection() { Delays++; OnDelay?.Invoke(); }
        public int Reads, Writes, Updates, Removes;
        public HotspotRoute Start() => new(this, this);
        public Tunnel Target() { Reads++; return Identity; }
        public InterfaceRow Interface(ulong luid) => new()
        {
            Family = 2, Luid = luid, Index = luid == Identity.Luid ? Identity.Index : Desktop is { } pc && pc.Luid == luid ? pc.Index : Internet.Index,
            Connected = (byte)(luid == Identity.Luid || HasLink ? 1 : 0),
            Metric = luid == Identity.Luid ? TunMetric : 20
        };
        public Row[] Routes(Tunnel tun)
        {
            if (NoPermission) throw new UnauthorizedAccessException();
            if (Live is not { } route) return Uplinks;
            if (GatewayChanged) return [Internet with { NextHop = Address.V4(2) }, route];
            return [.. Uplinks, route];
        }
        public uint BestInterface(uint destination) =>
            Live != null && Hijacked ? Identity.Index :
            Live != null && UpperChanged && destination == 0x017100cb ? 88u : Desktop?.Index ?? Internet.Index;
        public (Row Route, Address Source) BestRoute(Tunnel tun, uint source, uint destination)
        {
            Probes.Add(destination);
            if (Misses > 0)
            {
                Misses--;
                throw new RouteQueryException(1168, tun.Index);
            }
            var route = !WrongBestRoute && tun == Identity && source == ExpectedSource
                ? View(Live!.Value, destination) : Internet;
            return (route, Address.V4(WrongSource ? 0x0100000a : ExpectedSource));
        }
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
