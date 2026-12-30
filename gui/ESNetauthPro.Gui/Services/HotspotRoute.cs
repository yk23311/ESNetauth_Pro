using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using Adapter = ESNetauthPro.Gui.Services.WindowsHotspotPlatform.Adapter;

namespace ESNetauthPro.Gui.Services;

// The gateway worker serializes create, renewal and teardown. Never adopt an
// existing route, even one that looks exactly like a previous process's lease.
internal sealed class HotspotRoute : IDisposable
{
    private const uint Lifetime = 25, RouteMetric = 9999, NetMgmt = 3;
    private const ushort Inet = 2;
    // Route lookups only. No packets leave the host. Sample both halves of IPv4
    // since a desktop tunnel can install two more-specific /1 routes.
    private const uint Low = 0x01010101, High = 0x017100CB; // 1.1.1.1, 203.0.113.1 in network order.
    private readonly uint _local;
    private readonly ITable _table;
    private readonly TimeProvider _clock;
    private Lease? _lease;
    private int _startupAttempts;
    internal string RouteDetail { get; private set; } = "";

    internal readonly record struct Tunnel(Guid Id, ulong Luid, uint Index);
    private sealed record Lease(Tunnel Tun, long Written);
    private readonly record struct Exit(ulong Luid, uint Index, uint Gateway, ulong Cost);
    private readonly record struct Selection(Exit Default, uint Lower, uint Upper);

    public HotspotRoute(string address = GatewayPlan.Address)
        : this(new WindowsTable(address), TimeProvider.System, address) { }
    internal HotspotRoute(ITable table, TimeProvider clock, string address = GatewayPlan.Address)
    {
        (_table, _clock) = (table, clock);
        _local = BinaryPrimitives.ReadUInt32LittleEndian(LocalAddress(address).GetAddressBytes());
    }

    private static IPAddress LocalAddress(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) ||
            ip.GetAddressBytes() is not [198, 19, _, var host] || host % 4 != 1)
            throw new InvalidOperationException("热点专用地址必须是预留网段内 /30 子网的首个可用地址。");
        return ip;
    }

    public void Acquire()
    {
        if (_lease != null) throw new InvalidOperationException("已持有热点路由，不能重复创建。");
        _startupAttempts = 0;
        RouteDetail = "";
        Write(renew: false);
    }

    public void Renew()
    {
        if (_lease == null) throw new InvalidOperationException("没有可续期的热点路由。");
        Write(renew: true);
    }

    public void Recheck()
    {
        if (_lease!=null) Write(renew:true,verifyOnly:true);
    }

    private void Write(bool renew,bool verifyOnly=false)
    {
        try
        {
            var tun = _table.Target();
            if (tun.Id == Guid.Empty || tun.Luid == 0 || tun.Index == 0 || (_lease != null && _lease.Tun != tun))
                throw new InvalidOperationException("热点专用网卡标识已变化。");
            var before = Inspect(tun, renew);
            if (renew) Verify(tun, before);
            if (verifyOnly || (renew && _lease is { } active && _clock.GetElapsedTime(active.Written).TotalSeconds < 8))
                return;
            var row = _table.Initialize();
            row.Luid = tun.Luid;
            row.Index = tun.Index;
            row.Destination = row.NextHop = Address.V4(0);
            row.PrefixLength = row.SitePrefixLength = 0;
            row.Valid = row.Preferred = Lifetime;
            row.Metric = RouteMetric;
            row.Protocol = NetMgmt;
            row.Loopback = row.Auto = row.Publish = row.Immortal = 0;

            // NETIO has no conditional update/delete. Re-read the exact key
            // immediately before a mutation, never retry create as an update.
            if (renew && !Owned(_table.Find(row)))
                throw new InvalidOperationException("热点路由已过期或被更改，已停止续期。");
            long written = _clock.GetTimestamp();
            if (renew) _table.Set(row);
            else _table.Create(row);
            _lease = new(tun, written);

            // The new table row may be visible before route selection is ready.
            // Only retry read-only lookups during initial setup, before ICS.
            for (int attempt = 1; ; attempt++)
            {
                if (_table.Target() != tun || Inspect(tun, true) != before)
                    throw new InvalidOperationException("电脑出口或专用网卡发生变化，已停止热点路由。");
                if (!renew) _startupAttempts = attempt;
                try { Verify(tun, before); break; }
                catch (InvalidOperationException error) when (!renew &&
                    (error is DesktopConflict or RouteQueryException { Transient: true }))
                {
                    if (attempt >= 4)
                        throw new InvalidOperationException($"启动校验 {attempt} 次仍未通过。{error.Message}", error);
                    _table.WaitForSelection();
                }
            }
        }
        catch (Exception ex)
        {
            try { Dispose(); }
            catch (Exception cleanup)
            {
                throw new InvalidOperationException("热点路由操作失败，无法确认清理结果，已停止续期。",
                    new AggregateException(ex, cleanup));
            }
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException("无法核对 Windows 路由，请检查热点网卡和管理员权限。", ex);
        }
    }

    private Selection Inspect(Tunnel tun, bool expectLease)
    {
        var target = _table.Interface(tun.Luid);
        if (!target.Usable(tun.Luid, tun.Index))
            throw new InvalidOperationException("热点网卡不可用或无法确认跃点数。");

        bool found = false;
        Exit? best = null;
        foreach (var row in _table.Routes(tun))
        {
            if (row.PrefixLength != 0)
            {
                // An actual more-specific route can shadow the lease even
                // when the constrained query resolves to the same interface.
                if ((row.Luid == tun.Luid || row.Index == tun.Index) &&
                    (row.PrefixLength > 32 || row.Destination.Family != Inet ||
                     row.Covers(Low) || row.Covers(High)))
                    throw new InvalidOperationException("专用网卡存在覆盖热点出口的其他路由，未更改该路由。");
                continue;
            }
            if (!row.IsDefault || row.Index == 0 || row.Luid == 0)
                throw new InvalidOperationException("Windows 默认路由信息不完整。");
            if (row.Luid == tun.Luid || row.Index == tun.Index)
            {
                if (!expectLease || found || !Owned(row))
                    throw new InvalidOperationException("热点网卡已有其他默认路由或租约已变化，未覆盖现有设置。");
                found = true;
                continue;
            }

            var nic = _table.Interface(row.Luid);
            if (!nic.Usable(row.Luid, row.Index) || row.Loopback != 0 ||
                row.Valid <= Lifetime || row.Preferred <= Lifetime) continue;
            var cost = (ulong)row.Metric + nic.Metric;
            // Even if Windows lowers the tunnel interface metric to zero,
            // the desktop must still have a strictly cheaper default.
            if (cost < RouteMetric && (best == null || cost < best.Value.Cost))
                best = new(row.Luid, row.Index, row.NextHop.IP, cost);
        }
        if (best == null)
            throw new InvalidOperationException("没有可确认的更优 IPv4 默认出口，不能启用热点路由。");
        if (expectLease && !found)
            throw new InvalidOperationException("热点临时路由已失效。");

        uint lower = _table.BestInterface(Low), upper = _table.BestInterface(High);
        if (lower == 0 || upper == 0 || lower == tun.Index || upper == tun.Index)
            throw new InvalidOperationException("不能确认电脑仍使用原有网络出口。");
        return new(best.Value, lower, upper);
    }

    private sealed class DesktopConflict(uint expected, uint actual) : InvalidOperationException(
        $"热点专用路由选错接口（预期 {expected}，实际 {actual}）。当前选中了电脑 TUN，无法确认独立出口。")
    {
        public uint Actual { get; } = actual;
    }

    private void Verify(Tunnel tun, Selection before)
    {
        string method;
        try
        {
            VerifyPair(tun, before, scoped: false);
            method = "源地址校验";
        }
        catch (DesktopConflict conflict)
        {
            // On a forwarding TUN a preferred source can be returned alongside
            // the desktop route. Ask Windows to select its own source for the
            // dedicated LUID. Never accept the conflicting route or combine
            // partial results from different query modes.
            CheckUnchanged(tun, before);
            try { VerifyPair(tun, before, scoped: true); }
            catch (RouteQueryException error)
            {
                throw new RouteQueryException(error.Status, tun.Index, conflict.Message);
            }
            method = $"接口限定校验 · 电脑 TUN {conflict.Actual}";
        }
        CheckUnchanged(tun, before);
        RouteDetail = $"专用接口 {tun.Index} · {method}" +
            (_startupAttempts > 1 ? $" · 启动校验 {_startupAttempts} 次" : "");
    }

    private void CheckUnchanged(Tunnel tun, Selection before)
    {
        if (_table.Target() != tun || !Owned(_table.Find(LeaseKey(tun))) || Inspect(tun, true) != before)
            throw new InvalidOperationException("校验期间电脑出口、热点网卡或路由租约已变化。");
    }

    private void VerifyPair(Tunnel tun, Selection before, bool scoped)
    {
        VerifyPath(tun, before.Lower, Low, scoped);
        VerifyPath(tun, before.Upper, High, scoped);
    }

    internal sealed class RouteQueryException(uint status, uint index, string context = "") : InvalidOperationException(
        $"{context}热点专用网卡选路查询失败（Windows 错误 {status}，接口 {index}），请检查网卡状态后重试。")
    {
        internal uint Status { get; } = status;
        // ERROR_NOT_READY, ERROR_NOT_FOUND, ERROR_NO_MATCH, ERROR_NETWORK_UNREACHABLE.
        internal bool Transient { get; } = status is 21 or 1168 or 1169 or 1231;
    }

    // GetBestRoute2 answers a forwarding question. Its on-link next hop
    // can be unspecified or resolved to the queried destination. Its cost
    // and flags must never be used to establish ownership or mutate a row.
    private void VerifyPath(Tunnel tun, uint desktop, uint destination, bool scoped)
    {
        var (route, selected) = scoped ? _table.BestRouteForInterface(tun, destination)
                                        : _table.BestRoute(tun, _local, destination);
        bool sourceMatches = selected.Family == Inet && selected.Port == 0 && selected.IP == _local;
        // Restrict the second query and retries to a positively identified
        // desktop TUN on the original path. An arbitrary wrong NIC is fatal.
        if ((sourceMatches || scoped) && route.Index == desktop && route.Index != tun.Index &&
            route.Luid != 0 && route.Luid != tun.Luid && route.Loopback == 0 &&
            _table.IsDesktopTunnel(route.Luid, route.Index))
            throw new DesktopConflict(tun.Index, route.Index);
        if (!sourceMatches)
            throw new InvalidOperationException($"热点专用接口 {tun.Index} 选中了其他源地址，请检查网段冲突。");
        if (route.Luid != tun.Luid || route.Index != tun.Index || route.Loopback != 0)
            throw new InvalidOperationException($"热点专用路由选错接口（预期 {tun.Index}，实际 {route.Index}）。");

        var prefix = route.Destination;
        bool matchesTarget = (prefix.IP == 0 && route.PrefixLength == 0) ||
                             (prefix.IP == destination && route.PrefixLength is 0 or 32);
        if (prefix.Family != Inet || prefix.Port != 0 || !matchesTarget)
            throw new InvalidOperationException($"热点专用路由的目标前缀不匹配（/{route.PrefixLength}）。");
        var hop = route.NextHop;
        bool onLink = (hop.Family is 0 or Inet && hop.IP == 0) ||
                      (hop.Family == Inet && hop.IP == destination);
        if (!onLink || hop.Port != 0)
            throw new InvalidOperationException("热点专用路由指向了其他网关，已取消启用。");
    }

    private static Row LeaseKey(Tunnel tun) => new()
    {
        Luid = tun.Luid, Index = tun.Index, Destination = Address.V4(0), NextHop = Address.V4(0)
    };

    private static bool MatchesLease(Row row, Tunnel tun) =>
        row.Luid == tun.Luid && row.Index == tun.Index && row.IsDefault && row.NextHop.IP == 0 &&
        row.Metric == RouteMetric && row.Protocol == NetMgmt && row.Origin == 0 && row.SitePrefixLength == 0 &&
        row.Loopback == 0 && row.Auto == 0 && row.Publish == 0 && row.Immortal == 0;

    private bool Owned(Row? candidate)
    {
        if (_lease is not { } lease || candidate is not { } row || !MatchesLease(row, lease.Tun) ||
            row.Valid is 0 or > Lifetime || row.Preferred != row.Valid) return false;
        // A suspended worker must never pick up a replacement after its lease
        // expired. Allow for Windows rounding the remaining time to seconds.
        double elapsed = _clock.GetElapsedTime(lease.Written).TotalSeconds;
        return elapsed >= 0 && elapsed < Lifetime && Math.Abs(Lifetime - elapsed - row.Valid) <= 2;
    }

    public void Dispose()
    {
        if (_lease is not { } lease) return;
        try
        {
            var key = LeaseKey(lease.Tun);
            if (_clock.GetElapsedTime(lease.Written).TotalSeconds < Lifetime &&
                _table.Find(key) is { } current && Owned(current) && _table.Target() == lease.Tun &&
                _table.Find(key) is { } verified && Owned(verified))
                _table.Delete(verified);
            _lease = null;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法清理热点临时路由，已停止续期，请等待租约失效。", ex);
        }
    }

    internal interface ITable
    {
        Tunnel Target();
        InterfaceRow Interface(ulong luid);
        Row[] Routes(Tunnel tun);
        uint BestInterface(uint destination);
        (Row Route, Address Source) BestRoute(Tunnel tun, uint source, uint destination);
        (Row Route, Address Source) BestRouteForInterface(Tunnel tun, uint destination);
        bool IsDesktopTunnel(ulong luid, uint index);
        void WaitForSelection();
        Row Initialize();
        Row? Find(Row key);
        void Create(Row row);
        void Set(Row row);
        void Delete(Row row);
    }

    // Windows SDK 10.0.26100 shared/netioapi.h and shared/ws2ipdef.h.
    // SOCKADDR_INET includes its larger IPv6 union member even on IPv4 calls.
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    internal struct Address
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(2)] public ushort Port;
        [FieldOffset(4)] public uint IP;
        public static Address V4(uint ip) => new() { Family = Inet, IP = ip };
    }

    // MIB_IPFORWARD_ROW2. IP_ADDRESS_PREFIX is a 28-byte address, a byte
    // prefix length, then three bytes of padding. BOOLEAN is one byte.
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    internal struct Row
    {
        [FieldOffset(0)] public ulong Luid;
        [FieldOffset(8)] public uint Index;
        [FieldOffset(12)] public Address Destination;
        [FieldOffset(40)] public byte PrefixLength;
        [FieldOffset(44)] public Address NextHop;
        [FieldOffset(72)] public byte SitePrefixLength;
        [FieldOffset(76)] public uint Valid;
        [FieldOffset(80)] public uint Preferred;
        [FieldOffset(84)] public uint Metric;
        [FieldOffset(88)] public uint Protocol;
        [FieldOffset(92)] public byte Loopback;
        [FieldOffset(93)] public byte Auto;
        [FieldOffset(94)] public byte Publish;
        [FieldOffset(95)] public byte Immortal;
        [FieldOffset(96)] public uint Age;
        [FieldOffset(100)] public uint Origin;
        public readonly bool IsDefault => PrefixLength == 0 && Destination.Family == Inet &&
            Destination.IP == 0 && Destination.Port == 0 && NextHop.Family == Inet && NextHop.Port == 0;
        public readonly bool Covers(uint ip)
        {
            uint mask = uint.MaxValue << (32 - PrefixLength);
            return (BinaryPrimitives.ReverseEndianness(Destination.IP ^ ip) & mask) == 0;
        }
    }

    // MIB_IPINTERFACE_ROW, read-only projection including ZoneIndices[16] padding.
    [StructLayout(LayoutKind.Explicit, Size = 168)]
    internal struct InterfaceRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(8)] public ulong Luid;
        [FieldOffset(16)] public uint Index;
        [FieldOffset(148)] public uint Metric;
        [FieldOffset(156)] public byte Connected;
        [FieldOffset(166)] public byte DisableDefaultRoutes;
        public readonly bool Usable(ulong luid, uint index) => Family == Inet && Luid == luid && Index == index &&
            Connected == 1 && DisableDefaultRoutes == 0 && Metric <= int.MaxValue; // NL_MAX_METRIC_COMPONENT
    }

    private static bool TunnelDriver(Adapter nic) =>
        new[] { "Wintun", "sing-tun", "mihomo", "Clash", "Meta Tunnel" }
            .Any(s => nic.Description.Contains(s, StringComparison.OrdinalIgnoreCase));

    internal static bool IsDesktopAdapter(Adapter nic) =>
        nic.Id != Guid.Empty && nic.Name.Equals(WindowsHotspotPlatform.TunName, StringComparison.OrdinalIgnoreCase) &&
        TunnelDriver(nic);

    internal static Guid Identify(IEnumerable<Adapter> adapters, string address = GatewayPlan.Address)
    {
        var local = LocalAddress(address);
        var matches = adapters.Where(a => a.Name.Equals(GatewayPlan.Device, StringComparison.OrdinalIgnoreCase) ||
            a.Address.Equals(local)).ToArray();
        if (matches is not [var tun] || tun.Id == Guid.Empty || tun.HasGateway || tun.PrefixLength != 30 ||
            !tun.Name.Equals(GatewayPlan.Device, StringComparison.OrdinalIgnoreCase) ||
            !tun.Address.Equals(local) ||
            !TunnelDriver(tun))
            throw new InvalidOperationException("无法唯一确认热点专用 TUN 网卡及其 IPv4 地址。");
        return tun.Id;
    }

    private sealed class WindowsTable(string address) : ITable
    {
        public Tunnel Target()
        {
            if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("热点路由仅支持 Windows。");
            var id = Identify(WindowsHotspotPlatform.ReadActiveAddresses(), address);
            Check(ConvertInterfaceGuidToLuid(in id, out var luid));
            return new(id, luid, Interface(luid).Index);
        }

        public InterfaceRow Interface(ulong luid)
        {
            var row = new InterfaceRow { Family = Inet, Luid = luid };
            Check(GetIpInterfaceEntry(ref row));
            return row;
        }

        public Row[] Routes(Tunnel tun)
        {
            Check(GetIpForwardTable2(Inet, out var table));
            if (table == 0) throw new InvalidOperationException("无法读取 Windows 路由表。");
            try
            {
                int count = Marshal.ReadInt32(table);
                if (count is < 0 or > 1_000_000) throw new InvalidOperationException("Windows 路由表大小异常。");
                var rows = new List<Row>();
                // MIB_IPFORWARD_TABLE2 starts with ULONG NumEntries followed by
                // four bytes of alignment padding before the first NET_LUID.
                int size = Marshal.SizeOf<Row>();
                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<Row>(table + 8 + i * size);
                    if (row.PrefixLength == 0 || row.Luid == tun.Luid || row.Index == tun.Index) rows.Add(row);
                }
                return rows.ToArray();
            }
            finally { FreeMibTable(table); }
        }

        public uint BestInterface(uint destination)
        {
            Check(GetBestInterface(destination, out var index));
            return index;
        }

        public (Row Route, Address Source) BestRoute(Tunnel tun, uint source, uint destination)
        {
            var src = Address.V4(source);
            var dst = Address.V4(destination);
            var luid = tun.Luid;
            uint status = GetBestRoute2(in luid, tun.Index, in src, in dst, 0, out var row, out var selected);
            if (status != 0) throw new RouteQueryException(status, tun.Index);
            return (row, selected);
        }

        public bool IsDesktopTunnel(ulong luid, uint index)
        {
            if (!OperatingSystem.IsWindows()) return false;
            var ids = WindowsHotspotPlatform.ReadActiveAddresses().Where(IsDesktopAdapter)
                .Select(n => n.Id).Distinct().ToArray();
            if (ids is not [var id] || ConvertInterfaceGuidToLuid(in id, out var desktop) != 0 ||
                desktop != luid) return false;
            var row = Interface(luid);
            return row.Family == Inet && row.Luid == luid && row.Index == index && row.Connected == 1;
        }

        public (Row Route, Address Source) BestRouteForInterface(Tunnel tun, uint destination)
        {
            var luid = tun.Luid;
            var dst = Address.V4(destination);
            // Pass a true NULL for the optional source, not an INADDR_ANY sockaddr.
            uint status = GetBestRouteByLuid(in luid, 0, nint.Zero, in dst, 0, out var row, out var selected);
            if (status != 0) throw new RouteQueryException(status, tun.Index);
            return (row, selected);
        }

        public void WaitForSelection() => Thread.Sleep(200);

        public Row Initialize() { InitializeIpForwardEntry(out var row); return row; }
        public Row? Find(Row key)
        {
            uint status = GetIpForwardEntry2(ref key);
            if (status == 1168) return null; // ERROR_NOT_FOUND
            Check(status);
            return key;
        }
        public void Create(Row row) => Check(CreateIpForwardEntry2(in row));
        public void Set(Row row) => Check(SetIpForwardEntry2(in row));
        public void Delete(Row row) => Check(DeleteIpForwardEntry2(in row));

        private static void Check(uint status)
        {
            if (status != 0) throw new InvalidOperationException($"Windows 路由操作失败（错误 {status}），请检查管理员权限与网卡状态。");
        }

        private const string Api = "iphlpapi.dll";
        [DllImport(Api)] private static extern uint ConvertInterfaceGuidToLuid(in Guid id, out ulong luid);
        [DllImport(Api)] private static extern uint GetIpInterfaceEntry(ref InterfaceRow row);
        [DllImport(Api)] private static extern uint GetIpForwardTable2(ushort family, out nint table);
        [DllImport(Api)] private static extern void FreeMibTable(nint memory);
        [DllImport(Api)] private static extern uint GetBestInterface(uint destination, out uint index);
        [DllImport(Api)] private static extern uint GetBestRoute2(in ulong luid, uint index, in Address source,
            in Address destination, uint options, out Row route, out Address bestSource);
        [DllImport(Api, EntryPoint = "GetBestRoute2", ExactSpelling = true)]
        private static extern uint GetBestRouteByLuid(in ulong luid, uint index, nint source,
            in Address destination, uint options, out Row route, out Address bestSource);
        [DllImport(Api)] private static extern void InitializeIpForwardEntry(out Row row);
        [DllImport(Api)] private static extern uint GetIpForwardEntry2(ref Row row);
        [DllImport(Api)] private static extern uint CreateIpForwardEntry2(in Row row);
        [DllImport(Api)] private static extern uint SetIpForwardEntry2(in Row row);
        [DllImport(Api)] private static extern uint DeleteIpForwardEntry2(in Row row);
    }
}
