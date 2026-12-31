using System.Text.Json.Serialization;

namespace ESNetauthPro.Gui.Models;

public sealed class LinksSnapshot
{
    [JsonPropertyName("revision")] public int Revision { get; init; }
    [JsonPropertyName("pending")] public bool Pending { get; init; }
    [JsonPropertyName("primary_id")] public string PrimaryId { get; init; } = "";
    [JsonPropertyName("show_virtual")] public bool ShowVirtual { get; init; }
    [JsonPropertyName("weight_mode")] public string WeightMode { get; init; } = "auto";
    [JsonPropertyName("error")] public string Error { get; init; } = "";
    [JsonPropertyName("links")] public List<LinkDto> Links { get; init; } = [];

    public IEnumerable<LinkDto> Visible => Links.Where(x => x.Physical || ShowVirtual);
}

public sealed record LinkDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("physical")] public bool Physical { get; init; }
    [JsonPropertyName("present")] public bool Present { get; init; }
    [JsonPropertyName("up")] public bool Up { get; init; }
    [JsonPropertyName("ipv4")] public string Ipv4 { get; init; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("mode")] public string Mode { get; init; } = "auto";
    [JsonPropertyName("account_id")] public string AccountId { get; init; } = "";
    [JsonPropertyName("auth")] public string Auth { get; init; } = "windows";
    [JsonPropertyName("aggregate")] public bool Aggregate { get; init; }
    [JsonPropertyName("weight")] public int Weight { get; init; } = 1;
    [JsonPropertyName("effective_weight")] public int EffectiveWeight { get; init; }
    [JsonPropertyName("speed_mbps")] public long SpeedMbps { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "";
    [JsonPropertyName("online")] public bool Online { get; init; }
    [JsonPropertyName("no_auth")] public bool NoAuth { get; init; }
    [JsonPropertyName("busy")] public bool Busy { get; init; }
    [JsonPropertyName("error")] public string Error { get; init; } = "";

    [JsonPropertyName("expiry_remaining")] public int ExpiryRemaining { get; init; }
    [JsonPropertyName("expiry_auto_auth")] public bool ExpiryAutoAuth { get; init; }
    [JsonPropertyName("expiry_paused")] public bool ExpiryPaused { get; init; }

    public bool WaitingExpiry => State == "waiting_expiry";
    public bool IsOpen => !WaitingExpiry && (NoAuth || State == "open");
    public bool IsActive => Present && Up && Enabled && !WaitingExpiry && State is not ("down" or "error" or "conflict" or "stopping" or "disabled") &&
                            (Online || State is "open" or "online");
    public bool CanAuthenticate => Mode != "direct" && !IsOpen && AccountId.Length > 0;
    public string Label => string.IsNullOrWhiteSpace(Name) ? Id : Name;
    public string Client => Auth == "mobile" ? "安卓端" : "Windows 端";
    public string StateText => State switch
    {
        "stopping" => "正在注销",
        "conflict" => "账号冲突",
        "error" => "连接异常",
        _ when !Present => "网卡已移除",
        _ when !Enabled || State == "disabled" => "未启用",
        _ when !Up || State == "down" => "未连接",
        "waiting_expiry" => "等待到期",
        "probing" => "正在探测",
        "open" => "无需认证",
        "auth_required" => "需要认证",
        "authenticating" => "正在认证",
        "retry" => "等待重试",
        _ when IsActive => IsOpen ? "无需认证" : "已认证",
        _ => "待连接"
    };

    // This timer is only a display estimate. A new host snapshot must confirm expiry.
    public string ExpiryMessage(long elapsedSeconds)
    {
        if (!WaitingExpiry) return "";
        long left = Math.Clamp(ExpiryRemaining, 0, 1800) - Math.Max(0, elapsedSeconds);
        if (left <= 0) return "正在核对旧会话状态…";
        string reason = string.IsNullOrWhiteSpace(Error) ? "" : $"{Error} · ";
        string action = ExpiryPaused ? "已暂停重连" : ExpiryAutoAuth ? "将自动尝试认证" : "请手动连接";
        return $"{reason}旧会话 {left / 60:00}:{left % 60:00} 后到期，{action}";
    }
}

// Distinguish an omitted property from explicit false, zero or an empty account binding.
public sealed class LinkPatch
{
    [JsonPropertyName("revision")] public required int Revision { get; init; }
    [JsonPropertyName("primary_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PrimaryId { get; init; }
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; init; }
    [JsonPropertyName("show_virtual"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ShowVirtual { get; init; }
    [JsonPropertyName("weight_mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? WeightMode { get; init; }
    [JsonPropertyName("enabled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Enabled { get; init; }
    [JsonPropertyName("mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Mode { get; init; }
    [JsonPropertyName("account_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AccountId { get; init; }
    [JsonPropertyName("auth"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Auth { get; init; }
    [JsonPropertyName("aggregate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Aggregate { get; init; }
    [JsonPropertyName("weight"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Weight { get; init; }
}

public static class LinkPresentation
{
    public static string Mask(string? name) => string.IsNullOrWhiteSpace(name) ? "未配置" :
        name.Length > 7 ? name[..3] + "****" + name[^4..] :
        name.Length > 2 ? name[..1] + "****" + name[^1..] : "****";

    public static AccountConfigDto? Resolve(ConfigV2ResponseDto? config, string id)
    {
        if (id == "@default") id = config?.SelectedAccountId ?? "";
        return id.Length == 0 ? null : config?.Config?.Accounts.FirstOrDefault(x => x.Id == id);
    }

    // Advisory only. The host owns reservations, including unconfirmed logouts and concurrent commands.
    public static LinkDto? Occupant(LinksSnapshot links, ConfigV2ResponseDto? config, LinkDto target)
    {
        if (!target.Enabled || target.Mode == "direct") return null;
        var user = Resolve(config, target.AccountId)?.Username.Trim();
        if (string.IsNullOrEmpty(user)) return null;
        return links.Links.FirstOrDefault(x =>
            x.Id != target.Id && x.Auth == target.Auth && x.Mode != "direct" && !x.IsOpen &&
            (x.Online || x.WaitingExpiry || x.State is "online" or "authenticating" or "stopping") &&
            string.Equals(Resolve(config, x.AccountId)?.Username.Trim(), user, StringComparison.OrdinalIgnoreCase));
    }

    public static string Summary(LinksSnapshot? snapshot, bool enabled)
    {
        if (snapshot is null) return "正在读取网卡";
        var active = snapshot.Links.Where(x => x.IsActive).ToArray();
        if (active.Length > 1) return $"{active.Length} 条线路已连接";
        if (active.Length == 1) return active[0].IsOpen ? "网络无需认证" : "校园网已连接";
        if (!snapshot.Links.Any(x => x.Present)) return "未发现网卡";
        if (snapshot.Links.Any(x => x.Busy)) return "正在连接";
        if (snapshot.Links.Any(x => x.State == "conflict")) return "认证账号冲突";
        if (snapshot.Links.Any(x => x.WaitingExpiry)) return "等待旧会话到期";
        return enabled ? "网络未连接" : "校园认证已停用";
    }

    public static bool ValidWeight(string? value, out int weight)
        => int.TryParse(value, out weight) && weight is >= 1 and <= 100;

    public static string Uptime(long ms)
    {
        long seconds = Math.Max(ms / 1000, 0);
        return $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
    }
}

public sealed record LinkRow(LinkDto Link, string Details, bool IsPrimary)
{
    public bool Wifi => Link.Kind == "wifi";
    public bool Wired => !Wifi;
    public bool HasError => !Link.WaitingExpiry && !string.IsNullOrWhiteSpace(Link.Error);
    public bool Good => Link.IsActive;
    public bool Problem => !Good && (Link.State is "error" or "conflict" || HasError);
    public string Primary => Link.WaitingExpiry
        ? Link.ExpiryPaused ? "解除暂停" : Link.ExpiryAutoAuth ? "暂停" : "连接"
        : !Link.Enabled || Link.State == "auth_required" && !Link.CanAuthenticate
            ? "配置" : Link.IsActive ? "断开" : Link.Mode == "direct" ? "探测" : "连接";
    public bool CanRun => Link.WaitingExpiry
        ? !Link.Busy && Link.Present && Link.Up && Link.Enabled && (Link.ExpiryAutoAuth || Link.ExpiryPaused)
        : !Link.Enabled || (!Link.Busy && (Link.IsActive || (Link.Present && Link.Up)));

    public static LinkRow From(LinkDto link, ConfigV2ResponseDto? config, string primaryId)
    {
        var parts = new List<string>();
        if (!link.Physical) parts.Add("虚拟网卡");
        if (link.Mode == "direct" || link.IsOpen) parts.Add("无需认证");
        else
        {
            var account = LinkPresentation.Resolve(config, link.AccountId);
            parts.Add(link.Mode == "auto" ? "自动识别" : "校园认证");
            if (account is not null) parts.Add($"{link.Client} · {LinkPresentation.Mask(account.Username)}");
            else if (link.AccountId == "") parts.Add("未分配账号");
            else if (config is not null) parts.Add("账号不存在");
        }
        if (!string.IsNullOrEmpty(link.Ipv4)) parts.Add(link.Ipv4);
        if (link.Aggregate) parts.Add(link.EffectiveWeight > 0 ? $"聚合权重 {link.EffectiveWeight}" : "等待聚合");
        return new LinkRow(link, string.Join(" · ", parts), link.Id == primaryId);
    }
}
