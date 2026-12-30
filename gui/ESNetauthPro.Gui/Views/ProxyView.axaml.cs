using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public partial class ProxyView : UserControl
{
    private const long MaxImportFileBytes = 3 * 1024 * 1024;
    private const string DefaultEmptyNodesHint = "暂无节点数据（请确认代理内核已就绪并完成订阅或导入）";

    private readonly ObservableCollection<ProxyNodeItem> _nodes = new();
    private long _measurementFloor;

    private ApiClient? _api;
    private Func<Task>? _refreshStatusRequested;
    private Func<Task>? _refreshNodesRequested;
    private Action? _markMutation;
    private CancellationToken _appCt;

    private bool _isInitialized;
    private bool _isSyncingUi;
    private bool _isProxyMutating;
    private bool _ruleDataBusy;
    private bool _isBypassDirty;
    private bool _lastElevated;
    private int _lastModeIndex;
    private bool _canUseProxyNodes;
    private bool _waitingForPrimary;
    private bool _isTestingDelay;
    private bool _isSwitchingNode;
    private bool _canApplyProxy;
    private bool _subscriptionConfigured;
    private CancellationTokenSource? _jobCancellation;
    private string? _lastServerBypassText;
    private string _mainNic = "ethernet";
    private int _lastAutoNodeCount;
    private GatewayState _gateway = new(false, false, false, "热点共享已关闭", "", 0, 0, 0);
    private bool _syncingGateway;
    private bool _sendingGateway;
    private bool _editingGateway;
    private GatewayOptions _appliedGateway = new();
    private string? _gatewayEditError;
    private bool _hostAvailable = true;
    private bool _allowRecovery;
    private string[] _gatewayNodes = [];
    private string _gatewayNode = "";

    public event Action<GatewayOptions?>? GatewayRequested;
    public event Action? HotspotDiagnosticRequested;
    private bool _diagnosticBusy, _hotspotDetected, _desktopTun;
    public event Action<bool>? RuleDataRequested;

    public ProxyView()
    {
        InitializeComponent();
        BindGatewayNodes();
        _isInitialized = true;
        NodesItemsControl.ItemsSource = _nodes;
        BtnTestDelay.IsEnabled = false;
        UpdateSharingControls();
    }

    public void Initialize(
        ApiClient api,
        Func<Task> refreshStatusRequested,
        Func<Task> refreshNodesRequested,
        Action markMutation,
        CancellationToken appCt)
    {
        _api = api;
        _refreshStatusRequested = refreshStatusRequested;
        _refreshNodesRequested = refreshNodesRequested;
        _markMutation = markMutation;
        _appCt = appCt;
        Page5.Configure(api, appCt);
    }

    private void OnKernelDetails(object? sender, RoutedEventArgs e) => KernelDetails.IsVisible = !KernelDetails.IsVisible;

    private void OnTab(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var index)) SelectPage(index);
    }

    private void SelectPage(int index)
    {
        Button[] tabs = [Tab0, Tab1, Tab2, Tab3, Tab4, Tab5];
        Control[] pages = [Page0, Page1, Page2, Page3, Page4, Page5];
        for (var i = 0; i < tabs.Length; i++)
        {
            tabs[i].Classes.Set("active", i == index);
            pages[i].IsVisible = i == index;
        }
        Page5.SetPageActive(index == 5);
        PageScroll.Offset = default;
        FeedbackBanner.IsVisible = false;
    }

    public void SetHostAvailable(bool available, bool allowRecovery)
    {
        _hostAvailable = available;
        _allowRecovery = allowRecovery;
        ProxyToolbar.IsEnabled = available;
        UpdateSharingControls();
    }

    public void SetHotspotDiagnostic(string detail, bool busy, bool detected = false)
    {
        _diagnosticBusy = busy;
        _hotspotDetected = detected;
        HotspotDiagnostic.Text = detail;
        HotspotDiagnosisPanel.IsVisible = detail.Length > 0;
        BtnCloseDiagnosis.IsEnabled = !busy;
        UpdateSharingControls();
    }

    private void OnCloseDiagnosis(object? sender, RoutedEventArgs e)
    {
        if (!_diagnosticBusy) SetHotspotDiagnostic("", false);
    }

    private void OnDiagnoseHotspot(object? sender, RoutedEventArgs e)
    {
        if (BtnDiagnoseHotspot.IsEnabled && !_appCt.IsCancellationRequested) HotspotDiagnosticRequested?.Invoke();
    }

    private void OnRetryGateway(object? sender, RoutedEventArgs e)
    {
        if (BtnRetryGateway.IsVisible && ToggleGateway.IsEnabled) ToggleGateway.IsChecked = true;
    }

    private void OnHotspotSettings(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:network-mobilehotspot") { UseShellExecute = true });
        }
        catch (Exception)
        {
            ShowFeedback("请在 Windows「设置」的「网络和 Internet」中打开「移动热点」。", true);
        }
    }

    public void SetGatewayState(GatewayState state)
    {
        if (state.Busy && !_diagnosticBusy) HotspotDiagnosisPanel.IsVisible = false;
        _gateway = state;
        var rejected = _editingGateway && !state.Busy;
        if (!state.Enabled) _gatewayEditError = null;
        else if (rejected) _gatewayEditError = state.Detail;
        UpdateLoopHeading();
        GatewayStatus.Text = state.Status;
        GatewayStatus.Classes.Set("good", state.Enabled && !state.Busy && !rejected);
        GatewayStatus.Classes.Set("warning", rejected || state.Busy || (!state.Enabled && (state.Pending || state.Detail.Length > 0)));
        GatewayDetail.Text = state.Detail;
        GatewayDevices.Text = state.Enabled ? state.Devices.ToString() : "—";
        GatewayConnections.Text = state.Enabled ? state.Connections.ToString() : "—";
        GatewayUpload.Text = state.Enabled ? FormatBytes(state.Upload) : "—";
        GatewayDownload.Text = state.Enabled ? FormatBytes(state.Download) : "—";
        if (rejected && !_sendingGateway) RestoreGatewayOptions();
        else UpdateSharingControls();
    }

    // Only the host knows if the worker accepted the new policy. Keep the full
    // selection here, including hidden node and UDP choices when proxy is off.
    public void CommitGatewayOptions(GatewayOptions options)
    {
        _appliedGateway = options;
        _gatewayEditError = null;
        _editingGateway = false;
    }

    private void RestoreGatewayOptions()
    {
        if (!_editingGateway || _gateway.Busy) return;
        _editingGateway = false;
        LoadGatewayOptions(_appliedGateway);
    }

    // Loading the outlet policy must never start sharing. Keep the proxy draft
    // while disabled so that turning it back on restores the user's selections.
    public GatewayOptions CurrentGatewayOptions => new(
        Aggregate: ToggleGatewayAggregate.IsChecked == true,
        UseProxy: ToggleGatewayProxy.IsChecked == true,
        StrictUdp: ComboGatewayUdp.SelectedIndex == 1,
        Node: _gatewayNode,
        Global: ComboGatewayMode.SelectedIndex == 1);

    public void LoadGatewayOptions(GatewayOptions options)
    {
        _syncingGateway = true;
        try
        {
            ToggleGatewayAggregate.IsChecked = options.Aggregate;
            ToggleGatewayProxy.IsChecked = options.UseProxy;
            ComboGatewayMode.SelectedIndex = options.Global ? 1 : 0;
            ComboGatewayUdp.SelectedIndex = options.StrictUdp ? 1 : 0;
            _gatewayNode = options.Node ?? "";
            BindGatewayNodes();
        }
        finally { _syncingGateway = false; }
        UpdateSharingControls();
    }

    public void SetGatewayNodes(IReadOnlyList<string> nodes)
    {
        if (_gatewayNodes.SequenceEqual(nodes, StringComparer.Ordinal)) return;
        _syncingGateway = true;
        try
        {
            _gatewayNodes = nodes.ToArray();
            BindGatewayNodes();
        }
        finally { _syncingGateway = false; }
        UpdateSharingControls();
    }

    private void BindGatewayNodes()
    {
        // The hotspot worker can load the subscription even with the desktop
        // proxy off. It validates the saved choice before forwarding any data.
        string[] choices = _gatewayNodes.Length == 0 && _gatewayNode.Length != 0
            ? ["自动选择", _gatewayNode] : ["自动选择", .. _gatewayNodes];
        ComboGatewayNode.ItemsSource = choices;
        ComboGatewayNode.SelectedIndex = _gatewayNode.Length == 0 ? 0 : Array.IndexOf(choices, _gatewayNode, 1);
        ToolTip.SetTip(ComboGatewayNode, ComboGatewayNode.SelectedItem);
    }

    private void OnGatewaySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _syncingGateway) return;
        if (sender is ComboBox { SelectedIndex: < 0 }) return;
        if (sender == ComboGatewayNode && ComboGatewayNode.SelectedItem is string selected)
        {
            _gatewayNode = ComboGatewayNode.SelectedIndex == 0 ? "" : selected;
            ToolTip.SetTip(ComboGatewayNode, selected);
        }
        OnGatewayOptionChanged(sender, e);
    }

    private void OnGatewayOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _syncingGateway || _appCt.IsCancellationRequested) return;
        UpdateSharingControls();
        if (!_gateway.Enabled || !GatewayOptionsPanel.IsEnabled || _sendingGateway ||
            (ToggleGatewayProxy.IsChecked == true && ComboGatewayNode.SelectedIndex < 0)) return;

        var options = EffectiveOptions(CurrentGatewayOptions);
        if (options == EffectiveOptions(_appliedGateway)) return;
        _editingGateway = true;
        _sendingGateway = true;
        try { GatewayRequested?.Invoke(options); }
        finally
        {
            _sendingGateway = false;
            // A rejected request may return synchronously inside IsCheckedChanged.
            // Let Avalonia finish moving the switch before restoring its position.
            if (_editingGateway && !_gateway.Busy)
                Avalonia.Threading.Dispatcher.UIThread.Post(RestoreGatewayOptions);
        }
    }

    private void UpdateSharingControls()
    {
        if (!_sendingGateway)
        {
            _syncingGateway = true;
            try { ToggleGateway.IsChecked = _gateway.Enabled; }
            finally { _syncingGateway = false; }
        }

        var busy = _gateway.Busy || _diagnosticBusy || _editingGateway;
        var restore = !_gateway.Enabled && _gateway.Pending;
        // Keep recovery for unfinished sessions from earlier releases.
        var recoveryOnly = !_hostAvailable && _allowRecovery && (restore || _gateway.Busy);
        if (recoveryOnly && !Page4.IsVisible) SelectPage(4);
        IsEnabled = _hostAvailable || recoveryOnly;
        var useProxy = ToggleGatewayProxy.IsChecked == true;
        var missingNode = (useProxy || _gateway.Enabled) && ComboGatewayNode.SelectedIndex < 0;
        var canSubmit = _hostAvailable && !busy && !restore && !missingNode;
        ToggleGateway.IsEnabled = _gateway.Enabled ? _hostAvailable && !busy : canSubmit;
        GatewayHint.Text = _gateway.Enabled
            ? "手机连上热点即可使用。仅转发 IPv4 的 TCP、UDP 和 DNS，其他流量可能直连。"
            : HotspotDiagnosisPanel.IsVisible && _hotspotDetected
                ? "Windows 热点已开启。打开此开关即可使用下方出口，关闭后保留系统热点。"
                : "在此开启，手机连上热点即可使用。在 Windows 设置中开启则为普通热点。";
        GatewayMessage.IsVisible = restore || !string.IsNullOrWhiteSpace(_gateway.Detail);
        BtnDiagnoseHotspot.IsEnabled = !busy;
        BtnHotspotSettings.IsEnabled = !busy;
        BtnRetryGateway.IsVisible = !_gateway.Enabled && !restore && !_gateway.Busy && _gateway.Detail.Length > 0;
        BtnRetryGateway.IsEnabled = canSubmit;
        BtnRestoreGateway.IsVisible = restore;
        BtnRestoreGateway.IsEnabled = !busy;
        GatewayOptionsPanel.IsEnabled = _hostAvailable && !busy && !restore;
        // A removed subscription node must not leave a direct session showing
        // an enabled proxy. Allow choosing a replacement or turning proxy off.
        ToggleGatewayProxy.IsEnabled = useProxy || !missingNode;
        ToggleGatewayAggregate.IsEnabled = !_gateway.Enabled || !useProxy || !missingNode;
        ComboGatewayMode.IsEnabled = ComboGatewayUdp.IsEnabled = !_gateway.Enabled || !missingNode;
        var mode = !_appliedGateway.UseProxy ? "直连" : _appliedGateway.Global ? "全局代理" : "规则代理";
        // Regular counter refreshes replace the status row. Keep the reason for
        // rejecting a policy visible until the next success or session end.
        GatewayPolicyHint.Classes.Set("warning", _gatewayEditError != null && !_editingGateway);
        GatewayPolicyHint.Text = !_gateway.Enabled ? "独立于电脑的聚合和代理开关。"
            : _editingGateway ? "正在更新热点出口…"
            : _gatewayEditError != null ? $"上次修改未生效，仍为{mode}。" + (_gatewayEditError == _gateway.Detail ? "" : _gatewayEditError)
            : missingNode && useProxy ? $"当前为{mode}，请重新选择节点。"
            : $"当前为{mode}，修改后立即生效，热点可能短暂重连。";
        GatewayProxyOptions.IsVisible = useProxy || missingNode;
        GatewayNodeWarning.IsVisible = missingNode || (useProxy && _gatewayNodes.Length == 0);
        GatewayNodeWarningText.Text = missingNode
            ? useProxy ? "原节点已不在列表中，请重新选择。" : "原节点已移除。如需开启热点代理，请先选择节点。"
            : _gatewayNode.Length == 0
                ? "开启时将从已导入的订阅中自动选择节点。"
                : "开启时将从已导入的订阅中核对所选节点。";
        var modeHint = ComboGatewayMode.SelectedIndex == 1
            ? "全局模式跳过国内直连规则。"
            : "规则模式使用「分流规则」中的国内直连设置。";
        var udpHint = ComboGatewayUdp.SelectedIndex == 1
            ? "节点不支持 UDP 时，阻止需代理的 UDP 流量，部分游戏或通话可能无法使用。"
            : "节点不支持 UDP 时，允许这部分流量直连。";
        GatewayUdpHint.IsVisible = useProxy;
        GatewayUdpHint.Text = modeHint + udpHint;
    }

    private static GatewayOptions EffectiveOptions(GatewayOptions options) =>
        options.UseProxy ? options : new GatewayOptions(Aggregate: options.Aggregate);

    private void OnGatewayChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _syncingGateway || _appCt.IsCancellationRequested) return;
        var enable = ToggleGateway.IsChecked == true;
        // A synchronous IsChecked reversal from inside IsCheckedChanged leaves
        // Avalonia's switch thumb on the wrong side after a failed request.
        _sendingGateway = true;
        try
        {
            if (enable != _gateway.Enabled && ToggleGateway.IsEnabled)
                GatewayRequested?.Invoke(enable ? EffectiveOptions(CurrentGatewayOptions) : null);
        }
        finally
        {
            _sendingGateway = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateSharingControls);
        }
    }

    private void OnRestoreGateway(object? sender, RoutedEventArgs e)
    {
        if (!_appCt.IsCancellationRequested && !_gateway.Enabled && _gateway.Pending && !_gateway.Busy)
            GatewayRequested?.Invoke(null);
    }

    private void UpdateNodesHintText()
    {
        NodesHintText.Text = _lastAutoNodeCount > 0
            ? $"共 {_nodes.Count} 项，含自动选择与 {_lastAutoNodeCount} 个节点。点击节点切换出口。"
            : "点击节点切换出口。";
    }

    private void HandleMainNicChanged(string newMain)
    {
        if (string.Equals(_mainNic, newMain, StringComparison.Ordinal))
            return;

        _mainNic = newMain;
        if (_nodes.Count > 0) ResetMeasurements();
        UpdateNodesHintText();
        if (_canUseProxyNodes && _refreshNodesRequested is not null)
            _ = _refreshNodesRequested();
    }

    internal static string DescribeTun(ProxyStatusDto status)
    {
        if (!status.Tun) return status.TunNow ? "仍在运行，待关闭" : "已关闭";
        return status.TunHealth switch
        {
            "healthy" => "虚拟网卡和路由正常",
            "checking" => "正在检测虚拟网卡和路由",
            "offline" => "上游网络未就绪",
            "degraded" => "虚拟网卡或路由异常，正在复查",
            "recovering" => "正在恢复虚拟网卡和路由",
            "failed" => "自动恢复失败，请检查代理内核日志",
            "off" => "待开启",
            _ => status.TunNow ? "已启用，运行状态未确认" : "已请求开启，运行状态未确认"
        };
    }

    public void UpdateProxyStatus(ProxyStatusDto status)
    {
        _isSyncingUi = true;
        try
        {
            ToggleLinkAggregation.IsChecked = status.LinkAggregation;
            ToggleNetworkProxy.IsChecked = status.NetworkProxy;
            TogglePinProxy.IsChecked = status.PinProxy;
            var path = status.PinProxy ? "固定主网卡" : status.LinkAggregation ? "聚合出口" : "主网卡";
            QualityHint.Text = $"测速与自动选优均使用{path}。首次 HTTPS 请求包含建连耗时，随后 3 次请求取中位数。";
            ToggleCnDomain.IsChecked = status.CnDomain;
            ToggleCnIp.IsChecked = status.CnIp;
            ToggleCnAggregate.IsChecked = status.CnAggregate;
            ToggleWindowsDirect.IsChecked = status.WindowsDirect;
            ToggleWindowsUpdate.IsChecked = status.WindowsUpdateAggregate;
            _desktopTun = status.TunNow && status.Running;
            UpdateLoopHeading();
            PinProxyWarning.IsVisible = status.WaitingForPrimary;
            if (_waitingForPrimary != status.WaitingForPrimary)
            {
                _waitingForPrimary = status.WaitingForPrimary;
                BtnRefreshNodes.IsEnabled = !_waitingForPrimary && !_isProxyMutating;
            }
            _canApplyProxy = status.Running && status.ApiReady;
            _lastElevated = status.Elevated;
            CheckSystemProxy.IsChecked = status.SystemProxy;
            CheckSystemProxy.IsEnabled = !_isProxyMutating && (_canApplyProxy || status.SystemProxy || status.SystemProxyNow);
            CheckTun.IsChecked = status.Tun;
            CheckTun.IsEnabled = !_isProxyMutating && status.Elevated && (_canApplyProxy || status.Tun);
            ToolTip.SetTip(CheckTun, !status.Elevated ? "需要管理员" : !_canApplyProxy
                ? "请先启动代理内核并等待 API 就绪" : "切换 TUN 虚拟网卡模式");
            static string Describe(bool requested, bool actual)
                => requested == actual ? (actual ? "已开启" : "已关闭")
                    : requested ? "待开启" : "仍在运行，待关闭";
            var tun = DescribeTun(status);
            TunAdminHint.Text = status.Tun || status.TunNow
                ? tun + (status.Elevated ? "" : " · 需要管理员权限")
                : status.Elevated ? "通过虚拟网卡转发流量" : "需要管理员权限";
            TunAdminHint.Classes.Set("good", status.Tun && status.TunHealth == "healthy");
            TunAdminHint.Classes.Set("warning", status.Tun && status.TunHealth is "degraded" or "recovering");
            TunAdminHint.Classes.Set("problem", status.Tun && status.TunHealth == "failed");
            EffectiveSettingsText.Text =
                $"系统代理{Describe(status.SystemProxy, status.SystemProxyNow)} · TUN {tun}" +
                (string.Equals(status.Mode, status.ModeNow, StringComparison.OrdinalIgnoreCase)
                    ? "" : $" · 分流模式 {status.Mode} 待生效");

            var modeIndex = status.Mode?.ToLowerInvariant() switch
            {
                "global" => 1,
                "direct" => 2,
                _ => 0
            };
            _lastModeIndex = modeIndex;
            if (ComboMode.SelectedIndex != modeIndex)
                ComboMode.SelectedIndex = modeIndex;
            BypassGlobalModeWarning.IsVisible = string.Equals(status.Mode, "global", StringComparison.OrdinalIgnoreCase);

            _subscriptionConfigured = status.SubscriptionConfigured;
            TxtSubscriptionUrl.PlaceholderText = _subscriptionConfigured
                ? $"已保存订阅 {status.SubscriptionHost}，输入新地址可替换"
                : "请输入 Clash 订阅地址 URL…";
            BtnRefreshSub.IsEnabled = !_isProxyMutating && _subscriptionConfigured;

            if (status.BypassProcesses is not null)
            {
                var serverBypassText = string.Join(Environment.NewLine, status.BypassProcesses);
                if (!_isProxyMutating && !_isBypassDirty && !TxtBypassProcesses.IsFocused &&
                    !string.Equals(_lastServerBypassText, serverBypassText, StringComparison.Ordinal))
                {
                    TxtBypassProcesses.Text = serverBypassText;
                    _lastServerBypassText = serverBypassText;
                }
            }
        }
        finally
        {
            _isSyncingUi = false;
        }

        var statusMainNic = string.Equals(status.MainNic, "wifi", StringComparison.OrdinalIgnoreCase) ? "wifi" : "ethernet";
        _canUseProxyNodes = _canApplyProxy && status.NetworkProxy && !_waitingForPrimary;
        HandleMainNicChanged(statusMainNic);
        // Expire visible rows even when the provider snapshot is temporarily unavailable.
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var item in _nodes) item.ExpireQuality(now);
        if (!_canUseProxyNodes)
        {
            ClearProxyNodes(_waitingForPrimary ? "主网卡不可用，代理节点已暂停。"
                : status.Running && !status.NetworkProxy ? "网络代理未开启（当前仅启用链路聚合，无需选择代理节点）"
                : DefaultEmptyNodesHint);
        }
        else if (_nodes.Count == 0)
        {
            EmptyNodesText.Text = DefaultEmptyNodesHint;
            EmptyNodesText.IsVisible = true;
        }
        UpdateTestDelayButtonState();

        KernelRunningText.Text = status.Running ? "●  代理内核运行中" : "●  代理内核未启动";
        KernelRunningText.Classes.Set("good", status.Running);
        KernelStateValue.Text = status.Running ? "运行中" : "已停止";
        ApiReadyText.Text = status.ApiReady ? "API 就绪" : "API 初始化中";
        ApiReadyText.IsVisible = status.Running;
        ApiReadyText.Classes.Set("good", status.ApiReady);
        SystemHint.Text = _canApplyProxy ? "将系统代理指向本机代理端口" : "需先开启网络代理或链路聚合";
        if (_waitingForPrimary)
        {
            NodeTitle.Text = "代理节点已暂停";
            NodeDetail.Text = "主网卡不可用，正在等待恢复。";
        }
        else if (!_canUseProxyNodes || _nodes.Count == 0)
        {
            NodeTitle.Text = status.NetworkProxy ? "等待代理节点" : "网络代理未开启";
            NodeDetail.Text = status.NetworkProxy ? "请检查订阅或导入配置" : "开启后可选择节点";
        }

        KernelPidValue.Text = status.Pid > 0 ? status.Pid.ToString() : "—";
        KernelModeValue.Text = string.IsNullOrWhiteSpace(status.ModeNow) ? "—" : status.ModeNow;
        KernelPortValue.Text = status.ProxyPort > 0 ? $"{status.ProxyPort} / {status.ApiPort}" : "—";

        if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            KernelLastErrorText.Text = $"内核错误：{status.LastError}";
            KernelLastErrorText.IsVisible = true;
        }
        else
        {
            KernelLastErrorText.IsVisible = false;
        }

        if (!string.IsNullOrWhiteSpace(status.RulesWarning))
        {
            KernelRulesWarningText.Text = $"分流规则提示：{status.RulesWarning}";
            KernelRulesWarningText.IsVisible = true;
        }
        else
        {
            KernelRulesWarningText.IsVisible = false;
        }

        // Source & import
        var isImported = !string.IsNullOrWhiteSpace(status.ImportName);
        SourceSummaryText.Text = isImported
            ? $"来源：导入 ({status.ImportName}) · 节点数：{status.NodeCount}"
            : $"来源：订阅 · 节点数：{status.NodeCount}";
        ImportStatusText.Text = isImported
            ? $"已导入：{status.ImportName}（共 {status.NodeCount} 个节点）"
            : $"当前使用订阅节点（共 {status.NodeCount} 个节点）";

        // Traffic & expiry
        TrafficUploadText.Text = FormatBytes(status.Upload);
        TrafficDownloadText.Text = FormatBytes(status.Download);
        var used = status.Upload + status.Download;
        if (status.Total > 0)
        {
            TrafficTotalText.Text = $"{FormatBytes(used)} / {FormatBytes(status.Total)}";
            var pct = Math.Clamp((double)used / status.Total * 100.0, 0, 100);
            TrafficProgressBar.Value = pct;
        }
        else
        {
            TrafficTotalText.Text = $"{FormatBytes(used)} / —";
            TrafficProgressBar.Value = 0;
        }

        var expireStr = status.Expire is > 0 and <= 253402300799L
            ? DateTimeOffset.FromUnixTimeSeconds(status.Expire).ToLocalTime().ToString("yyyy-MM-dd")
            : "—";
        var updatedStr = string.IsNullOrWhiteSpace(status.UpdatedAt) ? "—" : status.UpdatedAt;
        TrafficExpireText.Text = $"到期 {expireStr} · 更新 {updatedStr}";
    }

    private void ClearProxyNodes(string emptyMessage)
    {
        _nodes.Clear();
        _measurementFloor = 0;
        _lastAutoNodeCount = 0;
        CurrentNodeBadgeText.Text = "当前：—";
        NodesHintText.Text = _waitingForPrimary
            ? "主网卡恢复后可继续选择节点和测速。"
            : "点击任意节点即可切换 proxy-select 当前出口";
        EmptyNodesText.Text = emptyMessage;
        EmptyNodesText.IsVisible = true;
    }

    private void ResetMeasurements()
    {
        _measurementFloor = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var item in _nodes) item.ApplyQuality(null, 0, _isTestingDelay ? "排队中" : null);
    }

    private void UpdateTestDelayButtonState()
    {
        BtnTestDelay.IsEnabled = !_isProxyMutating && !_isTestingDelay && _canUseProxyNodes;
    }

    private void SetProxyMutationBusy(bool busy)
    {
        _isProxyMutating = busy;
        UpdateRuleControls();
        ToggleLinkAggregation.IsEnabled = !busy;
        ToggleNetworkProxy.IsEnabled = !busy;
        TogglePinProxy.IsEnabled = !busy;
        CheckSystemProxy.IsEnabled = !busy && (_canApplyProxy || CheckSystemProxy.IsChecked == true);
        CheckTun.IsEnabled = !busy && _lastElevated && (_canApplyProxy || CheckTun.IsChecked == true);
        ComboMode.IsEnabled = !busy;
        TxtBypassProcesses.IsEnabled = !busy;
        BtnSaveBypassProcesses.IsEnabled = !busy;
        TxtSubscriptionUrl.IsEnabled = !busy;
        BtnSaveSubscribe.IsEnabled = !busy;
        BtnRefreshSub.IsEnabled = !busy && _subscriptionConfigured;
        BtnImportClash.IsEnabled = !busy;
        BtnRefreshNodes.IsEnabled = !busy && !_waitingForPrimary;
        NodesItemsControl.IsEnabled = !busy && !_isSwitchingNode;
        UpdateTestDelayButtonState();
    }

    public void SetRuleDataStatus(string domains, string addresses, string updated, bool busy)
    {
        RuleDomainStatus.Text = domains;
        RuleIpStatus.Text = addresses;
        RuleUpdatedText.Text = updated;
        _ruleDataBusy = busy;
        UpdateRuleControls();
    }

    private void UpdateRuleControls()
    {
        WindowsCard.IsEnabled = DomesticOptions.IsEnabled = BtnUpdateRuleData.IsEnabled = BtnRestoreRuleData.IsEnabled =
            !_isProxyMutating && !_ruleDataBusy;
    }

    private void OnRuleDataClick(object? sender, RoutedEventArgs e)
    {
        if (_appCt.IsCancellationRequested || sender is not Button { IsEffectivelyEnabled: true }) return;
        RuleDataRequested?.Invoke(sender == BtnRestoreRuleData);
    }

    private void UpdateLoopHeading() => LoopHeading.Text = "TUN 内核防回环 · " +
        (_desktopTun && _gateway.Enabled ? "电脑与热点" : _desktopTun ? "电脑" : _gateway.Enabled ? "热点" : "待命");

    public void SetLoopStatus(long blocked, long lastUnix)
    {
        LoopStatus.Text = $"今日拦截 {blocked:N0} 次" + (lastUnix is > 0 and < 253402214400
            ? $"　最近一次 {DateTimeOffset.FromUnixTimeSeconds(lastUnix).ToLocalTime():HH:mm:ss}" : "");
    }

    public void SetRouteTraffic(long direct, long proxied)
    {
        RouteDirectText.Text = FormatBytes(direct);
        RouteProxiedText.Text = FormatBytes(proxied);
        var total = (double)direct + proxied;
        var hasTraffic = direct >= 0 && proxied >= 0 && total > 0;
        var percent = hasTraffic ? direct / total * 100 : 0;
        RouteRatioText.Text = hasTraffic ? $"{percent:0.#}%" : "—";
        RouteRatioBar.Value = percent;
    }

    private async void OnRuleOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi || _api is null || _appCt.IsCancellationRequested ||
            sender is not ToggleSwitch option || !option.IsEffectivelyEnabled) return;
        var enabled = option.IsChecked == true;
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            var updated = await _api.UpdateProxySettingsAsync(
                cnDomain: option == ToggleCnDomain ? enabled : null,
                cnIp: option == ToggleCnIp ? enabled : null,
                cnAggregate: option == ToggleCnAggregate ? enabled : null,
                windowsDirect: option == ToggleWindowsDirect ? enabled : null,
                windowsUpdateAggregate: option == ToggleWindowsUpdate ? enabled : null,
                ct: _appCt);
            _markMutation?.Invoke();
            UpdateProxyStatus(updated);
            ShowFeedback("已保存分流设置。", false);
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _isSyncingUi = true;
            try { option.IsChecked = !enabled; }
            finally { _isSyncingUi = false; }
            ShowFeedback($"保存分流设置失败：{ex.Message}", true);
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
        if (_refreshStatusRequested is not null && !_appCt.IsCancellationRequested)
            await _refreshStatusRequested();
    }

    private void ShowBypassFeedback(string message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            BypassFeedbackText.IsVisible = false;
            return;
        }

        BypassFeedbackText.Classes.Set("problem", isError);
        BypassFeedbackText.Classes.Set("good", !isError);
        BypassFeedbackText.Text = message;
        BypassFeedbackText.IsVisible = true;
    }

    private void OnBypassProcessesTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi) return;
        var current = TxtBypassProcesses.Text ?? string.Empty;
        _isBypassDirty = !string.Equals(current, _lastServerBypassText ?? string.Empty, StringComparison.Ordinal);
        ShowBypassFeedback(string.Empty, false);
    }

    public void UpdateProxyNodes(ProxyNodesSnapshot snapshot)
    {
        if (!_canUseProxyNodes)
            return;

        var snapshotMainNic = string.Equals(snapshot.MainNic, "wifi", StringComparison.OrdinalIgnoreCase) ? "wifi" : "ethernet";
        if (!string.Equals(snapshotMainNic, _mainNic, StringComparison.Ordinal))
            return;

        CurrentNodeBadgeText.Text = string.IsNullOrWhiteSpace(snapshot.CurrentNode)
            ? "当前：—"
            : snapshot.CurrentNode == "proxy-auto" ? "当前使用自动选优" : $"当前使用 {snapshot.CurrentNode}";

        NodeTitle.Text = string.IsNullOrWhiteSpace(snapshot.CurrentNode) ? "未选择节点" :
            snapshot.CurrentNode == "proxy-auto" ? "自动选优" : snapshot.CurrentNode;
        NodeDetail.Text = snapshot.CurrentNode == "proxy-auto" && snapshot.AutoCurrentNode.Length > 0
            ? $"当前使用 {snapshot.AutoCurrentNode}" : $"共 {snapshot.SelectNodes.Count} 个可选出口";
        _lastAutoNodeCount = snapshot.AutoNodes.Count;
        var existingByName = _nodes.ToDictionary(n => n.Name, StringComparer.Ordinal);
        var orderChanged = _nodes.Count != snapshot.SelectNodes.Count;
        if (!orderChanged)
        {
            for (var i = 0; i < snapshot.SelectNodes.Count; i++)
            {
                if (!string.Equals(_nodes[i].Name, snapshot.SelectNodes[i], StringComparison.Ordinal))
                {
                    orderChanged = true;
                    break;
                }
            }
        }

        if (orderChanged)
        {
            _nodes.Clear();
            foreach (var name in snapshot.SelectNodes)
            {
                var item = existingByName.TryGetValue(name, out var prev) ? prev : new ProxyNodeItem(name);
                _nodes.Add(item);
            }
        }

        UpdateNodesHintText();

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var item in _nodes)
        {
            item.IsActive = string.Equals(item.Name, snapshot.CurrentNode, StringComparison.Ordinal);

            if (item.IsAutoGroup)
            {
                item.Subtitle = string.IsNullOrWhiteSpace(snapshot.AutoCurrentNode)
                    ? "综合延迟与稳定性选优"
                    : $"当前使用 {snapshot.AutoCurrentNode}";
            }
            else
            {
                item.Subtitle = string.Empty;
            }

            var key = item.IsAutoGroup ? snapshot.AutoCurrentNode : item.Name;
            snapshot.Quality.TryGetValue(key, out var quality);
            if (quality?.At < _measurementFloor) quality = null;
            item.ApplyQuality(quality, now, _isTestingDelay ? "测量中" : null);
        }

        EmptyNodesText.Text = DefaultEmptyNodesHint;
        EmptyNodesText.IsVisible = _nodes.Count == 0;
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
        FeedbackText.Text = message;
        FeedbackBanner.IsVisible = true;
    }

    private async void OnLinkAggregationChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi || _api is null || ToggleLinkAggregation is null || _appCt.IsCancellationRequested) return;
        var enabled = ToggleLinkAggregation.IsChecked == true;
        var previous = !enabled;
        if (_isProxyMutating)
        {
            _isSyncingUi = true;
            try { ToggleLinkAggregation.IsChecked = previous; }
            finally { _isSyncingUi = false; }
            return;
        }
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            var updated = await _api.UpdateProxySettingsAsync(linkAggregation: enabled, ct: _appCt);
            _markMutation?.Invoke();
            ShowFeedback($"链路聚合已{(enabled ? "开启" : "关闭")}（内核重启约 1~2 秒）", false);
            UpdateProxyStatus(updated);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _isSyncingUi = true;
            try
            {
                ToggleLinkAggregation.IsChecked = previous;
            }
            finally
            {
                _isSyncingUi = false;
            }
            ShowFeedback($"切换链路聚合失败：{ex.Message}", true);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
    }

    private async void OnNetworkProxyChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi || _api is null || ToggleNetworkProxy is null || _appCt.IsCancellationRequested) return;
        var enabled = ToggleNetworkProxy.IsChecked == true;
        var previous = !enabled;
        if (_isProxyMutating)
        {
            _isSyncingUi = true;
            try { ToggleNetworkProxy.IsChecked = previous; }
            finally { _isSyncingUi = false; }
            return;
        }
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            var updated = await _api.UpdateProxySettingsAsync(networkProxy: enabled, ct: _appCt);
            _markMutation?.Invoke();
            ShowFeedback($"网络代理已{(enabled ? "开启" : "关闭")}（内核重启约 1~2 秒）", false);
            UpdateProxyStatus(updated);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _isSyncingUi = true;
            try
            {
                ToggleNetworkProxy.IsChecked = previous;
            }
            finally
            {
                _isSyncingUi = false;
            }
            ShowFeedback($"切换网络代理失败：{ex.Message}", true);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
    }

    private async void OnPinProxyChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi || _api is null || _isProxyMutating || _appCt.IsCancellationRequested) return;
        var enabled = TogglePinProxy.IsChecked == true;
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            var updated = await _api.UpdateProxySettingsAsync(pinProxy: enabled, ct: _appCt);
            _markMutation?.Invoke();
            UpdateProxyStatus(updated);
            ShowFeedback(updated.PinProxy ? "已保存，代理节点固定使用主网卡。" : "已取消代理固定主网卡。", false);
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _isSyncingUi = true;
            try { TogglePinProxy.IsChecked = !enabled; }
            finally { _isSyncingUi = false; }
            ShowFeedback($"保存代理固定主网卡设置失败：{ex.Message}", true);
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
        if (_refreshStatusRequested is not null && !_appCt.IsCancellationRequested)
            await _refreshStatusRequested();
    }

    private async void OnSystemProxyChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi || _api is null || CheckSystemProxy is null || _appCt.IsCancellationRequested) return;
        var enabled = CheckSystemProxy.IsChecked == true;
        var previous = !enabled;
        if (_isProxyMutating)
        {
            _isSyncingUi = true;
            try { CheckSystemProxy.IsChecked = previous; }
            finally { _isSyncingUi = false; }
            return;
        }
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            if (enabled && !await Confirm.AskAsync(this, "启用系统代理", "将修改 Windows 系统代理设置，使用系统代理的应用会通过本机代理端口连接。", "启用"))
            {
                _isSyncingUi = true;
                try { CheckSystemProxy.IsChecked = previous; }
                finally { _isSyncingUi = false; }
                return;
            }
            await _api.SetSystemProxyAsync(enabled, _appCt);
            _markMutation?.Invoke();
            ShowFeedback($"系统代理已{(enabled ? "启用" : "关闭")}", false);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _isSyncingUi = true;
            try
            {
                CheckSystemProxy.IsChecked = previous;
            }
            finally
            {
                _isSyncingUi = false;
            }
            ShowFeedback($"设置系统代理失败：{ex.Message}", true);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
    }

    private async void OnTunChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi || _api is null || CheckTun is null || _appCt.IsCancellationRequested) return;
        var enabled = CheckTun.IsChecked == true;
        var previous = !enabled;
        if (_isProxyMutating)
        {
            _isSyncingUi = true;
            try { CheckTun.IsChecked = previous; }
            finally { _isSyncingUi = false; }
            return;
        }
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            if (enabled && !await Confirm.AskAsync(this, "启用 TUN 模式", "将使用虚拟网卡转发流量，可能暂时中断已有连接。", "启用"))
            {
                _isSyncingUi = true;
                try { CheckTun.IsChecked = previous; }
                finally { _isSyncingUi = false; }
                return;
            }
            await _api.SetTunAsync(enabled, _appCt);
            _markMutation?.Invoke();
            ShowFeedback($"已提交 TUN {(enabled ? "开启" : "关闭")}请求，请查看实际状态。", false);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _isSyncingUi = true;
            try
            {
                CheckTun.IsChecked = previous;
            }
            finally
            {
                _isSyncingUi = false;
            }
            ShowFeedback($"设置 TUN 失败：{ex.Message}", true);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
    }

    private async void OnModeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingUi || _api is null || ComboMode is null || _appCt.IsCancellationRequested) return;
        if (ComboMode.SelectedItem is not ListBoxItem item || item.Tag is not string mode)
            return;

        var newIndex = ComboMode.SelectedIndex;
        var previousIndex = _lastModeIndex;
        if (_isProxyMutating)
        {
            _isSyncingUi = true;
            try { ComboMode.SelectedIndex = previousIndex; }
            finally { _isSyncingUi = false; }
            return;
        }
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            var updated = await _api.UpdateProxySettingsAsync(mode: mode, ct: _appCt);
            _lastModeIndex = newIndex;
            _markMutation?.Invoke();
            ShowFeedback(!string.Equals(mode, updated.ModeNow, StringComparison.OrdinalIgnoreCase)
                ? $"已保存模式 {mode}，等待内核生效。"
                : string.Equals(mode, "global", StringComparison.OrdinalIgnoreCase)
                    ? "已切换为 global，全局模式会跳过直连进程名单。"
                    : $"已切换为 {mode}", false);
            UpdateProxyStatus(updated);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _isSyncingUi = true;
            try
            {
                ComboMode.SelectedIndex = previousIndex;
            }
            finally
            {
                _isSyncingUi = false;
            }
            ShowFeedback($"切换模式失败：{ex.Message}", true);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
    }

    private void OnEditRulesFileClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var configDir = CoreServiceLauncher.GetConfigDirectory();
            var rulesPath = Path.Combine(configDir, "rules.txt");
            var restoredFromDefault = false;
            var missingDefaultTemplate = false;
            if (!File.Exists(rulesPath))
            {
                string? defaultPath = null;
                var exeDir = !string.IsNullOrWhiteSpace(AppContext.BaseDirectory)
                    ? Path.GetFullPath(AppContext.BaseDirectory)
                    : configDir;
                var exeDefault = Path.Combine(exeDir, "rules.default.txt");
                var cfgDefault = Path.Combine(configDir, "rules.default.txt");
                if (File.Exists(exeDefault))
                    defaultPath = exeDefault;
                else if (File.Exists(cfgDefault))
                    defaultPath = cfgDefault;

                if (defaultPath is not null)
                {
                    try
                    {
                        File.Copy(defaultPath, rulesPath, overwrite: false);
                        restoredFromDefault = true;
                    }
                    catch (IOException) when (File.Exists(rulesPath))
                    {
                        // Created concurrently by backend
                    }
                }
                else
                {
                    missingDefaultTemplate = true;
                    const string header =
                        "# 自定义分流规则（mihomo rule 语法，UTF-8，每行一条，支持 # 注释行与空行）\r\n" +
                        "# 格式：TYPE,PAYLOAD,TARGET[,no-resolve]\r\n" +
                        "# 可用目标：proxy-select / proxy-auto / dual-direct / eth-direct / wifi-direct / DIRECT / REJECT\r\n" +
                        "# 本机和私网直连由程序保留。具体规则优先于国内直连，MATCH 在国内直连之后生效。\r\n";
                    File.WriteAllText(rulesPath, header, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
            }

            Process.Start(new ProcessStartInfo(rulesPath)
            {
                UseShellExecute = true
            });
            if (missingDefaultTemplate)
            {
                ShowFeedback(
                    $"未找到默认模板 rules.default.txt，已创建仅含注释的 {rulesPath}。程序仍保留本机和私网直连规则。",
                    true);
            }
            else if (restoredFromDefault)
            {
                ShowFeedback(
                    $"rules.txt 缺失，已从默认模板 rules.default.txt 恢复并打开：{rulesPath}（保存后重新开关「链路聚合」或「网络代理」生效；使用订阅时也可点「刷新订阅」）",
                    false);
            }
            else
            {
                ShowFeedback(
                    $"已打开分流规则文件：{rulesPath}（保存后重新开关「链路聚合」或「网络代理」生效；使用订阅时也可点「刷新订阅」）",
                    false);
            }
        }
        catch (Exception ex)
        {
            ShowFeedback($"无法打开分流规则文件 rules.txt：{ex.Message}", true);
        }
    }

    private async void OnSaveBypassProcessesClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isProxyMutating || _appCt.IsCancellationRequested) return;

        var raw = TxtBypassProcesses.Text ?? string.Empty;
        var items = raw
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();

        var previousServerBypassText = _lastServerBypassText;
        SetProxyMutationBusy(true);
        BtnSaveBypassProcesses.Content = "保存中…";
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            ShowBypassFeedback(string.Empty, false);
            var updated = await _api.UpdateProxySettingsAsync(bypassProcesses: items, ct: _appCt);
            var canonicalText = updated.BypassProcesses is not null
                ? string.Join(Environment.NewLine, updated.BypassProcesses)
                : string.Join(Environment.NewLine, items);
            var changed = !string.Equals(previousServerBypassText, canonicalText, StringComparison.Ordinal);

            _isSyncingUi = true;
            try
            {
                TxtBypassProcesses.Text = canonicalText;
                _lastServerBypassText = canonicalText;
                _isBypassDirty = false;
            }
            finally
            {
                _isSyncingUi = false;
            }

            _markMutation?.Invoke();
            var msg = changed && _canUseProxyNodes
                ? "不走代理的进程列表已保存到 bypass_processes.txt（内核重启约 1~2 秒）"
                : "不走代理的进程列表已保存到 bypass_processes.txt";
            ShowFeedback(msg, false);
            ShowBypassFeedback(msg, false);
            UpdateProxyStatus(updated);
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            var errMsg = $"保存进程列表失败：{ex.Message}";
            ShowFeedback(errMsg, true);
            ShowBypassFeedback(errMsg, true);
        }
        finally
        {
            BtnSaveBypassProcesses.Content = "保存";
            SetProxyMutationBusy(false);
        }
    }

    private void OnCancelJobClick(object? sender, RoutedEventArgs e)
    {
        BtnCancelJob.IsEnabled = false;
        _jobCancellation?.Cancel();
    }

    private async Task<T> RunJobAsync<T>(Func<CancellationToken, Task<T>> action)
    {
        if (_jobCancellation is not null) throw new InvalidOperationException("请先等待当前任务完成。");
        using var job = CancellationTokenSource.CreateLinkedTokenSource(_appCt);
        _jobCancellation = job;
        BtnCancelJob.IsEnabled = BtnCancelJob.IsVisible = true;
        try
        {
            return await action(job.Token);
        }
        finally
        {
            BtnCancelJob.IsVisible = false;
            _jobCancellation = null;
        }
    }

    private async void OnSaveSubscribeClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isProxyMutating || _appCt.IsCancellationRequested) return;
        var url = TxtSubscriptionUrl.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            ShowFeedback("请输入有效的订阅地址", true);
            return;
        }

        SetProxyMutationBusy(true);
        BtnSaveSubscribe.Content = "更新中…";
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            await RunJobAsync(async ct => { await _api.SubscribeProxyAsync(url, ct); return true; });
            TxtSubscriptionUrl.Text = string.Empty;
            ResetMeasurements();
            _markMutation?.Invoke();
            ShowFeedback("订阅已保存并更新", false);
            if (_refreshStatusRequested is not null) await _refreshStatusRequested();
            if (_refreshNodesRequested is not null) await _refreshNodesRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            ShowFeedback("已取消等待代理任务，请查看最新状态。", false);
        }
        catch (Exception ex)
        {
            ShowFeedback($"保存订阅失败：{ex.Message}", true);
        }
        finally
        {
            BtnSaveSubscribe.Content = "保存并更新";
            SetProxyMutationBusy(false);
        }
    }

    private async void OnRefreshSubscribeClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isProxyMutating || _appCt.IsCancellationRequested) return;
        SetProxyMutationBusy(true);
        BtnRefreshSub.Content = "刷新中…";
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            await RunJobAsync(async ct => { await _api.RefreshSubscriptionAsync(ct); return true; });
            ResetMeasurements();
            _markMutation?.Invoke();
            ShowFeedback("订阅已刷新", false);
            if (_refreshStatusRequested is not null) await _refreshStatusRequested();
            if (_refreshNodesRequested is not null) await _refreshNodesRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            ShowFeedback("已取消等待代理任务，请查看最新状态。", false);
        }
        catch (Exception ex)
        {
            ShowFeedback($"刷新订阅失败：{ex.Message}", true);
        }
        finally
        {
            BtnRefreshSub.Content = "刷新订阅";
            SetProxyMutationBusy(false);
        }
    }

    private async void OnImportClashClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isProxyMutating || _appCt.IsCancellationRequested) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            ShowFeedback("当前窗口不支持文件选择器", true);
            return;
        }

        SetProxyMutationBusy(true);
        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 Clash 配置文件",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Clash 配置文件")
                    {
                        Patterns = ["*.yaml", "*.yml", "*.txt"]
                    },
                    FilePickerFileTypes.All
                ]
            });

            if (files.Count == 0 || _appCt.IsCancellationRequested)
                return;

            var file = files[0];
            var props = await file.GetBasicPropertiesAsync();
            if (props.Size is > (ulong)MaxImportFileBytes)
            {
                ShowFeedback("导入配置失败：文件大小超过 3 MB 限制", true);
                return;
            }

            await using var stream = await file.OpenReadAsync();
            if (stream.CanSeek && stream.Length > MaxImportFileBytes)
            {
                ShowFeedback("导入配置失败：文件大小超过 3 MB 限制", true);
                return;
            }

            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            long totalRead = 0;
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer, _appCt)) > 0)
            {
                totalRead += bytesRead;
                if (totalRead > MaxImportFileBytes)
                {
                    ShowFeedback("导入配置失败：文件大小超过 3 MB 限制", true);
                    return;
                }
                ms.Write(buffer, 0, bytesRead);
            }

            ms.Position = 0;
            using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = await reader.ReadToEndAsync(_appCt);

            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            await _api.ImportClashConfigAsync(file.Name, text, _appCt);
            ResetMeasurements();
            _markMutation?.Invoke();
            ShowFeedback($"已导入配置：{file.Name}", false);
            if (_refreshStatusRequested is not null) await _refreshStatusRequested();
            if (_refreshNodesRequested is not null) await _refreshNodesRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowFeedback($"导入配置失败：{ex.Message}", true);
        }
        finally
        {
            SetProxyMutationBusy(false);
        }
    }

    private async void OnRefreshNodesClick(object? sender, RoutedEventArgs e)
    {
        if (_refreshNodesRequested is null || _isProxyMutating || _waitingForPrimary || _appCt.IsCancellationRequested) return;
        BtnRefreshNodes.IsEnabled = false;
        try
        {
            ShowFeedback(string.Empty, false);
            await _refreshNodesRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowFeedback($"刷新节点失败：{ex.Message}", true);
        }
        finally
        {
            BtnRefreshNodes.IsEnabled = !_isProxyMutating && !_waitingForPrimary;
        }
    }

    private async void OnTestAllDelayClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isProxyMutating || !_canUseProxyNodes || _isTestingDelay || _appCt.IsCancellationRequested)
            return;

        _isTestingDelay = true;
        ResetMeasurements();
        var testedMainNic = _mainNic;
        UpdateTestDelayButtonState();
        BtnTestDelay.Content = "测速中…";
        try
        {
            ShowFeedback(string.Empty, false);
            var delays = await RunJobAsync(ct => _api.TestProxyDelayAsync(ct: ct));

            if (!string.Equals(_mainNic, testedMainNic, StringComparison.Ordinal))
            {
                ShowFeedback("测速期间出口已切换，已丢弃旧链路测速结果", false);
                return;
            }

            // Read the provider's complete samples, including failures. The job only
            // returns the medians of successful nodes and cannot describe jitter.
            if (_refreshNodesRequested is not null) await _refreshNodesRequested();
            var okCount = delays.Count(kv => kv.Value > 0);
            ShowFeedback($"测速完成，{okCount} 个节点可用，共 {_lastAutoNodeCount} 个节点", false);
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            ShowFeedback("已取消等待代理任务，请查看最新状态。", false);
        }
        catch (Exception ex)
        {
            ShowFeedback($"测速失败：{ex.Message}", true);
        }
        finally
        {
            _isTestingDelay = false;
            foreach (var item in _nodes) item.ClearPending();
            BtnTestDelay.Content = "全部测速";
            UpdateTestDelayButtonState();
        }
    }

    private async void OnNodeRowClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isProxyMutating || _isSwitchingNode || !_canUseProxyNodes || _appCt.IsCancellationRequested)
            return;
        if (sender is not Button btn || btn.Tag is not string nodeName || string.IsNullOrWhiteSpace(nodeName))
            return;

        _isSwitchingNode = true;
        SetProxyMutationBusy(true);
        try
        {
            _markMutation?.Invoke();
            ShowFeedback(string.Empty, false);
            await _api.SelectProxyNodeAsync("proxy-select", nodeName, _appCt);
            foreach (var item in _nodes)
                item.IsActive = string.Equals(item.Name, nodeName, StringComparison.Ordinal);

            CurrentNodeBadgeText.Text = nodeName == "proxy-auto" ? "当前使用自动选优" : $"当前使用 {nodeName}";
            ShowFeedback($"已切换到节点：{nodeName}", false);

            if (_refreshNodesRequested is not null)
                await _refreshNodesRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowFeedback($"切换节点失败：{ex.Message}", true);
        }
        finally
        {
            _isSwitchingNode = false;
            SetProxyMutationBusy(false);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "—";
        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;
        const double tb = gb * 1024.0;

        return bytes switch
        {
            >= (long)tb => $"{bytes / tb:0.##} TB",
            >= (long)gb => $"{bytes / gb:0.##} GB",
            >= (long)mb => $"{bytes / mb:0.##} MB",
            >= (long)kb => $"{bytes / kb:0.#} KB",
            _ => $"{bytes} B"
        };
    }
}
