using System.Globalization;
using System.Net;
using System.Text.Json;

namespace ESNetauthPro.Gui.Models;

public enum ConnectionFilter { All, Direct, Proxy, Unknown }

public sealed record ConnectionPage(IReadOnlyList<ConnectionRow> Rows, int Index, int PageCount, int Matches);

public sealed record ConnectionRow(string Process, string Target, string Network, string Rule,
    ConnectionFilter Direction, string Route, string Exit, long Upload, long Download)
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
    public string Application => Process.Equals("cloudmusic.exe", StringComparison.OrdinalIgnoreCase) ? "网易云音乐" : Process;
    public bool Direct => Direction == ConnectionFilter.Direct;
    public bool Proxy => Direction == ConnectionFilter.Proxy;
    public string Sent => $"↑ {Bytes(Upload)}";
    public string Received => $"↓ {Bytes(Download)}";

    private static string Bytes(long value)
    {
        double n = value;
        int unit = 0;
        while (n >= 1024 && unit < Units.Length - 1) { n /= 1024; unit++; }
        return $"{n:0.#} {Units[unit]}";
    }

    internal bool Matches(string text) => text.Length == 0 ||
        Application.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Process.Contains(text, StringComparison.OrdinalIgnoreCase) || Target.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Network.Contains(text, StringComparison.OrdinalIgnoreCase) || Rule.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Route.Contains(text, StringComparison.OrdinalIgnoreCase) || Exit.Contains(text, StringComparison.OrdinalIgnoreCase);
}

// Only keep the display projection. The controller snapshot can contain paths,
// authenticated inbound users and private provider labels. Never keep raw JSON.
public sealed class ConnectionSnapshot
{
    private const int PageSize = 10;
    public IReadOnlyList<ConnectionRow> Rows { get; }
    public int DirectCount { get; }
    public int ProxyCount { get; }
    public int UnknownCount => Rows.Count - DirectCount - ProxyCount;

    private ConnectionSnapshot(ConnectionRow[] rows)
    {
        Rows = rows;
        DirectCount = rows.Count(r => r.Direct);
        ProxyCount = rows.Count(r => r.Proxy);
    }

    public ConnectionPage Page(string? search, ConnectionFilter filter, int index)
    {
        string term = search?.Trim() ?? "";
        var matches = Rows.Where(r => (filter == ConnectionFilter.All || filter == r.Direction) && r.Matches(term)).ToArray();
        int pages = Math.Max(1, (matches.Length + PageSize - 1) / PageSize);
        index = Math.Clamp(index, 0, pages - 1);
        return new(matches.Skip(index * PageSize).Take(PageSize).ToArray(), index, pages, matches.Length);
    }

    public static ConnectionSnapshot Parse(string json, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("connections", out var items))
            throw new JsonException();
        // An empty Go slice serializes as null.
        if (items.ValueKind == JsonValueKind.Null) return new([]);
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException();

        var rows = new List<(DateTimeOffset Start, string Id, ConnectionRow Row)>();
        foreach (var item in items.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("metadata", out var meta) ||
                meta.ValueKind != JsonValueKind.Object) continue;
            var (direction, route, exit) = Classify(Chain(item,"chains"), Chain(item,"providerChains"));
            string network = Text(meta,"network").ToLowerInvariant() switch
            {
                "tcp" => "TCP", "udp" => "UDP", _ => "未知协议"
            };
            DateTimeOffset start = default;
            if (item.TryGetProperty("start", out var stamp) && stamp.ValueKind == JsonValueKind.String)
                stamp.TryGetDateTimeOffset(out start);
            rows.Add((start, Text(item,"id"), new ConnectionRow(
                ApplicationName(meta), Destination(meta), network, RuleName(item), direction, route, exit,
                Bytes(item,"upload"), Bytes(item,"download"))));
        }

        // The kernel iterates a map. A stable order keeps rows from moving between
        // refreshes when the underlying active connections have not changed.
        return new(rows.OrderByDescending(x => x.Start).ThenBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.Row).ToArray());
    }

    private static string Text(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Bytes(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
        ? Math.Max(0, n) : 0;

    private static string ApplicationName(JsonElement meta)
    {
        string name = Text(meta,"process").Trim();
        if (name.Length == 0) name = Text(meta,"processPath").Trim();
        name = name[(Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\')) + 1)..];
        return name.Length is > 0 and <= 255 && !name.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == UnicodeCategory.Format || c is '?' or '#' or ':' or '@' or '=')
            ? name : "未识别进程";
    }

    private static bool Domain(string value) => value.Length is > 0 and <= 254 &&
        value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_');

    private static string Destination(JsonElement meta)
    {
        var host = Text(meta,"host");
        if (!Domain(host)) host = Text(meta,"sniffHost");
        if (!Domain(host))
        {
            if (!IPAddress.TryParse(Text(meta,"destinationIP"), out var ip)) return "未知目标";
            host = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
        }
        if (meta.TryGetProperty("destinationPort", out var port) &&
            port.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
            ushort.TryParse(port.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number > 0)
            return $"{host}:{number}";
        return host;
    }

    private static string RuleName(JsonElement item)
    {
        string rule = Text(item,"rule");
        if (rule.Length is 0 or > 48 || !rule.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return "未识别规则";
        var payload = Text(item,"rulePayload");
        return (rule is "GeoSite" or "GeoIP" or "Domain" or "DomainSuffix") && Domain(payload)
            ? $"{rule} · {payload}" : rule;
    }

    private static string[] Chain(JsonElement item, string key) =>
        item.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.Array
            ? val.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];

    private static (ConnectionFilter, string, string) Classify(string[] chain, string[] providers)
    {
        // Keep proxy precedence aligned with src/mihomo_dll/stats/route.go.
        // A node's outbound socket can itself use an aggregation group.
        if (providers.Any(p => p is "sub" or "sub-delay-eth" or "sub-delay-wifi" or "nodes") ||
            chain.Any(c => c is "proxy-select" or "proxy-auto" or "delay-eth" or "delay-wifi" or "selected"))
            return (ConnectionFilter.Proxy, "代理", chain.Contains("proxy-auto") ? "自动选优" : "代理节点");

        string? nic = null;
        if (chain.Any(c => c == "wifi-direct" || c.StartsWith("na-w-", StringComparison.Ordinal))) nic = "Wi-Fi";
        else if (chain.Any(c => c == "eth-direct" || c.StartsWith("na-e-", StringComparison.Ordinal))) nic = "以太网";
        if (chain.Contains("dual-direct")) return (ConnectionFilter.Direct, "聚合直连", nic ?? "聚合线路");
        if (chain.Contains("na-windows-direct")) return (ConnectionFilter.Direct, "直连", nic ?? "系统服务");
        if (chain.Any(c => c is "main-direct" or "na-primary-direct"))
            return (ConnectionFilter.Direct, "直连", "主网卡");
        if (providers.Contains("na-links") || chain.Any(c => c is "eth-direct" or "wifi-direct" or "DIRECT"))
            return (ConnectionFilter.Direct, "直连", nic ?? "本机出口");
        return (ConnectionFilter.Unknown, "未识别", "无出口信息");
    }
}
