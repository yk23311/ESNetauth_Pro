using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;
using ESNetauthPro.Gui.Views;

namespace ESNetauthPro.Gui;

public partial class MainWindow : Window
{
    private static readonly IBrush GreenDot = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush AmberDot = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush RedDot = new SolidColorBrush(Color.Parse("#DC2626"));

    private const int PollTimeoutThreshold = 3;

    private readonly ApiClient _api = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly SemaphoreSlim _nodesPollLock = new(1, 1);

    private long _stateVersion;
    private int _pollTickCount;
    private int _consecutivePollTimeouts;
    private int _backgroundStarted;
    private int _osCleanupRan;
    private bool _lastProxyNodesReady;
    private bool _allowImmediateClose;
    private bool _isClosePromptOpen;
    private CloseConfirmDialog? _activeCloseDialog;
    private bool _isExiting;
    private bool _isApplyingUpdate;
    private bool _hostStartFailed;
    private bool _isStartingCore;

    public bool IsExitCompleted { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        Icon = AppIconFactory.CreateIcon();

        _api.PortChanged += port =>
            Dispatcher.UIThread.Post(() => SidebarApiEndpointText.Text = $"127.0.0.1:{port}");
        SidebarApiEndpointText.Text = $"127.0.0.1:{_api.CurrentPort}";

        OverviewPage.Initialize(_api, ForceRefreshStatusAsync, MarkUserMutation, _cts.Token, RetryStartCoreAsync);
        ProxyPage.Initialize(_api, ForceRefreshStatusAsync, ForceRefreshNodesAsync, MarkUserMutation, _cts.Token);
        LogsPage.Initialize(_api, _cts.Token);
        SettingsPage.Initialize(_api, ForceRefreshStatusAsync, MarkUserMutation, _cts.Token, RequestUpdateRestartExitAsync);

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _pollTimer.Tick += async (_, _) =>
        {
            try
            {
                await OnPollTickAsync();
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                // Window closing
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Poll tick unhandled error: {ex}");
            }
        };

        Opened += (_, _) => StartBackgroundInitialization();
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        UpdateWindowStateChrome();
    }

    public void StartBackgroundInitialization()
    {
        if (Interlocked.Exchange(ref _backgroundStarted, 1) != 0)
            return;

        _ = InitializeCoreAsync();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty || change.Property == OffScreenMarginProperty)
        {
            UpdateWindowStateChrome();
        }
    }

    private void UpdateWindowStateChrome()
    {
        if (IconMaximize is null || IconRestore is null || BtnMaxRestore is null || WindowRootBorder is null)
            return;

        var isMaximized = WindowState == WindowState.Maximized;
        IconMaximize.IsVisible = !isMaximized;
        IconRestore.IsVisible = isMaximized;
        ToolTip.SetTip(BtnMaxRestore, isMaximized ? "还原" : "最大化");
        WindowRootBorder.Padding = isMaximized ? OffScreenMargin : new Thickness(0);
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaxRestoreClick(object? sender, RoutedEventArgs e)
    {
        ToggleMaximizeRestore();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowImmediateClose)
            return;

        if (_isApplyingUpdate && e.CloseReason is not (WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown))
        {
            e.Cancel = true;
            return;
        }

        if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            PerformOsShutdownCleanup();
            return;
        }

        e.Cancel = true;

        if (_isExiting || _isClosePromptOpen || _isApplyingUpdate)
            return;

        var settings = GuiSettingsService.Load();
        switch (GuiSettings.NormalizeCloseBehavior(settings.CloseBehavior))
        {
            case GuiSettings.CloseTray:
                HideToTray();
                break;
            case GuiSettings.CloseExit:
                _ = BeginGracefulExitAsync();
                break;
            default:
                _ = PromptCloseBehaviorAsync();
                break;
        }
    }

    private void HideToTray()
    {
        Hide();
    }

    private async Task PromptCloseBehaviorAsync()
    {
        if (_isClosePromptOpen || _isExiting)
            return;

        _isClosePromptOpen = true;
        try
        {
            var dialog = new CloseConfirmDialog();
            _activeCloseDialog = dialog;
            var decision = await dialog.ShowDialogAsync(this);
            _activeCloseDialog = null;

            if (decision.Action == CloseConfirmAction.Cancel)
                return;

            if (decision.RememberChoice)
            {
                var settings = GuiSettingsService.Load();
                settings.CloseBehavior = decision.Action == CloseConfirmAction.HideToTray
                    ? GuiSettings.CloseTray
                    : GuiSettings.CloseExit;
                GuiSettingsService.Save(settings, out _);
            }

            if (decision.Action == CloseConfirmAction.HideToTray)
                HideToTray();
            else if (decision.Action == CloseConfirmAction.Exit)
                await BeginGracefulExitAsync();
        }
        finally
        {
            _activeCloseDialog = null;
            _isClosePromptOpen = false;
        }
    }

    public async Task RequestGracefulExitFromTrayAsync()
    {
        if (_isExiting)
            return;

        if (_isClosePromptOpen)
        {
            if (IsVisible)
                Activate();
            _activeCloseDialog?.Activate();
            return;
        }

        await BeginGracefulExitAsync();
    }

    public async Task<(bool Exited, string? ErrorMessage)> RequestUpdateRestartExitAsync(PreparedUpdate prepared)
    {
        string? applyError = null;
        var exited = await BeginGracefulExitAsync(
            onBeforeCompleteShutdownAsync: async () =>
            {
                _isApplyingUpdate = true;
                try
                {
                    // Preload single-file assemblies & shutdown/restart methods BEFORE ESNetauth_Pro.exe is replaced.
                    UpdateService.PreloadPostApplyDependencies(prepared.DestDir);

                    ApplyUpdateResult applyResult;
                    try
                    {
                        // Host & mihomo.dll have already been stopped cleanly, releasing geoip.metadb and DLL handles.
                        applyResult = await Task.Run(() => UpdateService.ApplyPreparedUpdate(prepared));
                    }
                    catch (Exception ex)
                    {
                        UpdateService.AppendUpdateTrace(
                            prepared.DestDir,
                            "MainWindow.ApplyPreparedUpdate",
                            "Update apply failed before/during file replacement",
                            ex);
                        UpdateService.CleanupWorkDirectory(prepared.WorkDir);
                        var exDetail = UpdateService.FormatExceptionForUi(ex);
                        applyError = ex.Message.Contains("部分文件回滚失败", StringComparison.Ordinal)
                            ? $"替换程序文件失败（部分回滚失败，详见 update-trace.log）：{exDetail}"
                            : $"替换程序文件失败（已回滚，详见 update-trace.log）：{exDetail}";
                        return false;
                    }

                    // Files are now replaced on disk! Never report "替换失败/已回滚" from here on.
                    // Launch restart helper immediately (with automatic fallback if helper files failed to finalize).
                    try
                    {
                        UpdateService.LaunchRestartHelperForResult(applyResult);
                    }
                    catch (Exception ex)
                    {
                        UpdateService.AppendUpdateTrace(
                            prepared.DestDir,
                            "MainWindow.LaunchRestartHelper",
                            "Failed to launch restart helper after program files were replaced",
                            ex);
                        UpdateService.CleanupWorkDirectory(applyResult.TempWorkDir);
                        var postNote = string.IsNullOrWhiteSpace(applyResult.PostApplyWarning)
                            ? string.Empty
                            : $"\n收尾阶段告警：{applyResult.PostApplyWarning}";
                        ShowUpdateRestartWarning(
                            $"程序文件已成功更新至 v{prepared.Version}（共替换 {applyResult.ReplacedFiles.Count} 个文件），\n" +
                            $"但自动重启辅助进程启动失败：{UpdateService.FormatExceptionForUi(ex)}{postNote}\n\n" +
                            "详细诊断日志已写入程序目录下的 update-trace.log。\n" +
                            "程序将安全退出，请手动重新启动 ESNetauth_Pro 以使用新版本。");
                    }

                    return true;
                }
                finally
                {
                    _isApplyingUpdate = false;
                }
            },
            onShutdownCancelled: () => UpdateService.CleanupWorkDirectory(prepared.WorkDir));

        if (!exited && applyError is not null && !CoreServiceLauncher.IsHostRunning)
        {
            // Host was stopped before apply failed & rolled back; trigger core recovery in UI
            EnterHostStartFailedState("更新文件替换失败，核心服务已停止，请点击「重新启动核心服务」。");
        }

        return (exited, applyError);
    }

    private static void ShowUpdateRestartWarning(string message)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            const uint MbOk = 0x00000000;
            const uint MbIconWarning = 0x00000030;
            const uint MbTopMost = 0x00040000;
            _ = MessageBoxW(IntPtr.Zero, message, "ESNetauth_Pro 更新提示", MbOk | MbIconWarning | MbTopMost);
        }
        catch
        {
            // Ignore UI message box failure
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private async Task<bool> BeginGracefulExitAsync(
        Func<Task<bool>>? onBeforeCompleteShutdownAsync = null,
        Action? onShutdownCancelled = null)
    {
        if (_isExiting)
            return false;

        _isExiting = true;
        _pollTimer.Stop();

        if (!CoreServiceLauncher.IsHostRunning && _hostStartFailed)
        {
            try
            {
                if (onBeforeCompleteShutdownAsync is not null)
                {
                    var proceed = await onBeforeCompleteShutdownAsync();
                    if (!proceed)
                        return false;
                }

                IsExitCompleted = true;
                _allowImmediateClose = true;
                _cts.Cancel();

                if (Application.Current is App appImmediate)
                    appImmediate.CompleteShutdown();
                else
                    Close();
                return true;
            }
            finally
            {
                if (!IsExitCompleted)
                    _isExiting = false;
            }
        }

        try
        {
            var dialog = new ShutdownProgressDialog(async reportProgress =>
            {
                reportProgress("正在请求核心服务关闭代理/TUN 并注销会话…");
                try
                {
                    await _api.PostShutdownAsync(exit: false, timeout: TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    return (false, $"无法连接核心服务执行清理：{ex.Message}");
                }

                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    try
                    {
                        var st = await _api.GetShutdownStatusAsync(TimeSpan.FromSeconds(4));
                        if (string.Equals(st.State, "done", StringComparison.OrdinalIgnoreCase))
                        {
                            return (st.Ok, st.Message);
                        }

                        reportProgress(string.IsNullOrWhiteSpace(st.Message)
                            ? "正在关闭系统代理、TUN、代理内核并注销主/副会话…"
                            : st.Message);
                    }
                    catch (Exception ex)
                    {
                        return (false, $"查询清理状态失败：{ex.Message}");
                    }

                    await Task.Delay(250);
                }

                return (false, "等待注销结果超时（20 秒）");
            });

            var result = await dialog.RunAsync(IsVisible ? this : null);

            if (result == ShutdownDialogResult.Cancel)
            {
                onShutdownCancelled?.Invoke();
                try
                {
                    await _api.PostShutdownAsync(cancel: true, timeout: TimeSpan.FromSeconds(3));
                }
                catch
                {
                    // Ignore cancel failures
                }

                if (!_cts.IsCancellationRequested)
                    _pollTimer.Start();
                return false;
            }

            // User confirmed exit (either clean completion or "Force Exit")
            try
            {
                await _api.PostShutdownAsync(exit: true, timeout: TimeSpan.FromSeconds(3));
            }
            catch
            {
                // Backend may already be stopping or unreachable
            }

            // Stop the in-process native host thread cleanly before applying updates / shutting down GUI
            try
            {
                await CoreServiceLauncher.StopAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Bounded wait so GUI can still exit cleanly
            }

            if (onBeforeCompleteShutdownAsync is not null)
            {
                var proceed = await onBeforeCompleteShutdownAsync();
                if (!proceed)
                    return false;
            }

            IsExitCompleted = true;
            _allowImmediateClose = true;
            _cts.Cancel();

            if (Application.Current is App app)
                app.CompleteShutdown();
            else
                Close();
            return true;
        }
        finally
        {
            if (!IsExitCompleted)
            {
                _isExiting = false;
                if (!_cts.IsCancellationRequested && !_hostStartFailed && !_pollTimer.IsEnabled && CoreServiceLauncher.IsHostRunning)
                    _pollTimer.Start();
            }
        }
    }

    private async Task CompleteHostRequestedExitAsync()
    {
        if (_isExiting)
            return;

        _isExiting = true;
        _pollTimer.Stop();

        try
        {
            _activeCloseDialog?.Close();
            _activeCloseDialog = null;
        }
        catch
        {
            // Ignore close dialog teardown errors
        }

        try
        {
            await CoreServiceLauncher.StopAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Bounded wait so GUI can still exit cleanly
        }

        IsExitCompleted = true;
        _allowImmediateClose = true;
        _cts.Cancel();

        if (Application.Current is App app)
            app.CompleteShutdown();
        else
            Close();
    }

    public void PerformOsShutdownCleanup()
    {
        if (Interlocked.Exchange(ref _osCleanupRan, 1) != 0)
            return;

        _pollTimer.Stop();

        try
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(4.2));
            var cleanupTask = Task.Run(async () =>
            {
                try
                {
                    await _api.PostShutdownAsync(
                        exit: true,
                        timeout: TimeSpan.FromSeconds(2.0),
                        ct: shutdownCts.Token).ConfigureAwait(false);

                    var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3.2);
                    while (DateTimeOffset.UtcNow < deadline && !shutdownCts.IsCancellationRequested)
                    {
                        try
                        {
                            var st = await _api.GetShutdownStatusAsync(
                                TimeSpan.FromSeconds(1),
                                shutdownCts.Token).ConfigureAwait(false);
                            if (string.Equals(st.State, "done", StringComparison.OrdinalIgnoreCase))
                                break;
                        }
                        catch
                        {
                            break;
                        }

                        await Task.Delay(150, shutdownCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Best-effort HTTP shutdown during OS shutdown
                }

                // Always stop the in-process native host with bounded wait (runs fallback cleanup if HTTP did not finish)
                CoreServiceLauncher.StopSync(TimeSpan.FromSeconds(3.5));
            });
            cleanupTask.Wait(TimeSpan.FromSeconds(4.5));
        }
        catch
        {
            // Best-effort during OS shutdown
        }

        IsExitCompleted = true;
        _allowImmediateClose = true;
        _cts.Cancel();
    }

    private void MarkUserMutation()
    {
        Interlocked.Increment(ref _stateVersion);
    }

    private Task ForceRefreshStatusAsync() => PollStatusOnceAsync(force: true);

    private Task ForceRefreshNodesAsync() => PollNodesOnceAsync(force: true);

    private Task InitializeCoreAsync() => StartOrRestartCoreAsync(restart: false);

    private Task RetryStartCoreAsync() => StartOrRestartCoreAsync(restart: true);

    private async Task StartOrRestartCoreAsync(bool restart)
    {
        if (_isStartingCore || _cts.IsCancellationRequested || _isExiting)
            return;

        _isStartingCore = true;
        _hostStartFailed = false;
        _pollTimer.Stop();
        OverviewPage.SetRetryCoreState(visible: false, enabled: false);
        SetConnectionIndicator(null, "连接中…", restart ? "正在重新启动内置核心服务…" : "正在连接核心服务…");

        try
        {
            var launch = restart
                ? await CoreServiceLauncher.RestartAsync(
                    _api,
                    msg => Dispatcher.UIThread.Post(() => SetConnectionIndicator(null, "连接中…", msg)),
                    _cts.Token)
                : await CoreServiceLauncher.EnsureRunningAsync(
                    _api,
                    msg => Dispatcher.UIThread.Post(() => SetConnectionIndicator(null, "连接中…", msg)),
                    _cts.Token);

            if (_cts.IsCancellationRequested || _isExiting)
                return;

            if (launch.Connected && launch.SysStatus is not null)
            {
                _hostStartFailed = false;
                OverviewPage.SetRetryCoreState(visible: false);
                OverviewPage.ShowFeedback(string.Empty, false);

                TitleVersionText.Text = string.IsNullOrWhiteSpace(launch.SysStatus.Version)
                    ? "v—"
                    : $"v{launch.SysStatus.Version}";
                OverviewPage.UpdateSysStatus(launch.SysStatus);
                SetConnectionIndicator(true, "核心服务已连接", "核心服务已连接");

                await PollStatusOnceAsync(force: true);
                if (_lastProxyNodesReady)
                    await PollNodesOnceAsync(force: true);
                await SettingsPage.RefreshAsync();

                if (!_cts.IsCancellationRequested && !_isExiting && !_hostStartFailed)
                    _pollTimer.Start();
            }
            else
            {
                EnterHostStartFailedState(launch.Message);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            var msg = $"初始化核心服务连接失败：{ex.Message}";
            EnterHostStartFailedState(msg);
        }
        finally
        {
            _isStartingCore = false;
        }
    }

    private void EnterHostStartFailedState(string message)
    {
        _hostStartFailed = true;
        _pollTimer.Stop();
        SetConnectionIndicator(false, "启动失败", message);
        OverviewPage.ShowFeedback(message, true);
        OverviewPage.SetRetryCoreState(visible: true, enabled: true);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _pollTimer.Stop();
        _cts.Cancel();
    }

    private async Task OnPollTickAsync()
    {
        if (_cts.IsCancellationRequested || _isExiting)
            return;

        if (CoreServiceLauncher.IsHostExitRequested)
        {
            await CompleteHostRequestedExitAsync();
            return;
        }

        if (!CoreServiceLauncher.IsHostRunning)
        {
            var lastErr = CoreServiceLauncher.LastHostError;
            var msg = string.IsNullOrWhiteSpace(lastErr)
                ? "内置核心服务已停止运行，请点击右侧按钮重新启动。"
                : $"内置核心服务已停止：{lastErr}";
            EnterHostStartFailedState(msg);
            return;
        }

        _pollTickCount++;
        await PollStatusOnceAsync(force: false);

        // Poll unified proxy nodes roughly every 12 seconds (6 * 2s)
        if (_pollTickCount % 6 == 0 && _lastProxyNodesReady && !_isExiting && !_hostStartFailed)
        {
            await PollNodesOnceAsync(force: false);
        }
    }

    private async Task PollStatusOnceAsync(bool force)
    {
        if (_cts.IsCancellationRequested || _isExiting)
            return;

        if (CoreServiceLauncher.IsHostExitRequested)
        {
            await CompleteHostRequestedExitAsync();
            return;
        }

        if (!CoreServiceLauncher.IsHostRunning)
        {
            var lastErr = CoreServiceLauncher.LastHostError;
            var msg = string.IsNullOrWhiteSpace(lastErr)
                ? "内置核心服务未运行，请点击右侧按钮重新启动。"
                : $"内置核心服务未运行：{lastErr}";
            EnterHostStartFailedState(msg);
            return;
        }

        var acquired = force
            ? await WaitLockAsync(_pollLock, _cts.Token)
            : await _pollLock.WaitAsync(0);
        if (!acquired)
            return;

        try
        {
            var ct = _cts.Token;
            var startVersion = Volatile.Read(ref _stateVersion);
            var sys = await _api.GetSysStatusAsync(TimeSpan.FromSeconds(3), ct);

            _consecutivePollTimeouts = 0;
            TitleVersionText.Text = string.IsNullOrWhiteSpace(sys.Version) ? "v—" : $"v{sys.Version}";
            OverviewPage.UpdateSysStatus(sys);
            SetConnectionIndicator(true, "核心服务已连接", "核心服务已连接");

            var authTask = TryAsync(() => _api.GetAuthStatusAsync(ct));
            var wifiTask = TryAsync(() => _api.GetWifiStatusAsync(ct));
            var proxyTask = TryAsync(() => _api.GetProxyStatusAsync(ct));
            var sessionsTask = TryAsync(() => _api.GetSessionsConfigAsync(ct));

            await Task.WhenAll(authTask, wifiTask, proxyTask, sessionsTask);

            if (ct.IsCancellationRequested)
                return;

            // Drop stale status responses if a newer user operation happened during this poll
            if (Volatile.Read(ref _stateVersion) != startVersion)
                return;

            if (sessionsTask.Result is not null)
            {
                OverviewPage.UpdateSessionsConfig(sessionsTask.Result);
                ProxyPage.UpdateSessionsConfig(sessionsTask.Result);
            }

            if (authTask.Result is not null)
                OverviewPage.UpdateAuthStatus(authTask.Result);

            if (wifiTask.Result is not null)
            {
                OverviewPage.UpdateWifiStatus(wifiTask.Result);
                ProxyPage.UpdateWifiStatus(wifiTask.Result);
            }

            if (proxyTask.Result is not null)
            {
                var proxy = proxyTask.Result;
                var nodesReady = proxy.ApiReady && proxy.Running && proxy.NetworkProxy;
                var becameReady = !_lastProxyNodesReady && nodesReady;
                _lastProxyNodesReady = nodesReady;
                ProxyPage.UpdateProxyStatus(proxy);
                if (becameReady)
                    _ = PollNodesOnceAsync(force: false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Window closing
        }
        catch (OperationCanceledException)
        {
            if (CoreServiceLauncher.IsHostExitRequested)
            {
                _ = CompleteHostRequestedExitAsync();
                return;
            }
            _consecutivePollTimeouts++;
            if (_consecutivePollTimeouts >= PollTimeoutThreshold)
            {
                SetConnectionIndicator(false, "连接超时", $"核心服务响应超时（连续 {_consecutivePollTimeouts} 次）");
            }
        }
        catch (Exception ex)
        {
            if (CoreServiceLauncher.IsHostExitRequested)
            {
                _ = CompleteHostRequestedExitAsync();
                return;
            }
            if (!CoreServiceLauncher.IsHostRunning)
            {
                var lastErr = CoreServiceLauncher.LastHostError;
                var msg = string.IsNullOrWhiteSpace(lastErr)
                    ? "内置核心服务已停止运行，请点击右侧按钮重新启动。"
                    : $"内置核心服务已停止：{lastErr}";
                EnterHostStartFailedState(msg);
                return;
            }
            _consecutivePollTimeouts = 0;
            SetConnectionIndicator(false, "连接失败", $"核心服务不可达：{ex.Message}");
        }
        finally
        {
            _pollLock.Release();
        }
    }

    private async Task PollNodesOnceAsync(bool force)
    {
        if (_cts.IsCancellationRequested || _isExiting)
            return;

        var acquired = force
            ? await WaitLockAsync(_nodesPollLock, _cts.Token)
            : await _nodesPollLock.WaitAsync(0);
        if (!acquired)
            return;

        try
        {
            var ct = _cts.Token;
            var snapshot = await _api.GetProxyNodesAsync(ct);
            if (!ct.IsCancellationRequested)
                ProxyPage.UpdateProxyNodes(snapshot);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Window closing
        }
        catch
        {
            // During mihomo restarts api_ready is briefly false; keep last displayed list quietly
        }
        finally
        {
            _nodesPollLock.Release();
        }
    }

    private static async Task<bool> WaitLockAsync(SemaphoreSlim semaphore, CancellationToken ct)
    {
        try
        {
            await semaphore.WaitAsync(ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<T?> TryAsync<T>(Func<Task<T>> action) where T : class
    {
        try
        {
            return await action();
        }
        catch
        {
            return null;
        }
    }

    private void SetConnectionIndicator(bool? connected, string titleText, string overviewText)
    {
        TitleStatusText.Text = titleText;
        TitleStatusDot.Fill = connected switch
        {
            true => GreenDot,
            false => RedDot,
            null => AmberDot
        };
        OverviewPage.SetServiceConnection(connected, overviewText);
    }

    private void SelectTab(int index)
    {
        OverviewPage.IsVisible = index == 0;
        ProxyPage.IsVisible = index == 1;
        LogsPage.IsVisible = index == 2;
        SettingsPage.IsVisible = index == 3;

        NavOverview.Classes.Set("active", index == 0);
        NavProxy.Classes.Set("active", index == 1);
        NavLogs.Classes.Set("active", index == 2);
        NavSettings.Classes.Set("active", index == 3);
    }

    private void OnNavOverviewClick(object? sender, RoutedEventArgs e)
    {
        SelectTab(0);
    }

    private async void OnNavProxyClick(object? sender, RoutedEventArgs e)
    {
        SelectTab(1);
        if (_lastProxyNodesReady)
            await PollNodesOnceAsync(force: false);
    }

    private async void OnNavLogsClick(object? sender, RoutedEventArgs e)
    {
        SelectTab(2);
        await LogsPage.RefreshAsync();
    }

    private async void OnNavSettingsClick(object? sender, RoutedEventArgs e)
    {
        SelectTab(3);
        await SettingsPage.RefreshIfNeededAsync();
    }
}
