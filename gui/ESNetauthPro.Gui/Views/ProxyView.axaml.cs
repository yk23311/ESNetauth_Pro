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
    private readonly Dictionary<string, int> _measuredDelays = new(StringComparer.Ordinal);
    private readonly HashSet<string> _timedOutNodes = new(StringComparer.Ordinal);

    private ApiClient? _api;
    private Func<Task>? _refreshStatusRequested;
    private Func<Task>? _refreshNodesRequested;
    private Action? _markMutation;
    private CancellationToken _appCt;

    private bool _isInitialized;
    private bool _isSyncingUi;
    private bool _isProxyMutating;
    private bool _isBypassDirty;
    private bool _lastElevated;
    private int _lastModeIndex;
    private bool _canUseProxyNodes;
    private bool _isTestingDelay;
    private bool _isSwitchingNode;
    private bool _canApplyProxy;
    private bool _subscriptionConfigured;
    private CancellationTokenSource? _jobCancellation;
    private string? _lastServerBypassText;
    private string _mainNic = "ethernet";
    private int _lastAutoNodeCount;

    public ProxyView()
    {
        InitializeComponent();
        _isInitialized = true;
        NodesItemsControl.ItemsSource = _nodes;
        BtnTestDelay.IsEnabled = false;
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
    }

    private void OnKernelDetails(object? sender, RoutedEventArgs e) => KernelDetails.IsVisible = !KernelDetails.IsVisible;

    private void OnTab(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var index)) SelectPage(index);
    }

    private void SelectPage(int index)
    {
        Button[] tabs = [Tab0, Tab1, Tab2, Tab3];
        Control[] pages = [Page0, Page1, Page2, Page3];
        for (var i = 0; i < tabs.Length; i++)
        {
            tabs[i].Classes.Set("active", i == index);
            pages[i].IsVisible = i == index;
        }
        PageScroll.Offset = default;
        FeedbackBanner.IsVisible = false;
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
        _measuredDelays.Clear();
        _timedOutNodes.Clear();
        foreach (var item in _nodes)
        {
            item.DelayMs = null;
            item.IsTimedOut = false;
        }
        UpdateNodesHintText();
        if (_canUseProxyNodes && _refreshNodesRequested is not null)
            _ = _refreshNodesRequested();
    }

    public void UpdateProxyStatus(ProxyStatusDto status)
    {
        _isSyncingUi = true;
        try
        {
            ToggleLinkAggregation.IsChecked = status.LinkAggregation;
            ToggleNetworkProxy.IsChecked = status.NetworkProxy;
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
            EffectiveSettingsText.Text =
                $"系统代理{Describe(status.SystemProxy, status.SystemProxyNow)} · TUN {Describe(status.Tun, status.TunNow)}" +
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
        _canUseProxyNodes = _canApplyProxy && status.NetworkProxy;
        HandleMainNicChanged(statusMainNic);
        if (!_canUseProxyNodes)
        {
            ClearProxyNodes(status.Running
                ? "网络代理未开启（当前仅启用链路聚合，无需选择代理节点）"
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
        TunAdminHint.Text = status.Elevated ? "通过虚拟网卡转发流量" : "需要管理员权限";
        if (!_canUseProxyNodes || _nodes.Count == 0)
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
        _measuredDelays.Clear();
        _timedOutNodes.Clear();
        _lastAutoNodeCount = 0;
        CurrentNodeBadgeText.Text = "当前：—";
        NodesHintText.Text = "点击任意节点即可切换 proxy-select 当前出口";
        EmptyNodesText.Text = emptyMessage;
        EmptyNodesText.IsVisible = true;
    }

    private void UpdateTestDelayButtonState()
    {
        BtnTestDelay.IsEnabled = !_isProxyMutating && !_isTestingDelay && _canUseProxyNodes;
    }

    private void SetProxyMutationBusy(bool busy)
    {
        _isProxyMutating = busy;
        ToggleLinkAggregation.IsEnabled = !busy;
        ToggleNetworkProxy.IsEnabled = !busy;
        CheckSystemProxy.IsEnabled = !busy && (_canApplyProxy || CheckSystemProxy.IsChecked == true);
        CheckTun.IsEnabled = !busy && _lastElevated && (_canApplyProxy || CheckTun.IsChecked == true);
        ComboMode.IsEnabled = !busy;
        TxtBypassProcesses.IsEnabled = !busy;
        BtnSaveBypassProcesses.IsEnabled = !busy;
        TxtSubscriptionUrl.IsEnabled = !busy;
        BtnSaveSubscribe.IsEnabled = !busy;
        BtnRefreshSub.IsEnabled = !busy && _subscriptionConfigured;
        BtnImportClash.IsEnabled = !busy;
        BtnRefreshNodes.IsEnabled = !busy;
        NodesItemsControl.IsEnabled = !busy && !_isSwitchingNode;
        UpdateTestDelayButtonState();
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
            : $"当前：{snapshot.CurrentNode}";

        NodeTitle.Text = string.IsNullOrWhiteSpace(snapshot.CurrentNode) ? "未选择节点" : snapshot.CurrentNode;
        NodeDetail.Text = snapshot.CurrentNode == "proxy-auto" && snapshot.AutoCurrentNode.Length > 0
            ? $"自动选择 · {snapshot.AutoCurrentNode}" : $"共 {snapshot.SelectNodes.Count} 个可选出口";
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

        foreach (var item in _nodes)
        {
            item.IsActive = string.Equals(item.Name, snapshot.CurrentNode, StringComparison.Ordinal);

            if (item.IsAutoGroup)
            {
                item.Subtitle = string.IsNullOrWhiteSpace(snapshot.AutoCurrentNode)
                    ? "自动选择最快的可用节点"
                    : $"自动选优当前指向：{snapshot.AutoCurrentNode}";
            }
            else
            {
                item.Subtitle = string.Empty;
            }

            // Fresh positive history delay from mihomo clears any sticky timeout state
            if (snapshot.HistoryDelays.TryGetValue(item.Name, out var histDelay) && histDelay > 0)
            {
                _timedOutNodes.Remove(item.Name);
                _measuredDelays[item.Name] = histDelay;
                item.IsTimedOut = false;
                item.DelayMs = histDelay;
            }
            else if (_timedOutNodes.Contains(item.Name))
            {
                item.DelayMs = null;
                item.IsTimedOut = true;
            }
            else if (_measuredDelays.TryGetValue(item.Name, out var measured) && measured > 0)
            {
                item.IsTimedOut = false;
                item.DelayMs = measured;
            }
            else
            {
                item.IsTimedOut = false;
                item.DelayMs = null;
            }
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
                        "# 警告：未找到程序目录旁的默认模板 rules.default.txt，请放回模板或手动添加私网/TUN 直连规则\r\n";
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
                    $"警告：未找到默认模板 rules.default.txt，已创建仅含注释的 {rulesPath}。本机/私网/TUN (100.64.0.0/10) 将缺少 DIRECT 直连保护，请放回 rules.default.txt 或手动补齐规则。",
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
            _measuredDelays.Clear();
            _timedOutNodes.Clear();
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
            _measuredDelays.Clear();
            _timedOutNodes.Clear();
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
            _measuredDelays.Clear();
            _timedOutNodes.Clear();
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
        if (_refreshNodesRequested is null || _isProxyMutating || _appCt.IsCancellationRequested) return;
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
            BtnRefreshNodes.IsEnabled = !_isProxyMutating;
        }
    }

    private async void OnTestAllDelayClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isProxyMutating || !_canUseProxyNodes || _isTestingDelay || _appCt.IsCancellationRequested)
            return;

        _isTestingDelay = true;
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

            var handled = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in _nodes)
            {
                if (item.IsAutoGroup) continue;
                handled.Add(item.Name);

                if (delays.TryGetValue(item.Name, out var ms) && ms > 0)
                {
                    _measuredDelays[item.Name] = ms;
                    _timedOutNodes.Remove(item.Name);
                    item.IsTimedOut = false;
                    item.DelayMs = ms;
                }
                else
                {
                    // Timed out or omitted by mihomo delay response: clear stale delay
                    _measuredDelays.Remove(item.Name);
                    _timedOutNodes.Add(item.Name);
                    item.DelayMs = null;
                    item.IsTimedOut = true;
                }
            }

            foreach (var kv in delays)
            {
                if (handled.Contains(kv.Key)) continue;
                if (kv.Value > 0)
                {
                    _measuredDelays[kv.Key] = kv.Value;
                    _timedOutNodes.Remove(kv.Key);
                }
                else
                {
                    _measuredDelays.Remove(kv.Key);
                    _timedOutNodes.Add(kv.Key);
                }
            }

            var totalCount = handled.Count > 0 ? handled.Count : delays.Count;
            var okCount = delays.Count(kv => kv.Value > 0);
            ShowFeedback($"测速完成：共 {totalCount} 个节点，{okCount} 个可用", false);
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

            CurrentNodeBadgeText.Text = $"当前：{nodeName}";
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
