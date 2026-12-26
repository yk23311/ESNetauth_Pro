using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public partial class OverviewView : UserControl
{
    private static readonly IBrush GreenBg = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush GreenFg = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush AmberBg = new SolidColorBrush(Color.Parse("#FEF3C7"));
    private static readonly IBrush AmberFg = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush RedBg = new SolidColorBrush(Color.Parse("#FEE2E2"));
    private static readonly IBrush RedFg = new SolidColorBrush(Color.Parse("#DC2626"));
    private static readonly IBrush GrayBg = new SolidColorBrush(Color.Parse("#F3F4F6"));
    private static readonly IBrush GrayFg = new SolidColorBrush(Color.Parse("#6B7280"));
    private static readonly IBrush BlueBg = new SolidColorBrush(Color.Parse("#EFF6FF"));
    private static readonly IBrush BlueBorder = new SolidColorBrush(Color.Parse("#BFDBFE"));
    private static readonly IBrush GreenBorder = new SolidColorBrush(Color.Parse("#BBF7D0"));
    private static readonly IBrush RedBorder = new SolidColorBrush(Color.Parse("#FECACA"));
    private static readonly IBrush ServiceGreenBg = new SolidColorBrush(Color.Parse("#F0FDF4"));
    private static readonly IBrush ServiceRedBg = new SolidColorBrush(Color.Parse("#FEF2F2"));
    private static readonly IBrush SuccessTextFg = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush ErrorTextFg = new SolidColorBrush(Color.Parse("#B91C1C"));
    private static readonly IBrush DefaultTextFg = new SolidColorBrush(Color.Parse("#1F2328"));

    private ApiClient? _api;
    private Func<Task>? _refreshRequested;
    private Func<Task>? _retryCoreRequested;
    private Action? _markMutation;
    private CancellationToken _appCt;
    private string _mainNicLabel = "以太网";
    private string _secondaryNicLabel = "Wi‑Fi";

    public OverviewView()
    {
        InitializeComponent();
    }

    public void Initialize(
        ApiClient api,
        Func<Task> refreshRequested,
        Action markMutation,
        CancellationToken appCt,
        Func<Task>? retryCoreRequested = null)
    {
        _api = api;
        _refreshRequested = refreshRequested;
        _retryCoreRequested = retryCoreRequested;
        _markMutation = markMutation;
        _appCt = appCt;
    }

    public void SetRetryCoreState(bool visible, bool enabled = true)
    {
        BtnRetryCore.IsVisible = visible;
        BtnRetryCore.IsEnabled = enabled;
    }

    public void SetServiceConnection(bool? connected, string text)
    {
        ServiceStatusText.Text = text;
        if (connected == true)
        {
            ServiceStatusDot.Fill = GreenFg;
            ServiceStatusBadge.Background = ServiceGreenBg;
            ServiceStatusBadge.BorderBrush = GreenBorder;
            ServiceStatusText.Foreground = SuccessTextFg;
        }
        else if (connected == false)
        {
            ServiceStatusDot.Fill = RedFg;
            ServiceStatusBadge.Background = ServiceRedBg;
            ServiceStatusBadge.BorderBrush = RedBorder;
            ServiceStatusText.Foreground = RedFg;
        }
        else
        {
            ServiceStatusDot.Fill = AmberFg;
            ServiceStatusBadge.Background = BlueBg;
            ServiceStatusBadge.BorderBrush = BlueBorder;
            ServiceStatusText.Foreground = DefaultTextFg;
        }
    }

    public void UpdateSessionsConfig(SessionsConfigDto cfg)
    {
        var mainIsWifi = string.Equals(cfg.MainNic, "wifi", StringComparison.OrdinalIgnoreCase);
        _mainNicLabel = mainIsWifi ? "Wi‑Fi" : "以太网";
        _secondaryNicLabel = mainIsWifi ? "以太网" : "Wi‑Fi";

        MainSessionTitleText.Text = $"{_mainNicLabel}（主会话）";
        MainSessionAuthText.Text = FormatAuthLabel(cfg.MainAuth);
        SecondarySessionTitleText.Text = $"{_secondaryNicLabel}（副会话）";
        SecondarySessionAuthText.Text = FormatAuthLabel(cfg.SecondaryAuth);
    }

    private static string FormatAuthLabel(string? mode)
        => string.Equals(mode, "mobile", StringComparison.OrdinalIgnoreCase) ? "移动端" : "Windows 端";

    public void UpdateSysStatus(SysStatusDto sys)
    {
        SysVersionText.Text = string.IsNullOrWhiteSpace(sys.Version) ? "—" : $"v{sys.Version}";

        var totalMinutes = sys.UptimeMs / 60000.0;
        if (sys.UptimeMs < 60000)
        {
            var secs = Math.Max(0, sys.UptimeMs / 1000);
            SysUptimeText.Text = $"0 分钟（{secs} 秒）";
        }
        else
        {
            var mins = (long)Math.Floor(totalMinutes);
            SysUptimeText.Text = mins >= 60
                ? $"{mins} 分钟（{mins / 60} 小时 {mins % 60} 分钟）"
                : $"{mins} 分钟";
        }

        var portal = string.IsNullOrWhiteSpace(sys.PortalLive)
            ? "未探测"
            : $"{sys.PortalLive}:{sys.PortalLivePort}";
        if (!string.IsNullOrWhiteSpace(sys.PortalSource))
            portal += $"（来源：{sys.PortalSource}）";
        SysPortalText.Text = portal;

        SysAccountsText.Text = $"{sys.AccountCount}";
        SysEnabledText.Text = sys.ProgramEnabled ? "已启用" : "已停用";
        SysEnabledText.Foreground = sys.ProgramEnabled ? GreenFg : GrayFg;
    }

    public void UpdateAuthStatus(AuthStatusDto auth)
    {
        if (auth.Status)
        {
            EthStateText.Text = "已认证";
            EthStateText.Foreground = GreenFg;
            EthStateBadge.Background = GreenBg;
        }
        else if (auth.Offline)
        {
            EthStateText.Text = "已离线";
            EthStateText.Foreground = RedFg;
            EthStateBadge.Background = RedBg;
        }
        else
        {
            EthStateText.Text = "未认证";
            EthStateText.Foreground = AmberFg;
            EthStateBadge.Background = AmberBg;
        }

        var parts = new List<string>();
        var internet = auth.Network?.Internet;
        if (!string.IsNullOrWhiteSpace(internet))
            parts.Add($"联网：{internet}");

        var probe = !string.IsNullOrWhiteSpace(auth.Probe) ? auth.Probe : auth.Network?.Probe;
        if (!string.IsNullOrWhiteSpace(probe))
            parts.Add($"探测：{probe}");

        parts.Add(auth.Reachable ? "服务可达" : "服务不可达");

        if (auth.Network?.Stale == true)
            parts.Add("探测结果过期");
        if (auth.LogoutPending)
            parts.Add("存在待处理注销");
        if (auth.ForceLogoutPending)
            parts.Add("强制注销进行中");
        else if (auth.ForceLogoutOk)
            parts.Add("强制注销已完成");

        EthDetailText.Text = string.Join(" · ", parts);
    }

    public void UpdateWifiStatus(WifiStatusDto wifi)
    {
        var state = string.IsNullOrWhiteSpace(wifi.State) ? (wifi.Enabled ? "空闲" : "未启用") : wifi.State;
        WifiStateText.Text = state;

        if (wifi.Online || state.Contains("已认证", StringComparison.Ordinal))
        {
            WifiStateText.Foreground = GreenFg;
            WifiStateBadge.Background = GreenBg;
        }
        else if (!wifi.Enabled)
        {
            WifiStateText.Foreground = GrayFg;
            WifiStateBadge.Background = GrayBg;
        }
        else if (!wifi.LinkUp || !string.IsNullOrWhiteSpace(wifi.LastError))
        {
            WifiStateText.Foreground = RedFg;
            WifiStateBadge.Background = RedBg;
        }
        else
        {
            WifiStateText.Foreground = AmberFg;
            WifiStateBadge.Background = AmberBg;
        }

        WifiIpText.Text = string.IsNullOrWhiteSpace(wifi.Ip) ? "" : $"IP：{wifi.Ip}";

        var parts = new List<string>
        {
            wifi.Enabled ? "已启用" : "未启用",
            wifi.LinkUp ? "链路已连接" : "链路断开"
        };
        if (wifi.ForceLogoutPending)
            parts.Add("强制注销排队中…");
        if (!string.IsNullOrWhiteSpace(wifi.LastError))
            parts.Add($"错误：{wifi.LastError}");

        WifiDetailText.Text = string.Join(" · ", parts);
        WifiDetailText.Foreground = !string.IsNullOrWhiteSpace(wifi.LastError) ? RedFg : GrayFg;
    }

    public void ShowFeedback(string message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            FeedbackBanner.IsVisible = false;
            return;
        }

        FeedbackBanner.Classes.Set("banner-error", isError);
        FeedbackBanner.Classes.Set("banner-success", !isError);
        FeedbackText.Foreground = isError ? ErrorTextFg : SuccessTextFg;
        FeedbackText.Text = message;
        FeedbackBanner.IsVisible = true;
    }

    private async Task RunActionAsync(Button trigger, string okMessage, Func<ApiClient, CancellationToken, Task> action)
    {
        if (_api is null || _appCt.IsCancellationRequested) return;
        trigger.IsEnabled = false;
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            await action(_api, _appCt);
            _markMutation?.Invoke();
            ShowFeedback(okMessage, false);
            if (_refreshRequested is not null)
                await _refreshRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowFeedback($"操作失败：{ex.Message}", true);
        }
        finally
        {
            trigger.IsEnabled = true;
        }
    }

    private async void OnRetryCoreClick(object? sender, RoutedEventArgs e)
    {
        if (_retryCoreRequested is null || _appCt.IsCancellationRequested)
            return;

        BtnRetryCore.IsEnabled = false;
        try
        {
            await _retryCoreRequested();
        }
        finally
        {
            if (!_appCt.IsCancellationRequested && BtnRetryCore.IsVisible)
                BtnRetryCore.IsEnabled = true;
        }
    }

    private async void OnEthConnectClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnEthConnect, $"已发送主会话（{_mainNicLabel}）连接请求", (api, ct) => api.PostConnectAsync(ct));

    private async void OnEthDisconnectClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnEthDisconnect, $"已发送主会话（{_mainNicLabel}）断开请求", (api, ct) => api.PostDisconnectAsync(ct));

    private async void OnEthReauthClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnEthReauth, $"已发送主会话（{_mainNicLabel}）重新认证请求", (api, ct) => api.PostRestartAuthAsync(ct));

    private async void OnEthForceLogoutClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnEthForceLogout, $"已发送主会话（{_mainNicLabel}）强制注销请求", (api, ct) => api.PostForceLogoutAsync(ct));

    private async void OnWifiConnectClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnWifiConnect, $"已发送副会话（{_secondaryNicLabel}）连接指令", (api, ct) => api.PostWifiCommandAsync("connect", ct));

    private async void OnWifiDisconnectClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnWifiDisconnect, $"已发送副会话（{_secondaryNicLabel}）断开指令", (api, ct) => api.PostWifiCommandAsync("disconnect", ct));

    private async void OnWifiReauthClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnWifiReauth, $"已发送副会话（{_secondaryNicLabel}）重新认证指令", (api, ct) => api.PostWifiCommandAsync("reauth", ct));

    private async void OnWifiForceLogoutClick(object? sender, RoutedEventArgs e)
        => await RunActionAsync(BtnWifiForceLogout, $"已排队副会话（{_secondaryNicLabel}）强制注销指令", (api, ct) => api.PostWifiCommandAsync("force_logout", ct));
}
