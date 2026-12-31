using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public partial class OverviewView : UserControl
{
    private static readonly Geometry ConnectedPath = Geometry.Parse("M1,7L5.5,11.5L13,3");
    private static readonly Geometry OfflinePath = Geometry.Parse("M1,7H13");
    private ApiClient? _api;
    private Func<Task>? _refresh;
    private Func<Task>? _retry;
    private Action? _mutate;
    private CancellationToken _ct;
    private ConfigV2ResponseDto? _config;
    private SysStatusDto? _sys;
    private LinksSnapshot? _links;
    private ProxyStatusDto? _proxy;
    private LinkDto? _target;
    private bool _enabled, _syncing, _busy, _reveal;
    public Func<bool, Task>? ChangeAutoAuth { get; set; }
    public Action? OpenAdapters { get; set; }

    public OverviewView()
    {
        InitializeComponent();
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && !IsVisible) { _reveal = false; RenderSummary(); } };
    }

    public void Initialize(ApiClient api, Func<Task> refresh, Action mutate, CancellationToken ct, Func<Task> retry)
    {
        _api = api;
        _refresh = refresh;
        _retry = retry;
        _mutate = mutate;
        _ct = ct;
        Adapters.Initialize(api, refresh, mutate, ct, ShowFeedback);
    }

    public void SetCommandsEnabled(bool enabled)
    {
        _enabled = enabled;
        Adapters.IsEnabled = enabled;
        RenderSummary();
        RenderSwitches();
    }

    public void SetRetryCoreState(bool visible, bool enabled = true)
    {
        BtnRetryCore.IsVisible = visible;
        BtnRetryCore.IsEnabled = enabled;
    }

    public void SetServiceConnection(bool? connected, string text)
    {
        ServiceStatusText.Text = text;
        ServiceBanner.IsVisible = connected != true;
        if (connected == false)
        {
            UpdateLinks(null);
            UpdateProxy(null);
        }
    }

    public void UpdateConfig(ConfigV2ResponseDto config)
    {
        _config = config;
        _reveal = false;
        Adapters.Update(_links, _config);
        RenderSwitches();
        RenderSummary();
    }

    public void UpdateSysStatus(SysStatusDto sys)
    {
        _sys = sys;
        IpChangedText.IsVisible = sys.IpChanged;
        SysUptimeText.Text = LinkPresentation.Uptime(sys.UptimeMs);
        RenderSummary();
        RenderSwitches();
    }

    public void UpdateLinks(LinksSnapshot? links)
    {
        _links = links;
        QuickSwitches.Classes.Set("compact", links?.Visible.Count() >= 3);
        Adapters.Update(links, _config);
        RenderSummary();
    }

    public void UpdateProxy(ProxyStatusDto? proxy)
    {
        _proxy = proxy;
        RenderSwitches();
    }

    private void RenderSummary()
    {
        Summary.Text = LinkPresentation.Summary(_links, _sys?.ProgramEnabled == true);
        bool active = _links?.Links.Any(x => x.IsActive) == true;
        StateIcon.Classes.Set("online", active);
        StatePath.Data = active ? ConnectedPath : OfflinePath;
        var preferred = _links?.Visible.FirstOrDefault(x => x.Id == _links.PrimaryId);
        var target = preferred ?? _links?.Visible.FirstOrDefault(x => x.Enabled && x.Up);
        if (_target?.Id != target?.Id) _reveal = false;
        _target = target;
        var auth = target?.CanAuthenticate == true;
        QuickConnect.IsEnabled = _enabled && _links?.Pending == false &&
            target is { Enabled: true, Present: true, Up: true, Busy: false, WaitingExpiry: false } &&
            (!auth || _sys?.ProgramEnabled == true);
        QuickText.Text = target is null || !target.Enabled ? "网卡设置" :
            target.WaitingExpiry ? "等待到期" :
            target.IsActive && auth ? "重新认证" : !auth ? "重新探测" : "连接";
        if (_enabled && _links?.Pending == false && (target is null || !target.Enabled)) QuickConnect.IsEnabled = true;
        ToolTip.SetTip(QuickConnect, target?.Label ?? "打开网卡设置");
        var account = LinkPresentation.Resolve(_config, target?.AccountId ?? "@default");
        AccountHeading.Text = target is null ? "默认账号" : "认证账号";
        ToolTip.SetTip(AccountHeading, $"{target?.Label ?? "默认账号"} · 共 {_sys?.AccountCount ?? 0} 个账号");
        Reveal.IsVisible = account is not null && !string.IsNullOrWhiteSpace(account.Username) && (auth || target is null);
        AccountText.Text = target is { IsOpen: true } or { Mode: "direct" } ? "无需认证" :
            _reveal && account is not null ? account.Username : LinkPresentation.Mask(account?.Username);
        ToolTip.SetTip(AccountText, AccountText.Text);
        bool live = preferred is not null && account?.Id == _config?.SelectedAccountId &&
            !string.IsNullOrWhiteSpace(_sys?.PortalLive);
        var host = live ? _sys!.PortalLive : account?.Portal;
        var port = live ? _sys!.PortalLivePort : account?.PortalPort;
        SysPortalText.Text = target is not null && !auth ? "—" : string.IsNullOrEmpty(host) ? "未探测" : host;
        ToolTip.SetTip(SysPortalText, SysPortalText.Text == "—" ? null : $"{host}:{port} · {(live ? _sys!.PortalSource : "账号配置")}");
    }

    private void RenderSwitches()
    {
        _syncing = true;
        try
        {
            QuickSwitches.IsEnabled = _enabled && !_busy;
            AutoAuth.IsChecked = _config?.Config?.AutoAuth == true;
            AutoAuth.IsEnabled = _config is not null && _sys?.ProgramEnabled == true &&
                !_sys.ApplyPending && !_sys.RestartPending && _config.Revision == _sys.ActiveRevision;
            ToolTip.SetTip(AutoAuth, _sys?.ProgramEnabled != true ? "请先在设置中启用校园认证" :
                AutoAuth.IsEnabled ? "启动时自动认证并在掉线时重试" : "请等待账号配置生效");
            NetworkProxy.IsEnabled = Aggregation.IsEnabled = _proxy is not null;
            NetworkProxy.IsChecked = _proxy?.NetworkProxy == true;
            Aggregation.IsChecked = _proxy?.LinkAggregation == true;
        }
        finally { _syncing = false; }
    }

    private async void OnQuickSwitch(object? sender, RoutedEventArgs e)
    {
        if (_syncing || _busy || _api is null || _ct.IsCancellationRequested || sender is not ToggleSwitch toggle) return;
        var enabled = toggle.IsChecked == true;
        _busy = true;
        QuickSwitches.IsEnabled = false;
        try
        {
            _mutate?.Invoke();
            if (toggle == AutoAuth && ChangeAutoAuth is not null)
                await ChangeAutoAuth(enabled);
            else if (toggle == Aggregation)
                _proxy = await _api.UpdateProxySettingsAsync(linkAggregation: enabled, ct: _ct);
            else if (toggle == NetworkProxy)
                _proxy = await _api.UpdateProxySettingsAsync(networkProxy: enabled, ct: _ct);
            ShowFeedback(string.Empty, false);
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
        catch (Exception ex) { ShowFeedback($"切换失败，{ex.Message}", true); }
        finally
        {
            _mutate?.Invoke();
            if (_refresh is not null) await _refresh();
            _busy = false;
            RenderSwitches();
        }
    }

    public void ShowFeedback(string message, bool isError)
    {
        FeedbackBanner.Classes.Set("banner-error", isError);
        FeedbackBanner.Classes.Set("banner-success", !isError);
        FeedbackText.Text = message;
        FeedbackBanner.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private async void OnRetryCoreClick(object? sender, RoutedEventArgs e)
    {
        if (_retry is not null) await _retry();
    }

    private async void OnQuickConnect(object? sender, RoutedEventArgs e)
    {
        if (_target is null || !_target.Enabled) OpenAdapters?.Invoke();
        else await Adapters.CommandAsync(_target, _target.IsActive && _target.CanAuthenticate ? "reauth" : "connect");
    }

    private void OnReveal(object? sender, RoutedEventArgs e) { _reveal = !_reveal; RenderSummary(); }
    private void OnAdapters(object? sender, RoutedEventArgs e) => OpenAdapters?.Invoke();
    private void OnDismiss(object? sender, RoutedEventArgs e) => FeedbackBanner.IsVisible = false;
}
