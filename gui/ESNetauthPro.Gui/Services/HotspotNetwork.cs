using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ESNetauthPro.Gui.Services;

public sealed record HotspotNetwork(string Id, string Address, int PrefixLength, string Name)
{
    internal static bool IsValidHost(IPAddress address, int prefixLength)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || prefixLength is < 16 or > 30)
            return false;

        var bytes = address.GetAddressBytes();
        if (bytes[0] != 10 && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
            !(bytes[0] == 192 && bytes[1] == 168))
            return false;

        var hostMask = uint.MaxValue >> prefixLength;
        var host = BinaryPrimitives.ReadUInt32BigEndian(bytes) & hostMask;
        return host != 0 && host != hostMask;
    }
}

public sealed record HotspotSnapshot(HotspotNetwork? Network, bool TunReady, bool TunShared, string Detail)
{
    public string? Upstream { get; init; }
    // An ambiguous or changing adapter is not evidence that the hotspot is off.
    public bool CanStart { get; init; }
}

internal static class HotspotDiagnostics
{
    public static string Describe(HotspotSnapshot snapshot, GatewayState state, GatewayStats? stats, int usable)
    {
        // LastStats can outlive the worker. Show counters only while the worker is active.
        string detail = state.Detail;
        if (state.Enabled && !state.Pending && stats?.Ingress is { } c)
        {
            detail = $"近期活跃设备 {c.Devices} 台 · TCP {c.Tcp} 包 · UDP {c.Udp} 包 · DNS {c.Dns} 包\n" +
                     $"回送 {c.Replies} 包 · 丢弃 {c.Dropped} 包 · 上游直连 {stats.DirectBytes:N0} B · 代理 {stats.ProxyBytes:N0} B";
        }
        return Describe(snapshot, state.Enabled, state.Pending, usable, detail);
    }

    public static string Describe(HotspotSnapshot snapshot, bool active, bool pending, int usable, string detail)
    {
        string network = snapshot.Network is { } ap
            ? $"已识别移动热点 · {ap.Name} · {ap.Address}/{ap.PrefixLength}"
            : snapshot.Detail;
        string state = pending ? "请先恢复原共享源" : active ? "热点共享运行中" :
            snapshot.Network != null ? "Windows 普通热点 · 热点共享未运行" : "热点共享未运行";
        return $"{network}\nWindows 共享源 · {snapshot.Upstream ?? "未确认"}　可用线路 · {usable}\n{state}" +
            (string.IsNullOrEmpty(detail) ? "" : $" · {detail}");
    }
}

public interface IHotspotPlatform
{
    HotspotSnapshot Inspect();
}

public sealed class WindowsHotspotPlatform : IHotspotPlatform
{
    internal const string TunName = "ESNetauth-TUN";
    internal sealed record Adapter(Guid Id, string Name, string Description, bool HasGateway,
        IPAddress Address, int PrefixLength);
    internal sealed record Sharing(Guid[] Public, Guid[] Private);

    public HotspotSnapshot Inspect()
    {
        if (!OperatingSystem.IsWindows())
            return new(null, false, false, "仅支持 Windows 移动热点。");

        try
        {
            var adapters = ReadActiveAddresses().ToArray();
            // No need to activate the sharing manager until a possible hotspot appears.
            return Select(adapters, adapters.Any(IsCandidate) ? ReadSharing() : null);
        }
        catch (NetworkInformationException)
        {
            return new(null, false, false, "网络接口正在变化，等待重新检测。");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static IEnumerable<Adapter> ReadActiveAddresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !Guid.TryParse(nic.Id, out var id))
                continue;
            var properties = nic.GetIPProperties();
            var hasGateway = properties.GatewayAddresses.Any(g =>
                !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
            foreach (var ip in properties.UnicastAddresses)
            {
                if (ip.Address.AddressFamily == AddressFamily.InterNetwork &&
                    ip.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                    yield return new(id, nic.Name, nic.Description, hasGateway, ip.Address, ip.PrefixLength);
            }
        }
    }

    private static bool IsCandidate(Adapter adapter) =>
        IsDownlink(adapter) && HotspotNetwork.IsValidHost(adapter.Address, adapter.PrefixLength);

    private static bool IsDownlink(Adapter adapter)
    {
        // Descriptions come from the driver. Connection names are user-editable.
        var description = adapter.Description.Replace('‑','-')
            .Replace("WiFi Direct","Wi-Fi Direct",StringComparison.OrdinalIgnoreCase);
        return !adapter.HasGateway &&
            (description.Contains("Microsoft Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
             description.Contains("Microsoft Hosted Network", StringComparison.OrdinalIgnoreCase) ||
             description.Contains("Microsoft 托管网络", StringComparison.Ordinal) ||
             description.Contains("Microsoft 託管網路", StringComparison.Ordinal));
    }

    internal static HotspotSnapshot Select(Adapter[] adapters, Sharing? sharing)
    {
        var tunIds = adapters.Where(a => string.Equals(a.Name, TunName, StringComparison.OrdinalIgnoreCase))
                             .Select(a => a.Id).Distinct().ToArray();
        var tunReady = tunIds.Length == 1;
        var candidates = adapters.Where(IsCandidate).ToArray();
        if (candidates.Length == 0)
            return adapters.Any(IsDownlink)
                ? new(null, tunReady, false, "移动热点地址尚未就绪，请稍后重试。")
                : new(null, tunReady, false, "等待 Windows 移动热点开启。") { CanStart = true };

        // Some Windows versions do not expose Mobile Hotspot through legacy ICS.
        // A reported private connection must match. Never treat the shared uplink as the hotspot.
        if (sharing != null)
            candidates = candidates.Where(c => !sharing.Public.Contains(c.Id) &&
                (sharing.Private.Length == 0 || sharing.Private.Contains(c.Id))).ToArray();
        if (candidates.Length != 1)
            return new(null, tunReady, false, "无法唯一确认热点网卡，已暂停热点共享。");

        var selected = candidates[0];
        if (adapters.Any(a => a.Id != selected.Id && Overlaps(selected, a)))
            return new(null, tunReady, false, "热点与其他网卡的网段重叠，已暂停热点共享。");

        var network = new HotspotNetwork(selected.Id.ToString("B"), selected.Address.ToString(),
            selected.PrefixLength, selected.Name);
        var shared = tunReady && sharing is { Public.Length: 1, Private.Length: 1 } &&
                     sharing.Private[0] == selected.Id && sharing.Public[0] == tunIds[0];
        var detail = shared ? "Windows 正在将 TUN 共享给此热点。" :
            sharing is not { Public.Length: 1, Private.Length: 1 } ? "已识别移动热点，Windows 共享来源未确认。" :
            "已识别 Windows 移动热点。";
        return new(network, tunReady, shared, detail)
        {
            Upstream = sharing?.Public is [var source] ? adapters.FirstOrDefault(a => a.Id == source)?.Name : null
        };
    }

    private static bool Overlaps(Adapter left, Adapter right) =>
        Overlaps(left.Address, left.PrefixLength, right.Address, right.PrefixLength);

    internal static bool Overlaps(IPAddress first, int firstPrefix, IPAddress second, int secondPrefix)
    {
        if (second.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var prefix = Math.Min(firstPrefix, secondPrefix);
        var bits = BinaryPrimitives.ReadUInt32BigEndian(first.GetAddressBytes()) ^
                   BinaryPrimitives.ReadUInt32BigEndian(second.GetAddressBytes());
        return prefix == 0 || bits >> (32 - prefix) == 0;
    }

    // Read-only IDispatch properties. Do not enable, disable, or move a Windows sharing binding.
    [SupportedOSPlatform("windows")]
    private static Sharing? ReadSharing()
    {
        object? manager = null, connections = null;
        IEnumerator? enumerator = null;
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.HNetShare");
            if (type == null || (manager = Activator.CreateInstance(type)) == null)
                return null;
            connections = Property(manager, "EnumEveryConnection");
            enumerator = ((IEnumerable)connections).GetEnumerator();
            var upstream = new List<Guid>();
            var downstream = new List<Guid>();
            while (enumerator.MoveNext())
            {
                object? connection = enumerator.Current, config = null, properties = null;
                try
                {
                    config = Property(manager, "INetSharingConfigurationForINetConnection", connection);
                    if (Property(config, "SharingEnabled") is not true)
                        continue;
                    properties = Property(manager, "NetConnectionProps", connection);
                    var id = Guid.Parse((string)Property(properties, "Guid"));
                    switch (Convert.ToInt32(Property(config, "SharingConnectionType")))
                    {
                        case 0: upstream.Add(id); break;
                        case 1: downstream.Add(id); break;
                    }
                }
                finally
                {
                    Release(properties);
                    Release(config);
                    Release(connection);
                }
            }
            return new(upstream.ToArray(), downstream.ToArray());
        }
        catch (Exception)
        {
            // Permission denied, missing ICS or a transient adapter change. Never infer TUN sharing.
            return null;
        }
        finally
        {
            Release(enumerator);
            Release(connections);
            Release(manager);
        }
    }

    internal static object Property(object target, string name, params object?[] args)
        => target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, args)
            ?? throw new COMException();

    [SupportedOSPlatform("windows")]
    internal static void Release(object? value)
    {
        if (value == null || !Marshal.IsComObject(value)) return;
        try { Marshal.ReleaseComObject(value); }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException) { }
    }
}
