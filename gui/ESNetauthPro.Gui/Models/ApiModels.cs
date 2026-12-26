using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;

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

public sealed class AuthNetworkDto
{
    [JsonPropertyName("internet")]
    public string Internet { get; set; } = string.Empty;

    [JsonPropertyName("probe")]
    public string Probe { get; set; } = string.Empty;

    [JsonPropertyName("stale")]
    public bool Stale { get; set; }
}

public sealed class AuthStatusDto
{
    [JsonPropertyName("status")]
    public bool Status { get; set; }

    [JsonPropertyName("reachable")]
    public bool Reachable { get; set; }

    [JsonPropertyName("offline")]
    public bool Offline { get; set; }

    [JsonPropertyName("logout_pending")]
    public bool LogoutPending { get; set; }

    [JsonPropertyName("force_logout_pending")]
    public bool ForceLogoutPending { get; set; }

    [JsonPropertyName("force_logout_ok")]
    public bool ForceLogoutOk { get; set; }

    [JsonPropertyName("probe")]
    public string Probe { get; set; } = string.Empty;

    [JsonPropertyName("network")]
    public AuthNetworkDto? Network { get; set; }
}

public sealed class WifiStatusDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("link_up")]
    public bool LinkUp { get; set; }

    [JsonPropertyName("inited")]
    public bool Inited { get; set; }

    [JsonPropertyName("online")]
    public bool Online { get; set; }

    [JsonPropertyName("nic")]
    public string Nic { get; set; } = "wifi";

    [JsonPropertyName("auth")]
    public string Auth { get; set; } = "mobile";

    [JsonPropertyName("force_logout_pending")]
    public bool ForceLogoutPending { get; set; }

    [JsonPropertyName("ip")]
    public string Ip { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("status_code")]
    public int StatusCode { get; set; }

    [JsonPropertyName("last_error")]
    public string LastError { get; set; } = string.Empty;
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

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("main_nic")]
    public string MainNic { get; set; } = "ethernet";

    [JsonPropertyName("proxy_port")]
    public int ProxyPort { get; set; }

    [JsonPropertyName("api_port")]
    public int ApiPort { get; set; }

    [JsonPropertyName("subscription_url")]
    public string SubscriptionUrl { get; set; } = string.Empty;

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

public sealed class SessionsAuthDto
{
    [JsonPropertyName("ethernet")]
    public string Ethernet { get; set; } = "windows";

    [JsonPropertyName("wifi")]
    public string Wifi { get; set; } = "mobile";
}

public sealed class SessionsConfigDto
{
    [JsonPropertyName("main_nic")]
    public string MainNic { get; set; } = "ethernet";

    [JsonPropertyName("secondary_nic")]
    public string SecondaryNic { get; set; } = "wifi";

    [JsonPropertyName("auth")]
    public SessionsAuthDto Auth { get; set; } = new();

    [JsonPropertyName("main_auth")]
    public string MainAuth { get; set; } = "windows";

    [JsonPropertyName("secondary_auth")]
    public string SecondaryAuth { get; set; } = "mobile";

    [JsonPropertyName("reinit_pending")]
    public bool ReinitPending { get; set; }

    [JsonPropertyName("last_error")]
    public string LastError { get; set; } = string.Empty;

    [JsonPropertyName("changed")]
    public bool Changed { get; set; }

    [JsonPropertyName("swapped")]
    public bool Swapped { get; set; }

    [JsonPropertyName("swap_message")]
    public string SwapMessage { get; set; } = string.Empty;
}

public sealed class ShutdownStatusDto
{
    [JsonPropertyName("state")]
    public string State { get; set; } = "idle";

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

public sealed class ProxyNodesSnapshot
{
    public string MainNic { get; set; } = "ethernet";
    public string CurrentNode { get; set; } = string.Empty;
    public string AutoCurrentNode { get; set; } = string.Empty;
    public List<string> SelectNodes { get; set; } = new();
    public List<string> AutoNodes { get; set; } = new();
    public Dictionary<string, int> HistoryDelays { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ProxyNodeItem : INotifyPropertyChanged
{
    private static readonly IBrush GreenBrush = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush OrangeBrush = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush RedBrush = new SolidColorBrush(Color.Parse("#DC2626"));
    private static readonly IBrush GrayBrush = new SolidColorBrush(Color.Parse("#6B7280"));
    private static readonly IBrush ActiveBgBrush = new SolidColorBrush(Color.Parse("#EFF6FF"));
    private static readonly IBrush ActiveBorderBrush = new SolidColorBrush(Color.Parse("#2563EB"));
    private static readonly IBrush NormalBgBrush = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush NormalBorderBrush = new SolidColorBrush(Color.Parse("#E5E7EB"));
    private static readonly IBrush ActiveTextBrush = new SolidColorBrush(Color.Parse("#1D4ED8"));
    private static readonly IBrush NormalTextBrush = new SolidColorBrush(Color.Parse("#1F2328"));

    private bool _isActive;
    private int? _delayMs;
    private bool _isTimedOut;
    private string _subtitle = string.Empty;

    public string Name { get; }
    public bool IsAutoGroup => string.Equals(Name, "proxy-auto", StringComparison.Ordinal);

    public string DisplayName => IsAutoGroup ? "proxy-auto（自动选择）" : Name;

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
            OnPropertyChanged(nameof(RowBackground));
            OnPropertyChanged(nameof(RowBorderBrush));
            OnPropertyChanged(nameof(NameForeground));
            OnPropertyChanged(nameof(ActiveBadgeVisible));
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
            OnPropertyChanged(nameof(DelayBrush));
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
            OnPropertyChanged(nameof(DelayBrush));
        }
    }

    public string DelayText
    {
        get
        {
            if (IsAutoGroup && _delayMs is null && !_isTimedOut)
                return "自动";
            if (_isTimedOut)
                return "超时";
            if (_delayMs is > 0)
                return $"{_delayMs.Value} ms";
            return "—";
        }
    }

    public IBrush DelayBrush
    {
        get
        {
            if (_isTimedOut)
                return RedBrush;
            if (_delayMs is null or <= 0)
                return GrayBrush;
            if (_delayMs.Value < 150)
                return GreenBrush;
            if (_delayMs.Value < 500)
                return OrangeBrush;
            return RedBrush;
        }
    }

    public IBrush RowBackground => _isActive ? ActiveBgBrush : NormalBgBrush;
    public IBrush RowBorderBrush => _isActive ? ActiveBorderBrush : NormalBorderBrush;
    public IBrush NameForeground => _isActive ? ActiveTextBrush : NormalTextBrush;
    public bool ActiveBadgeVisible => _isActive;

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
    private static readonly IBrush ActiveBg = new SolidColorBrush(Color.Parse("#EFF6FF"));
    private static readonly IBrush ActiveBorder = new SolidColorBrush(Color.Parse("#2563EB"));
    private static readonly IBrush NormalBg = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush NormalBorder = new SolidColorBrush(Color.Parse("#E5E7EB"));
    private static readonly IBrush SelectedBadgeBg = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush SelectedBadgeFg = new SolidColorBrush(Color.Parse("#15803D"));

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
            OnPropertyChanged(nameof(RowBackground));
            OnPropertyChanged(nameof(RowBorderBrush));
        }
    }

    public string DisplayTitle => string.IsNullOrWhiteSpace(_username) ? $"{Id}（未填用户名）" : _username;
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

    public IBrush RowBackground => _isEditing ? ActiveBg : NormalBg;
    public IBrush RowBorderBrush => _isEditing ? ActiveBorder : NormalBorder;
    public IBrush SelectedBadgeBackground => SelectedBadgeBg;
    public IBrush SelectedBadgeForeground => SelectedBadgeFg;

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
            var isWifi = string.Equals(snapshot.MainNic, "wifi", StringComparison.OrdinalIgnoreCase);
            var delayProviderName = isWifi ? "sub-delay-wifi" : "sub-delay-eth";
            var stripPrefix = isWifi ? "[W] " : "[E] ";

            JsonElement providerEl;
            if (providersInner.TryGetProperty(delayProviderName, out providerEl) &&
                providerEl.ValueKind == JsonValueKind.Object)
            {
                ReadProviderDelays(providerEl, stripPrefix, snapshot.HistoryDelays);
            }
            else if (providersInner.TryGetProperty("sub", out providerEl) &&
                     providerEl.ValueKind == JsonValueKind.Object)
            {
                ReadProviderDelays(providerEl, null, snapshot.HistoryDelays);
            }
        }

        return snapshot;
    }

    private static void ReadProviderDelays(JsonElement provider, string? stripPrefix, Dictionary<string, int> target)
    {
        if (!provider.TryGetProperty("proxies", out var proxies) || proxies.ValueKind != JsonValueKind.Array)
            return;

        foreach (var p in proxies.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object) continue;
            if (!p.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
            var name = nameEl.GetString();
            if (string.IsNullOrEmpty(name)) continue;

            if (!string.IsNullOrEmpty(stripPrefix) && name.StartsWith(stripPrefix, StringComparison.Ordinal))
                name = name[stripPrefix.Length..];

            if (p.TryGetProperty("history", out var historyEl) && historyEl.ValueKind == JsonValueKind.Array)
            {
                var delay = 0;
                foreach (var h in historyEl.EnumerateArray())
                {
                    if (h.ValueKind == JsonValueKind.Object &&
                        h.TryGetProperty("delay", out var delayEl) &&
                        delayEl.TryGetInt32(out var d))
                    {
                        delay = d;
                    }
                }

                if (delay > 0)
                    target[name] = delay;
            }
        }
    }
}
