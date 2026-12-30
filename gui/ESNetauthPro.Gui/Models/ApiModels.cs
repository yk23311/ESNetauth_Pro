using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ESNetauthPro.Gui.Models;

public sealed class SysStatusDto
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("uptime_ms")]
    public long UptimeMs { get; set; }

    [JsonPropertyName("program_enabled")]
    public bool ProgramEnabled { get; set; }

    [JsonPropertyName("configured")]
    public bool Configured { get; set; }

    [JsonPropertyName("config_corrupt")]
    public bool ConfigCorrupt { get; set; }

    [JsonPropertyName("active_revision")]
    public int ActiveRevision { get; set; }

    [JsonPropertyName("preferred_web_port")]
    public int PreferredWebPort { get; set; }

    [JsonPropertyName("listening_web_port")]
    public int ListeningWebPort { get; set; }

    [JsonPropertyName("ip_changed")]
    public bool IpChanged { get; set; }

    [JsonPropertyName("apply_pending")]
    public bool ApplyPending { get; set; }

    [JsonPropertyName("restart_pending")]
    public bool RestartPending { get; set; }

    [JsonPropertyName("account_count")]
    public int AccountCount { get; set; }

    [JsonPropertyName("portal_live")]
    public string PortalLive { get; set; } = string.Empty;

    [JsonPropertyName("portal_live_port")]
    public int PortalLivePort { get; set; }

    [JsonPropertyName("portal_source")]
    public string PortalSource { get; set; } = string.Empty;

    [JsonPropertyName("force_auth_pending")]
    public bool ForceAuthPending { get; set; }
}

public sealed class ProxyStatusDto
{
    [JsonPropertyName("available")]
    public bool Available { get; set; }

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    [JsonPropertyName("api_ready")]
    public bool ApiReady { get; set; }

    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "rule";

    [JsonPropertyName("mode_now")]
    public string ModeNow { get; set; } = string.Empty;

    [JsonPropertyName("tun_now")]
    public bool TunNow { get; set; }
    [JsonPropertyName("tun_health")]
    public string TunHealth { get; set; } = "";
    [JsonPropertyName("tun_generation")]
    public int TunGeneration { get; set; }

    [JsonPropertyName("system_proxy")]
    public bool SystemProxy { get; set; }

    [JsonPropertyName("system_proxy_now")]
    public bool SystemProxyNow { get; set; }

    [JsonPropertyName("tun")]
    public bool Tun { get; set; }

    [JsonPropertyName("elevated")]
    public bool Elevated { get; set; }

    [JsonPropertyName("link_aggregation")]
    public bool LinkAggregation { get; set; }

    [JsonPropertyName("network_proxy")]
    public bool NetworkProxy { get; set; }

    [JsonPropertyName("pin_proxy")]
    public bool PinProxy { get; set; }

    [JsonPropertyName("cn_domain")]
    public bool CnDomain { get; set; } = true;

    [JsonPropertyName("cn_ip")]
    public bool CnIp { get; set; } = true;

    [JsonPropertyName("cn_aggregate")]
    public bool CnAggregate { get; set; } = true;

    [JsonPropertyName("windows_direct")]
    public bool WindowsDirect { get; set; } = true;

    [JsonPropertyName("windows_update_aggregate")]
    public bool WindowsUpdateAggregate { get; set; } = true;

    [JsonPropertyName("waiting_for_primary")]
    public bool WaitingForPrimary { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("main_nic")]
    public string MainNic { get; set; } = "ethernet";

    [JsonPropertyName("proxy_port")]
    public int ProxyPort { get; set; }

    [JsonPropertyName("api_port")]
    public int ApiPort { get; set; }

    [JsonPropertyName("subscription_configured")]
    public bool SubscriptionConfigured { get; set; }

    [JsonPropertyName("subscription_host")]
    public string SubscriptionHost { get; set; } = string.Empty;

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = string.Empty;

    [JsonPropertyName("node_count")]
    public int NodeCount { get; set; }

    [JsonPropertyName("upload")]
    public long Upload { get; set; }

    [JsonPropertyName("download")]
    public long Download { get; set; }

    [JsonPropertyName("total")]
    public long Total { get; set; }

    [JsonPropertyName("expire")]
    public long Expire { get; set; }

    [JsonPropertyName("import_name")]
    public string ImportName { get; set; } = string.Empty;

    [JsonPropertyName("bypass_processes")]
    public List<string>? BypassProcesses { get; set; }

    [JsonPropertyName("last_error")]
    public string LastError { get; set; } = string.Empty;

    [JsonPropertyName("rules_warning")]
    public string RulesWarning { get; set; } = string.Empty;
}

public sealed class ShutdownStatusDto
{
    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("exit_requested")]
    public bool ExitRequested { get; set; }

    [JsonPropertyName("system_proxy_closed")]
    public bool SystemProxyClosed { get; set; }

    [JsonPropertyName("tun_closed")]
    public bool TunClosed { get; set; }

    [JsonPropertyName("mihomo_stopped")]
    public bool MihomoStopped { get; set; }

    [JsonPropertyName("main_logout_ok")]
    public bool MainLogoutOk { get; set; }

    [JsonPropertyName("secondary_logout_ok")]
    public bool SecondaryLogoutOk { get; set; }

    [JsonPropertyName("main_logout_error")]
    public string MainLogoutError { get; set; } = string.Empty;

    [JsonPropertyName("secondary_logout_error")]
    public string SecondaryLogoutError { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed record NodeQuality(int Cold, int Median, int Jitter, int Success, int Total,
    long At, string Error, int Score)
{
    private const int MaxAge = 900;
    public bool IsCurrent(long now) => At <= now && now - At <= MaxAge;

    public static NodeQuality? Read(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        static int Number(JsonElement obj, string name) =>
            obj.TryGetProperty(name,out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int result) ? result : -1;
        if (!item.TryGetProperty("at",out var time) || time.ValueKind != JsonValueKind.Number ||
            !time.TryGetInt64(out var at) || at is <= 0 or >= 253402214400) return null;
        int cold = Number(item,"cold"), median = Number(item,"median"), jitter = Number(item,"jitter"),
            success = Number(item,"success"), total = Number(item,"total"), score = Number(item,"score");
        if (total != 3 || success is < 0 or > 3 || cold is < 0 or > 65535 ||
            jitter is < 0 or > 65535 || median is < 0 or > 65535 || score < 0 ||
            (median > 0 && (success < 2 || cold == 0))) return null;
        string error = item.TryGetProperty("error",out var code) && code.ValueKind == JsonValueKind.String
            ? code.GetString() ?? "" : "";
        return new(cold, median, jitter, success, total, at, error, score);
    }

    public string ErrorText => Error switch
    {
        "timeout" => "超时", "canceled" => "已取消", "dns" => "解析失败", "dial" => "连接失败",
        "tls" => "TLS 失败", "http" or "status" => "响应异常", "closed" => "连接关闭",
        _ => "样本不足"
    };
}

public sealed class ProxyNodesSnapshot
{
    public string MainNic { get; set; } = "ethernet";
    public string CurrentNode { get; set; } = string.Empty;
    public string AutoCurrentNode { get; set; } = string.Empty;
    public List<string> SelectNodes { get; set; } = new();
    public List<string> AutoNodes { get; set; } = new();
    public Dictionary<string, NodeQuality> Quality { get; } = new(StringComparer.Ordinal);
}

public sealed class ProxyNodeItem : INotifyPropertyChanged
{

    private bool _isActive;
    private int? _delayMs;
    private bool _isTimedOut;
    private string _subtitle = string.Empty;

    public string Name { get; }
    public bool IsAutoGroup => string.Equals(Name, "proxy-auto", StringComparison.Ordinal);

    public string Monogram => Name.Trim() switch
    {
        "proxy-auto" => "A",
        var n when n.StartsWith("香港") => "HK",
        var n when n.StartsWith("新加坡") => "SG",
        var n when n.StartsWith("东京") || n.StartsWith("日本") => "JP",
        var n when n.StartsWith("台北") || n.StartsWith("台湾") => "TW",
        var n when n.StartsWith("美国") => "US",
        var n => string.Concat(n.EnumerateRunes().Take(2)).ToUpperInvariant()
    };
    private NodeQuality? _quality;
    private string? _delayLabel;
    public string ColdText => _quality is { Cold: > 0 } sample ? $"{sample.Cold} ms" : "—";
    public string JitterText => _quality is { Success: >= 2 } sample ? $"{sample.Jitter} ms" : "—";
    public string SuccessText => _quality is { Total: > 0 } sample ? $"{100.0 * sample.Success / sample.Total:0}%" : "—";
    public string SampleTime => _quality is { } sample ? DateTimeOffset.FromUnixTimeSeconds(sample.At).ToLocalTime().ToString("HH:mm:ss") : "—";
    public string SampleDetail => _quality is { } q
        ? $"{DisplayName} · 成功 {q.Success}/{q.Total} 次" +
            (q.Success < q.Total ? $" · {q.ErrorText}" : "") + (q.Score > 0 ? $" · 选优评分 {q.Score}" : "")
        : DisplayName;

    public void ExpireQuality(long now)
    {
        if (_quality is { } quality && !quality.IsCurrent(now)) ApplyQuality(quality, now);
    }

    public void ClearPending()
    {
        if (_quality == null && _delayLabel is "排队中" or "测量中")
            ApplyQuality(null, 0);
    }

    public void ApplyQuality(NodeQuality? quality, long now, string? missing = null)
    {
        bool expired = quality != null && !quality.IsCurrent(now);
        if (expired) quality = null;
        string? label = expired ? "已过期" : quality is { Median: 0 } ? quality.ErrorText :
            quality == null ? missing : null;
        if (_quality == quality && _delayLabel == label && DelayMs == (quality is { Median: > 0 } ? quality.Median : null))
            return;
        _quality = quality;
        _delayLabel = label;
        IsTimedOut = quality is { Median: 0 };
        DelayMs = quality is { Median: > 0 } ? quality.Median : null;
        OnPropertyChanged(nameof(DelayText));
        OnPropertyChanged(nameof(ColdText));
        OnPropertyChanged(nameof(JitterText));
        OnPropertyChanged(nameof(SuccessText));
        OnPropertyChanged(nameof(SampleTime));
        OnPropertyChanged(nameof(SampleDetail));
    }

    public bool IsFast => !_isTimedOut && _delayMs is > 0 and < 150;

    public string DisplayName => IsAutoGroup ? "自动选优" : Name;

    public string Subtitle
    {
        get => _subtitle;
        set
        {
            if (_subtitle == value) return;
            _subtitle = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSubtitle));
        }
    }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(_subtitle);

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            OnPropertyChanged();
        }
    }

    public int? DelayMs
    {
        get => _delayMs;
        set
        {
            if (_delayMs == value) return;
            _delayMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DelayText));
            OnPropertyChanged(nameof(IsFast));
        }
    }

    public bool IsTimedOut
    {
        get => _isTimedOut;
        set
        {
            if (_isTimedOut == value) return;
            _isTimedOut = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DelayText));
            OnPropertyChanged(nameof(IsFast));
        }
    }

    public string DelayText
    {
        get
        {
            if (_delayLabel != null) return _delayLabel;
            if (IsAutoGroup && _delayMs is null && !_isTimedOut)
                return "自动";
            if (_isTimedOut)
                return "超时";
            if (_delayMs is > 0)
                return $"{_delayMs.Value} ms";
            return "—";
        }
    }

    public ProxyNodeItem(string name)
    {
        Name = name;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class LogFileDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("mtime")]
    public long Mtime { get; set; }

    [JsonPropertyName("current")]
    public bool Current { get; set; }

    public string DisplaySize => Size switch
    {
        >= 1024 * 1024 => $"{Size / (1024.0 * 1024.0):0.##} MB",
        >= 1024 => $"{Size / 1024.0:0.#} KB",
        _ => $"{Size} B"
    };

    public string DisplaySubtitle => Current ? $"当前日志 · {DisplaySize}" : DisplaySize;
}

public sealed class LogsListDto
{
    [JsonPropertyName("dir")]
    public string Dir { get; set; } = string.Empty;

    [JsonPropertyName("current")]
    public string Current { get; set; } = string.Empty;

    [JsonPropertyName("files")]
    public List<LogFileDto> Files { get; set; } = new();
}

public sealed class AccountConfigDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("province")]
    public string Province { get; set; } = string.Empty;

    [JsonPropertyName("portal")]
    public string Portal { get; set; } = string.Empty;

    [JsonPropertyName("portal_port")]
    public int PortalPort { get; set; }

    [JsonPropertyName("mscgip")]
    public string Mscgip { get; set; } = string.Empty;

    [JsonPropertyName("password_set")]
    public bool PasswordSet { get; set; }
}

public sealed class ConfigBodyDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("auto_auth")]
    public bool AutoAuth { get; set; } = true;

    [JsonPropertyName("web_external_acc")]
    public bool WebExternalAcc { get; set; }

    [JsonPropertyName("log_lv")]
    public int LogLv { get; set; }

    [JsonPropertyName("log_dir")]
    public string LogDir { get; set; } = "./";

    [JsonPropertyName("conn_timeout")]
    public int ConnTimeout { get; set; } = 7;

    [JsonPropertyName("op_timeout")]
    public int OpTimeout { get; set; } = 10;

    [JsonPropertyName("web_port")]
    public int WebPort { get; set; } = 8888;

    [JsonPropertyName("accounts")]
    public List<AccountConfigDto> Accounts { get; set; } = new();
}

public sealed class ConfigV2ResponseDto
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; set; }

    [JsonPropertyName("revision")]
    public int Revision { get; set; }

    [JsonPropertyName("selected_account_id")]
    public string SelectedAccountId { get; set; } = string.Empty;

    [JsonPropertyName("config")]
    public ConfigBodyDto? Config { get; set; }
}

public sealed class AccountSaveDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("province")]
    public string Province { get; set; } = "hunan";

    [JsonPropertyName("portal")]
    public string Portal { get; set; } = "175.12.104.1";

    [JsonPropertyName("portal_port")]
    public int PortalPort { get; set; } = 10001;

    [JsonPropertyName("mscgip")]
    public string Mscgip { get; set; } = string.Empty;

    [JsonPropertyName("password")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Password { get; set; }
}

public sealed class ConfigSaveBodyDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("auto_auth")]
    public bool AutoAuth { get; set; } = true;

    [JsonPropertyName("web_external_acc")]
    public bool WebExternalAcc { get; set; }

    [JsonPropertyName("log_lv")]
    public int LogLv { get; set; }

    [JsonPropertyName("log_dir")]
    public string LogDir { get; set; } = "./";

    [JsonPropertyName("conn_timeout")]
    public int ConnTimeout { get; set; }

    [JsonPropertyName("op_timeout")]
    public int OpTimeout { get; set; }

    [JsonPropertyName("web_port")]
    public int WebPort { get; set; }

    [JsonPropertyName("accounts")]
    public List<AccountSaveDto> Accounts { get; set; } = new();
}

public sealed class ConfigV2SaveRequestDto
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; set; } = 2;

    [JsonPropertyName("revision")]
    public int Revision { get; set; }

    [JsonPropertyName("selected_account_id")]
    public string SelectedAccountId { get; set; } = string.Empty;

    [JsonPropertyName("config")]
    public ConfigSaveBodyDto Config { get; set; } = new();
}

public sealed class AccountDraftItem : INotifyPropertyChanged
{

    private string _username = string.Empty;
    private string _province = "hunan";
    private string _portal = "175.12.104.1";
    private int _portalPort = 10001;
    private string _portalPortText = "10001";
    private string _mscgip = string.Empty;
    private bool _passwordSet;
    private string _newPassword = string.Empty;
    private bool _clearPassword;
    private bool _isSelectedForAuth;
    private bool _isEditing;

    public string Id { get; }

    public string Username
    {
        get => _username;
        set
        {
            if (_username == value) return;
            _username = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayTitle));
        }
    }

    public string Province
    {
        get => _province;
        set
        {
            if (_province == value) return;
            _province = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    public string Portal
    {
        get => _portal;
        set
        {
            if (_portal == value) return;
            _portal = value;
            OnPropertyChanged();
        }
    }

    public int PortalPort
    {
        get => _portalPort;
        set
        {
            if (_portalPort == value) return;
            _portalPort = value;
            OnPropertyChanged();
        }
    }

    public string PortalPortText
    {
        get => _portalPortText;
        set
        {
            if (_portalPortText == value) return;
            _portalPortText = value;
            OnPropertyChanged();
        }
    }

    public string Mscgip
    {
        get => _mscgip;
        set
        {
            if (_mscgip == value) return;
            _mscgip = value;
            OnPropertyChanged();
        }
    }

    public bool PasswordSet
    {
        get => _passwordSet;
        set
        {
            if (_passwordSet == value) return;
            _passwordSet = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PasswordStatusText));
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    public string NewPassword
    {
        get => _newPassword;
        set
        {
            if (_newPassword == value) return;
            _newPassword = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PasswordStatusText));
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    public bool ClearPassword
    {
        get => _clearPassword;
        set
        {
            if (_clearPassword == value) return;
            _clearPassword = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PasswordStatusText));
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    public bool IsSelectedForAuth
    {
        get => _isSelectedForAuth;
        set
        {
            if (_isSelectedForAuth == value) return;
            _isSelectedForAuth = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotSelectedForAuth));
        }
    }

    public bool IsNotSelectedForAuth => !_isSelectedForAuth;

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (_isEditing == value) return;
            _isEditing = value;
            OnPropertyChanged();
        }
    }

    public string DisplayTitle => string.IsNullOrWhiteSpace(_username) ? $"{Id}（未填用户名）" : LinkPresentation.Mask(_username);
    public string Subtitle => $"{Id} · 湖南 · {PasswordStatusText}";

    public string PasswordStatusText
    {
        get
        {
            if (_clearPassword) return "将清除密码";
            if (!string.IsNullOrEmpty(_newPassword)) return "将更新密码";
            return _passwordSet ? "已设密码" : "未设密码";
        }
    }


    public AccountDraftItem(string id)
    {
        Id = id;
    }

    public static AccountDraftItem FromDto(AccountConfigDto dto, bool isSelected)
    {
        var port = dto.PortalPort > 0 ? dto.PortalPort : 10001;
        return new(dto.Id)
        {
            Username = dto.Username,
            Province = string.IsNullOrWhiteSpace(dto.Province) ? "hunan" : dto.Province,
            Portal = string.IsNullOrWhiteSpace(dto.Portal) ? "175.12.104.1" : dto.Portal,
            PortalPort = port,
            PortalPortText = port.ToString(),
            Mscgip = dto.Mscgip ?? string.Empty,
            PasswordSet = dto.PasswordSet,
            IsSelectedForAuth = isSelected
        };
    }

    public AccountSaveDto ToSaveDto(bool omitPasswordForPatch = false)
    {
        string? password;
        if (_clearPassword)
            password = string.Empty;
        else if (!omitPasswordForPatch && !string.IsNullOrEmpty(_newPassword))
            password = _newPassword;
        else
            password = null; // omit => keep original password

        return new AccountSaveDto
        {
            Id = Id,
            Username = _username.Trim(),
            Province = string.IsNullOrWhiteSpace(_province) ? "hunan" : _province,
            Portal = _portal.Trim(),
            PortalPort = _portalPort,
            Mscgip = _mscgip.Trim(),
            Password = password
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ApiErrorDto
{
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("detail")]
    public string? Detail { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

public static class ProxyNodesParser
{
    public static ProxyNodesSnapshot Parse(string json)
    {
        var snapshot = new ProxyNodesSnapshot();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("mihomo", out var mihomo) &&
            mihomo.ValueKind == JsonValueKind.Object &&
            mihomo.TryGetProperty("proxies", out var proxies) &&
            proxies.ValueKind == JsonValueKind.Object)
        {
            if (proxies.TryGetProperty("proxy-select", out var selectGroup) &&
                selectGroup.ValueKind == JsonValueKind.Object)
            {
                if (selectGroup.TryGetProperty("now", out var nowEl) && nowEl.ValueKind == JsonValueKind.String)
                    snapshot.CurrentNode = nowEl.GetString() ?? string.Empty;

                if (selectGroup.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in allEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var name = item.GetString();
                            if (!string.IsNullOrEmpty(name))
                                snapshot.SelectNodes.Add(name);
                        }
                    }
                }
            }

            if (proxies.TryGetProperty("proxy-auto", out var autoGroup) &&
                autoGroup.ValueKind == JsonValueKind.Object)
            {
                if (autoGroup.TryGetProperty("now", out var autoNowEl) && autoNowEl.ValueKind == JsonValueKind.String)
                    snapshot.AutoCurrentNode = autoNowEl.GetString() ?? string.Empty;

                if (autoGroup.TryGetProperty("all", out var autoAllEl) && autoAllEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in autoAllEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var name = item.GetString();
                            if (!string.IsNullOrEmpty(name))
                                snapshot.AutoNodes.Add(name);
                        }
                    }
                }
            }
        }

        if (root.TryGetProperty("main_nic", out var mainNicEl) && mainNicEl.ValueKind == JsonValueKind.String)
        {
            var mn = mainNicEl.GetString();
            if (!string.IsNullOrWhiteSpace(mn))
                snapshot.MainNic = mn;
        }

        if (root.TryGetProperty("providers", out var providersOuter) &&
            providersOuter.ValueKind == JsonValueKind.Object &&
            providersOuter.TryGetProperty("providers", out var providersInner) &&
            providersInner.ValueKind == JsonValueKind.Object)
        {
            // The selected provider is also the source for auto-selection.
            // Legacy per-NIC provider copies may contain stale, unrelated tests.
            if (providersInner.TryGetProperty("sub", out var provider) && provider.ValueKind == JsonValueKind.Object &&
                provider.TryGetProperty("proxies", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("name", out var name) &&
                        name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } node &&
                        entry.TryGetProperty("esnQuality", out var data) && NodeQuality.Read(data) is { } quality)
                        snapshot.Quality[node] = quality;
                }
            }
        }
        return snapshot;
    }
}
