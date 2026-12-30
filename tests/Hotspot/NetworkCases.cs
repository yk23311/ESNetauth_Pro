using System.Net;
using ESNetauthPro.Gui.Services;
using Adapter = ESNetauthPro.Gui.Services.WindowsHotspotPlatform.Adapter;
using Sharing = ESNetauthPro.Gui.Services.WindowsHotspotPlatform.Sharing;

internal static class NetworkCases
{
    public static void Run()
    {
        var ap = new Adapter(Guid.NewGuid(), "本地连接* 11", "Microsoft Wi-Fi Direct Virtual Adapter #3",
            false, IPAddress.Parse("192.168.137.1"), 24);
        var wan = new Adapter(Guid.NewGuid(), "以太网", "Realtek Ethernet", true,
            IPAddress.Parse("192.168.1.5"), 24);
        var tun = new Adapter(Guid.NewGuid(), "ESNetauth-TUN", "Wintun", false,
            IPAddress.Parse("198.18.0.1"), 30);
        var second = new Adapter(Guid.NewGuid(), "Local Area Connection* 9", "Microsoft Hosted Network Virtual Adapter",
            false, IPAddress.Parse("172.30.7.65"), 26);
        var shared = new Sharing([tun.Id], [ap.Id]);

        static HotspotSnapshot Inspect(Adapter[] rows, Sharing? sharing = null)
            => WindowsHotspotPlatform.Select(rows, sharing);
        static void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("模拟热点识别失败：" + message);
        }

        Check(Inspect([ap with {Description="Microsoft Wi‑Fi Direct Virtual Adapter #4"},wan],new([wan.Id],[ap.Id])).Network!=null, "Wi‑Fi Direct 驱动的非断行连字符");
        Check(Inspect([ap with {Description="Microsoft Wifi Direct Virtual Adapter #2"},wan],new([wan.Id],[ap.Id])).Network!=null, "WiFi Direct 驱动别名");
        var report=HotspotDiagnostics.Describe(Inspect([ap,wan,tun],new([wan.Id],[ap.Id])),false,false,2,"");
        Check(report.Contains("192.168.137.1") && report.Contains("以太网") && report.Contains("2") && report.Contains("已识别"),"诊断未识别当前 ICS 源和下游");
        Check(HotspotDiagnostics.Describe(Inspect([]),false,false,0,"").Contains("等待"),"无热点不应诊断为已开启");
        var connected = Inspect([ap, wan, tun], new([wan.Id], [ap.Id]));
        const string failure = "准备专用网卡和路由 · 热点专用路由选错接口（预期 58，实际 41）。";
        var paused = new GatewayState(false, false, false, "自动共享已暂停", failure, 0, 0, 0);
        var stats = new GatewayStats(0, 0, 0, [], TunnelAddress: "198.19.253.1",
            RouteDetail: "专用接口 58 · 接口限定校验");
        var pausedReport = HotspotDiagnostics.Describe(connected, paused, stats, 2);
        Check(pausedReport.Contains("自动共享未运行") && pausedReport.Contains(failure) &&
              pausedReport.Contains("以太网") && !pausedReport.Contains(stats.TunnelAddress) &&
              !pausedReport.Contains(stats.RouteDetail), "暂停后应保留失败阶段和两个接口号，不能沿用上次运行数据");
        var active = new GatewayState(true, false, false, "专用网卡已检测到流量", "聚合 2 条线路 · 规则代理", 1, 2, 3);
        var incoming = stats with { Ingress = new(14,12,3,21,1,2), RouteDetail="", TunnelAddress="",
            DirectBytes=789, ProxyBytes=123 };
        var reportNew=HotspotDiagnostics.Describe(connected,active,incoming,2);
        Check(reportNew.Contains("网卡直收") && reportNew.Contains("TCP 14") && reportNew.Contains("UDP 12") &&
            reportNew.Contains("DNS 3") && reportNew.Contains("回送 21") && reportNew.Contains("丢弃 1") &&
            reportNew.Contains("直连 789") && reportNew.Contains("代理 123") && !reportNew.Contains("专用路由"),"直收上下行诊断");
        Check(!HotspotDiagnostics.Describe(connected,paused,incoming,2).Contains("TCP 14"),"失效会话的计数不应残留");
        var runningReport = HotspotDiagnostics.Describe(connected, active, stats, 2);
        Check(runningReport.Contains("自动共享运行中") && runningReport.Contains("专用路由 198.19.253.1/30") &&
              runningReport.Contains(stats.RouteDetail), "运行时应展示真实网段、专用接口和校验方式");
        Check(HotspotDiagnostics.Describe(connected, active, stats with { RouteDetail = "" }, 2)
              .EndsWith("专用路由 198.19.253.1/30"), "兼容未报告选路方式的工作进程");
        var idle = paused with { Detail = "", Status = "自动共享已关闭" };
        Check(HotspotDiagnostics.Describe(connected, idle, stats, 2) == report, "手动关闭后清除上次诊断");
        var pending = paused with { Pending = true, Detail = "原共享源发生变化" };
        var recovery = HotspotDiagnostics.Describe(Inspect([]), pending, stats, 0);
        Check(recovery.Contains("等待") && recovery.Contains("请先恢复原共享源") &&
              recovery.Contains(pending.Detail) && !recovery.Contains(stats.RouteDetail), "恢复提示应优先且不展示过期路由");
        Check(Inspect([]).Network == null, "无活动网卡");
        Check(Inspect([wan, tun], shared) is { Network: null, TunReady: true, TunShared: false },
            "热点已关闭，ICS 记录仍在");
        Check(Inspect([ap, wan]) is { Network.Name: "本地连接* 11", TunReady: false, TunShared: false },
            "无 TUN，ICS 读取失败时保留唯一热点");
        Check(Inspect([ap, tun, wan]) is { Network.Address: "192.168.137.1", TunReady: true, TunShared: false },
            "有 TUN 网卡不代表 Windows 已配置共享");
        Check(Inspect([ap, tun, wan], shared).TunShared, "TUN 与热点的 ICS 角色均匹配");
        Check(!Inspect([ap, tun, wan], new([wan.Id], [ap.Id])).TunShared, "实际共享的是以太网");
        Check(!Inspect([ap, wan], shared).TunShared, "TUN 已断开");
        Check(!Inspect([ap, tun, wan], new([wan.Id, tun.Id], [ap.Id])).TunShared, "上行不唯一");
        Check(!Inspect([ap, tun], new([tun.Id], [])).TunShared, "仅有上行记录");
        Check(Inspect([ap, tun], new([ap.Id], [tun.Id])).Network == null, "禁止对上行网卡监听");
        Check(Inspect([ap, tun], new([tun.Id], [wan.Id])).Network == null, "ICS 指向不同下游");
        Check(Inspect([ap, second]).Network == null, "两个可能的热点");
        Check(Inspect([ap, second, tun], new([tun.Id], [second.Id])) is
            { Network.Address: "172.30.7.65", Network.PrefixLength: 26, TunShared: true }, "按 ICS 匹配动态网段");
        Check(Inspect([ap with { Description = "Microsoft Wi-Fi Direct 虚拟适配器 #2" }]).Network != null,
            "中文驱动描述");
        Check(Inspect([ap with { Description = "Microsoft 托管网络虚拟适配器" }]).Network != null, "旧版托管网络");
        Check(Inspect([ap with { HasGateway = true }]).Network == null, "Wi-Fi Direct 上游");
        Check(Inspect([ap with { Name = ap.Description, Description = wan.Description }]).Network == null,
            "不得根据可改的连接名猜测热点");
        Check(Inspect([ap with { Description = "Hyper-V Virtual Ethernet Adapter" }]).Network == null,
            "同地址的 Hyper-V 网卡");
        Check(Inspect([ap, wan with { PrefixLength = 16 }], shared).Network == null, "宽掩码上游网段重叠");
        Check(Inspect([ap, wan with { Address = IPAddress.Parse("192.168.137.66"), PrefixLength = 28 }])
            .Network == null, "窄掩码上游网段重叠");
        Check(Inspect([ap, ap with { Address = IPAddress.Parse("10.0.9.1") }], shared).Network == null,
            "同一网卡出现多个可用地址");

        foreach (var invalid in new[] { "::1", "127.0.0.1", "169.254.1.1", "100.64.0.1", "172.15.0.1",
            "172.32.0.1", "192.168.137.0", "192.168.137.255", "192.0.2.1" })
            Check(Inspect([ap with { Address = IPAddress.Parse(invalid) }]).Network == null, invalid);
        foreach (var invalid in new[] { 0, 8, 15, 31, 32 })
            Check(Inspect([ap with { PrefixLength = invalid }]).Network == null, $"不安全前缀 /{invalid}");
        Check(HotspotNetwork.IsValidHost(IPAddress.Parse("10.111.0.1"), 16), "私有网段 /16");
        Check(HotspotNetwork.IsValidHost(IPAddress.Parse("172.31.5.2"), 30), "私有网段 /30");
    }
}
