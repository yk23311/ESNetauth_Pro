using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public partial class SettingsView : UserControl
{
    private const int MaxAccounts = 64;
    private const int MaxIdBytes = 63;
    private const int MaxUsernameBytes = 255;
    private const int MaxPasswordBytes = 255;
    private const int MaxPortalBytes = 255;
    private const int MaxMscgipBytes = 63;
    private const int MaxLogDirBytes = 1023;

    private static readonly IBrush GreenFg = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush AmberFg = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush RedFg = new SolidColorBrush(Color.Parse("#DC2626"));
    private static readonly IBrush PrimaryFg = new SolidColorBrush(Color.Parse("#2563EB"));
    private static readonly IBrush SuccessTextFg = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush ErrorTextFg = new SolidColorBrush(Color.Parse("#B91C1C"));

    private sealed record AccountSnapshot(
        string Id,
        string Username,
        string Province,
        string Portal,
        string PortalPortText,
        string Mscgip);

    private sealed record ConfigSnapshot(
        bool Enabled,
        bool AutoAuth,
        bool WebExternalAcc,
        int LogLv,
        string LogDir,
        string ConnTimeoutText,
        string OpTimeoutText,
        string WebPortText,
        string SelectedAccountId,
        List<AccountSnapshot> Accounts);

    private readonly ObservableCollection<AccountDraftItem> _accounts = new();

    private ApiClient? _api;
    private Func<Task>? _refreshStatusRequested;
    private Action? _markUserMutation;
    private Func<PreparedUpdate, Task<(bool Exited, string? ErrorMessage)>>? _requestUpdateRestartAsync;
    private CancellationToken _appCt;

    private UpdateManifest? _pendingUpdateManifest;
    private CancellationTokenSource? _updateOpCts;
    private bool _isUpdating;
    private bool _updateAppliedPendingExit;

    private int _revision;
    private int _loadedOpTimeout = 10;
    private ConfigSnapshot? _loadedSnapshot;
    private string _selectedAccountId = string.Empty;
    private AccountDraftItem? _editingAccount;
    private bool _isInitialized;
    private bool _hasLoadedConfig;
    private bool _isDirty;
    private bool _isRefreshing;
    private bool _isSaving;
    private bool _isSyncingEditor;
    private bool _isSyncingSessions;
    private bool _isApplyingSessions;
    private bool _isSyncingDesktopPrefs;
    private string? _lastChangedAuthNic;
    private string _pendingSwapNotice = string.Empty;

    public SettingsView()
    {
        InitializeComponent();
        _isInitialized = true;
        AccountsItemsControl.ItemsSource = _accounts;
        UpdateSessionSummaryPill();
        UpdateAutoAuthVisualState();
        UpdateCurrentVersionText.Text = $"当前版本：v{UpdateService.GetCurrentAppVersion()}";
        LoadDesktopPreferencesToUi();
        GuiSettingsService.SettingsChanged += OnExternalGuiSettingsChanged;
        DetachedFromVisualTree += (_, _) => GuiSettingsService.SettingsChanged -= OnExternalGuiSettingsChanged;
    }

    public void Initialize(
        ApiClient api,
        Func<Task> refreshStatusRequested,
        Action markUserMutation,
        CancellationToken appCt,
        Func<PreparedUpdate, Task<(bool Exited, string? ErrorMessage)>>? requestUpdateRestartAsync = null)
    {
        _api = api;
        _refreshStatusRequested = refreshStatusRequested;
        _markUserMutation = markUserMutation;
        _appCt = appCt;
        _requestUpdateRestartAsync = requestUpdateRestartAsync;
    }

    public Task RefreshIfNeededAsync()
    {
        if (!_hasLoadedConfig || !_isDirty)
            return RefreshAsync();
        return Task.CompletedTask;
    }

    public async Task RefreshAsync()
    {
        if (_api is null || _isRefreshing || _isSaving || _isApplyingSessions || _appCt.IsCancellationRequested)
            return;

        _isRefreshing = true;
        BtnReloadConfig.IsEnabled = false;
        try
        {
            var (cfg, _) = await _api.GetConfigV2Async(_appCt);
            if (_appCt.IsCancellationRequested)
                return;

            if (!TryApplyConfigToUi(cfg))
                return;

            try
            {
                var sessions = await _api.GetSessionsConfigAsync(_appCt);
                if (!_appCt.IsCancellationRequested)
                    ApplySessionsConfigToUi(sessions);
            }
            catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Keep existing sessions UI state if endpoint temporarily unavailable
            }

            LoadDesktopPreferencesToUi();
            ShowFeedback(string.Empty, false);
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (ApiException ex) when (ex.StatusCode == 422)
        {
            ShowFeedback(
                "读取配置失败（HTTP 422，配置文件无效）：请手动检查并修复 config.json（例如将旧版 province 字段改为 \"hunan\"、确认 enabled/auto_auth 为布尔值且 JSON 格式合法），保存后点击「重新加载」；具体出错字段可查看「日志」页。",
                true);
        }
        catch (Exception ex)
        {
            ShowFeedback($"读取配置失败：{ex.Message}", true);
        }
        finally
        {
            _isRefreshing = false;
            BtnReloadConfig.IsEnabled = !_isSaving && !_isApplyingSessions;
        }
    }

    private void SetDirty(bool dirty)
    {
        _isDirty = dirty;
        UnsavedBadge.IsVisible = dirty;
    }

    private bool ComputeIsDirty()
    {
        if (!_hasLoadedConfig || _loadedSnapshot is null)
            return false;

        var snap = _loadedSnapshot;
        if ((CheckProgramEnabled.IsChecked == true) != snap.Enabled) return true;
        if ((CheckAutoAuth.IsChecked == true) != snap.AutoAuth) return true;
        if ((CheckWebExternalAcc.IsChecked == true) != snap.WebExternalAcc) return true;
        if (Math.Clamp(ComboLogLevel.SelectedIndex, 0, 6) != snap.LogLv) return true;
        if (!string.Equals(TxtLogDir.Text ?? string.Empty, snap.LogDir, StringComparison.Ordinal)) return true;
        if (!string.Equals(TxtConnTimeout.Text ?? string.Empty, snap.ConnTimeoutText, StringComparison.Ordinal)) return true;
        if (!string.Equals(TxtOpTimeout.Text ?? string.Empty, snap.OpTimeoutText, StringComparison.Ordinal)) return true;
        if (!string.Equals(TxtWebPort.Text ?? string.Empty, snap.WebPortText, StringComparison.Ordinal)) return true;
        if (!string.Equals(_selectedAccountId, snap.SelectedAccountId, StringComparison.Ordinal)) return true;

        if (_accounts.Count != snap.Accounts.Count)
            return true;

        for (var i = 0; i < _accounts.Count; i++)
        {
            var cur = _accounts[i];
            var orig = snap.Accounts[i];
            if (cur.ClearPassword || !string.IsNullOrEmpty(cur.NewPassword)) return true;
            if (!string.Equals(cur.Id, orig.Id, StringComparison.Ordinal)) return true;
            if (!string.Equals(cur.Username, orig.Username, StringComparison.Ordinal)) return true;
            if (!string.Equals(cur.Province, orig.Province, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.Equals(cur.Portal, orig.Portal, StringComparison.Ordinal)) return true;
            if (!string.Equals(cur.PortalPortText, orig.PortalPortText, StringComparison.Ordinal)) return true;
            if (!string.Equals(cur.Mscgip, orig.Mscgip, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private void MarkDirty()
    {
        if (!_isInitialized || _isSyncingEditor || !_hasLoadedConfig)
            return;
        SetDirty(ComputeIsDirty());
    }

    private bool TryApplyConfigToUi(ConfigV2ResponseDto resp)
    {
        if (resp.ApiVersion != 2)
        {
            ShowFeedback($"配置协议版本不受支持（收到 api_version={resp.ApiVersion}，仅支持 2）", true);
            return false;
        }

        _isSyncingEditor = true;
        try
        {
            _hasLoadedConfig = true;
            _revision = resp.Revision;
            ConfigRevisionText.Text = $"修订号 #{_revision}";

            var cfg = resp.Config ?? new ConfigBodyDto();
            _loadedOpTimeout = cfg.OpTimeout is >= 1 and <= 300 ? cfg.OpTimeout : 10;

            CheckProgramEnabled.IsChecked = cfg.Enabled;
            CheckAutoAuth.IsChecked = cfg.AutoAuth;
            UpdateAutoAuthVisualState();
            CheckWebExternalAcc.IsChecked = cfg.WebExternalAcc;
            ComboLogLevel.SelectedIndex = Math.Clamp(cfg.LogLv, 0, 6);
            TxtLogDir.Text = string.IsNullOrWhiteSpace(cfg.LogDir) ? "./" : cfg.LogDir;
            TxtConnTimeout.Text = (cfg.ConnTimeout > 0 ? cfg.ConnTimeout : 7).ToString();
            TxtOpTimeout.Text = _loadedOpTimeout.ToString();
            TxtWebPort.Text = (cfg.WebPort > 0 ? cfg.WebPort : ApiClient.DefaultPort).ToString();

            var previousEditingId = _editingAccount?.Id;
            _accounts.Clear();

            var dtoList = cfg.Accounts ?? new List<AccountConfigDto>();
            _selectedAccountId = resp.SelectedAccountId ?? string.Empty;

            if (dtoList.Count == 0)
            {
                var fallbackId = string.IsNullOrWhiteSpace(_selectedAccountId) ? "acc-1" : _selectedAccountId;
                _selectedAccountId = fallbackId;
                _accounts.Add(new AccountDraftItem(fallbackId) { IsSelectedForAuth = true });
            }
            else
            {
                if (!dtoList.Any(a => string.Equals(a.Id, _selectedAccountId, StringComparison.Ordinal)))
                    _selectedAccountId = dtoList[0].Id;

                foreach (var dto in dtoList)
                {
                    var isSelected = string.Equals(dto.Id, _selectedAccountId, StringComparison.Ordinal);
                    _accounts.Add(AccountDraftItem.FromDto(dto, isSelected));
                }
            }

            UpdateSelectedAccountPill();

            var toEdit = _accounts.FirstOrDefault(a => string.Equals(a.Id, previousEditingId, StringComparison.Ordinal))
                         ?? _accounts.FirstOrDefault(a => string.Equals(a.Id, _selectedAccountId, StringComparison.Ordinal))
                         ?? _accounts[0];
            SetEditingAccountCore(toEdit);
            _loadedSnapshot = new ConfigSnapshot(
                Enabled: cfg.Enabled,
                AutoAuth: cfg.AutoAuth,
                WebExternalAcc: cfg.WebExternalAcc,
                LogLv: Math.Clamp(cfg.LogLv, 0, 6),
                LogDir: TxtLogDir.Text ?? string.Empty,
                ConnTimeoutText: TxtConnTimeout.Text ?? string.Empty,
                OpTimeoutText: TxtOpTimeout.Text ?? string.Empty,
                WebPortText: TxtWebPort.Text ?? string.Empty,
                SelectedAccountId: _selectedAccountId,
                Accounts: _accounts.Select(a => new AccountSnapshot(
                    a.Id,
                    a.Username,
                    a.Province,
                    a.Portal,
                    a.PortalPortText,
                    a.Mscgip)).ToList());
            SetDirty(false);
        }
        finally
        {
            _isSyncingEditor = false;
        }

        return true;
    }

    private void SetEditingAccount(AccountDraftItem account)
    {
        var previousSync = _isSyncingEditor;
        _isSyncingEditor = true;
        try
        {
            SetEditingAccountCore(account);
        }
        finally
        {
            _isSyncingEditor = previousSync;
        }
    }

    private void SetEditingAccountCore(AccountDraftItem account)
    {
        _editingAccount = account;
        foreach (var item in _accounts)
            item.IsEditing = ReferenceEquals(item, account);

        EditAccountIdText.Text = account.Id;
        TxtAccUsername.Text = account.Username;
        ComboAccProvince.SelectedIndex = 0;
        TxtAccPortal.Text = account.Portal;
        TxtAccPortalPort.Text = account.PortalPortText;
        TxtAccMscgip.Text = account.Mscgip;
        CheckAccClearPassword.IsChecked = account.ClearPassword;
        TxtAccPassword.Text = account.ClearPassword ? string.Empty : account.NewPassword;
        TxtAccPassword.IsEnabled = !account.ClearPassword;
        UpdateAccountEditorMeta(account);
    }

    private void UpdateAccountEditorMeta(AccountDraftItem account)
    {
        BtnSetSelectedAccount.IsEnabled = !account.IsSelectedForAuth;
        BtnSetSelectedAccount.Content = account.IsSelectedForAuth ? "已是当前账号" : "设为当前账号";
        BtnDeleteAccount.IsEnabled = _accounts.Count > 1;

        if (account.ClearPassword)
        {
            AccPasswordStatusText.Text = "保存时将清除原密码";
            AccPasswordStatusText.Foreground = RedFg;
        }
        else if (!string.IsNullOrEmpty(account.NewPassword))
        {
            AccPasswordStatusText.Text = "保存时将更新为新密码";
            AccPasswordStatusText.Foreground = PrimaryFg;
        }
        else if (account.PasswordSet)
        {
            AccPasswordStatusText.Text = "已设置密码（留空保持不变）";
            AccPasswordStatusText.Foreground = GreenFg;
        }
        else
        {
            AccPasswordStatusText.Text = "未设置密码";
            AccPasswordStatusText.Foreground = AmberFg;
        }
    }

    private void UpdateSelectedAccountPill()
    {
        var selected = _accounts.FirstOrDefault(a => string.Equals(a.Id, _selectedAccountId, StringComparison.Ordinal));
        if (selected is null)
        {
            SelectedAccountPillText.Text = "当前认证账号：—";
            return;
        }

        SelectedAccountPillText.Text = string.IsNullOrWhiteSpace(selected.Username)
            ? $"当前认证账号：{selected.Id}"
            : $"当前认证账号：{selected.Username} ({selected.Id})";
    }

    private void SetSelectedAccountForAuth(string accountId)
    {
        if (!_accounts.Any(a => string.Equals(a.Id, accountId, StringComparison.Ordinal)))
            return;

        var changed = !string.Equals(_selectedAccountId, accountId, StringComparison.Ordinal);
        _selectedAccountId = accountId;
        foreach (var item in _accounts)
            item.IsSelectedForAuth = string.Equals(item.Id, accountId, StringComparison.Ordinal);

        UpdateSelectedAccountPill();
        if (_editingAccount is not null)
            UpdateAccountEditorMeta(_editingAccount);

        if (changed)
            MarkDirty();
    }

    private void ShowFeedback(string message, bool isError)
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

    private void UpdateAutoAuthVisualState()
    {
        if (!_isInitialized || CheckProgramEnabled is null || AutoAuthSubcard is null || AutoAuthDisabledHint is null)
            return;

        var programEnabled = CheckProgramEnabled.IsChecked == true;
        AutoAuthSubcard.Opacity = programEnabled ? 1.0 : 0.62;
        AutoAuthDisabledHint.IsVisible = !programEnabled;
    }

    private void OnGlobalCheckChanged(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, CheckProgramEnabled))
            UpdateAutoAuthVisualState();
        MarkDirty();
    }

    private void OnGlobalSelectionChanged(object? sender, SelectionChangedEventArgs e) => MarkDirty();

    private void OnGlobalTextChanged(object? sender, TextChangedEventArgs e) => MarkDirty();

    private void OnExternalGuiSettingsChanged(GuiSettings updated)
    {
        Dispatcher.UIThread.Post(() => ApplyGuiSettingsToUi(updated));
    }

    private void LoadDesktopPreferencesToUi()
    {
        var settings = GuiSettingsService.Load();
        ApplyGuiSettingsToUi(settings);
    }

    private void ApplyGuiSettingsToUi(GuiSettings settings)
    {
        if (!_isInitialized || CheckAutoStart is null || CheckStartMinimized is null || ComboCloseBehavior is null)
            return;

        _isSyncingDesktopPrefs = true;
        try
        {
            CheckAutoStart.IsChecked = GuiSettingsService.IsAutoStartEnabled();
            CheckStartMinimized.IsChecked = settings.StartMinimizedToTray;
            ComboCloseBehavior.SelectedIndex = GuiSettings.NormalizeCloseBehavior(settings.CloseBehavior) switch
            {
                GuiSettings.CloseTray => 1,
                GuiSettings.CloseExit => 2,
                _ => 0
            };
            if (TxtUpdateUrl is not null && !TxtUpdateUrl.IsFocused)
            {
                TxtUpdateUrl.Text = settings.UpdateUrl;
            }
        }
        finally
        {
            _isSyncingDesktopPrefs = false;
        }
    }

    private void SetUpdateBusy(bool busy, bool canCancel = false)
    {
        _isUpdating = busy;
        BtnSaveUpdateUrl.IsEnabled = !busy;
        BtnCheckUpdate.IsEnabled = !busy;
        BtnPickLocalUpdate.IsEnabled = !busy;
        TxtUpdateUrl.IsEnabled = !busy;
        BtnApplyUpdate.IsEnabled = !busy && !_updateAppliedPendingExit && _pendingUpdateManifest is not null;
        BtnCancelUpdate.IsVisible = busy && canCancel;
        BtnCancelUpdate.IsEnabled = busy && canCancel;
    }

    private void OnCancelUpdateClick(object? sender, RoutedEventArgs e)
    {
        var cts = _updateOpCts;
        if (cts is null || cts.IsCancellationRequested)
            return;

        BtnCancelUpdate.IsEnabled = false;
        SetUpdateStatus("正在取消更新操作并清理临时文件…", isError: false, isSuccess: false, showProgress: false);
        try
        {
            cts.Cancel();
        }
        catch
        {
            // Ignore disposal races
        }
    }

    private void SetUpdateStatus(string message, bool isError = false, bool isSuccess = false, bool showProgress = false, double? progressPercent = null)
    {
        UpdateProgressPanel.IsVisible = !string.IsNullOrWhiteSpace(message) || showProgress;
        UpdateProgressBar.IsVisible = showProgress;
        if (showProgress)
        {
            if (progressPercent.HasValue)
            {
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = Math.Clamp(progressPercent.Value, 0, 100);
            }
            else
            {
                UpdateProgressBar.IsIndeterminate = true;
            }
        }

        UpdateStatusText.Text = message;
        UpdateStatusText.Foreground = isError
            ? ErrorTextFg
            : (isSuccess ? SuccessTextFg : PrimaryFg);
    }

    private void ShowUpdateManifestDetails(UpdateCheckResult result)
    {
        var manifest = result.Manifest;
        var sourceKind = manifest.IsRemotePackage ? "远程更新源" : "本地更新包";
        UpdateManifestTitleText.Text = result.UpdateAvailable
            ? $"发现新版本 v{manifest.Version}（{sourceKind}）"
            : $"清单版本 v{manifest.Version}（{sourceKind}）";
        UpdateManifestDateText.Text = string.IsNullOrWhiteSpace(manifest.Date)
            ? string.Empty
            : $"发布日期：{manifest.Date}";
        UpdateManifestNotesText.Text = string.IsNullOrWhiteSpace(manifest.Notes)
            ? "更新说明：暂无"
            : $"更新说明：{manifest.Notes}";
        UpdateInfoSubcard.IsVisible = true;
    }

    private void OnSaveUpdateUrlClick(object? sender, RoutedEventArgs e)
    {
        if (_isUpdating)
            return;

        var rawUrl = (TxtUpdateUrl.Text ?? string.Empty).Trim();
        var settings = GuiSettingsService.Load();
        settings.UpdateUrl = rawUrl;
        if (GuiSettingsService.Save(settings, out var err))
        {
            TxtUpdateUrl.Text = rawUrl;
            SetUpdateStatus(string.IsNullOrWhiteSpace(rawUrl) ? "已清空更新源 URL" : "更新源 URL 已保存", isSuccess: true);
        }
        else
        {
            SetUpdateStatus($"保存更新源失败：{err}", isError: true);
        }
    }

    private async void OnCheckUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_isUpdating || _appCt.IsCancellationRequested)
            return;

        var source = (TxtUpdateUrl.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(source))
        {
            source = GuiSettingsService.Load().UpdateUrl.Trim();
            if (!string.IsNullOrWhiteSpace(source))
                TxtUpdateUrl.Text = source;
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            SetUpdateStatus("请先填写更新源 URL（指向 update.json），或点击「从本地更新包…」选择本地清单。", isError: true);
            return;
        }

        await RunCheckUpdateAsync(source);
    }

    private async void OnPickLocalUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_isUpdating || _appCt.IsCancellationRequested)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            SetUpdateStatus("当前窗口不支持文件选择器", isError: true);
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择更新清单 (update.json)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("更新清单 (update.json)")
                    {
                        Patterns = ["update.json", "*.json"]
                    },
                    FilePickerFileTypes.All
                ]
            });

            if (files.Count == 0 || _appCt.IsCancellationRequested)
                return;

            var localPath = files[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(localPath))
            {
                SetUpdateStatus("无法读取所选文件的本地路径", isError: true);
                return;
            }

            await RunCheckUpdateAsync(localPath);
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            SetUpdateStatus($"选择本地更新包失败：{ex.Message}", isError: true);
        }
    }

    private async Task RunCheckUpdateAsync(string manifestSource)
    {
        _pendingUpdateManifest = null;
        UpdateInfoSubcard.IsVisible = false;
        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(_appCt);
        _updateOpCts = opCts;
        SetUpdateBusy(true, canCancel: true);
        SetUpdateStatus("正在读取更新清单并比对版本…", showProgress: true, progressPercent: null);

        try
        {
            var result = await UpdateService.CheckForUpdateAsync(manifestSource, ct: opCts.Token);
            if (_appCt.IsCancellationRequested)
                return;

            ShowUpdateManifestDetails(result);

            if (result.UpdateAvailable)
            {
                _pendingUpdateManifest = result.Manifest;
                SetUpdateStatus(
                    $"检测到新版本 v{result.Manifest.Version}（当前 v{result.CurrentVersion}），点击「立即更新」开始下载与替换。",
                    isSuccess: true);
            }
            else
            {
                _pendingUpdateManifest = null;
                var msg = result.Comparison == 0
                    ? $"当前已是最新版本（v{result.CurrentVersion}）。"
                    : $"当前版本（v{result.CurrentVersion}）高于清单版本（v{result.Manifest.Version}），无需更新。";
                SetUpdateStatus(msg, isSuccess: true);
            }
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            _pendingUpdateManifest = null;
            SetUpdateStatus("已取消检查更新。", isError: false, isSuccess: false, showProgress: false);
        }
        catch (Exception ex)
        {
            _pendingUpdateManifest = null;
            SetUpdateStatus($"检查更新失败：{UpdateService.FormatExceptionForUi(ex)}", isError: true);
        }
        finally
        {
            if (ReferenceEquals(_updateOpCts, opCts))
                _updateOpCts = null;
            SetUpdateBusy(false);
        }
    }

    private async void OnApplyUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_isUpdating || _pendingUpdateManifest is null || _appCt.IsCancellationRequested)
            return;

        var manifest = _pendingUpdateManifest;
        var destDir = AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(destDir) || !Directory.Exists(destDir))
        {
            SetUpdateStatus("无法定位当前程序目录，无法应用更新。", isError: true);
            return;
        }

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(_appCt);
        _updateOpCts = opCts;
        var progressStopped = false;

        SetUpdateBusy(true, canCancel: true);
        SetUpdateStatus($"正在准备更新至 v{manifest.Version}…", showProgress: true, progressPercent: 0);

        var progress = new Progress<UpdateProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (progressStopped || opCts.IsCancellationRequested)
                    return;
                SetUpdateStatus(p.Message, isError: false, isSuccess: false, showProgress: true, progressPercent: p.Percent);
            });
        });

        try
        {
            // Phase 1: Download / verify SHA-256 / extract to admin-only workDir under destDir (cancellable, zero live file edits)
            var prepared = await UpdateService.PrepareUpdateAsync(
                manifest,
                destDir,
                progress,
                ct: opCts.Token);

            progressStopped = true;
            if (_appCt.IsCancellationRequested)
            {
                UpdateService.CleanupWorkDirectory(prepared.WorkDir);
                return;
            }

            // Phase 2: Disable cancel; stop proxy/mihomo/host cleanly FIRST, then replace files & launch restart helper
            SetUpdateBusy(true, canCancel: false);
            SetUpdateStatus(
                $"v{manifest.Version} 校验与解压完成，正在安全关闭代理/认证、停止内核并替换程序文件…",
                isSuccess: true,
                showProgress: true,
                progressPercent: 100);

            if (_requestUpdateRestartAsync is not null)
            {
                var (exited, errorMessage) = await _requestUpdateRestartAsync(prepared);
                if (exited)
                {
                    _updateAppliedPendingExit = true;
                    _pendingUpdateManifest = null;
                }
                else if (!string.IsNullOrWhiteSpace(errorMessage))
                {
                    SetUpdateStatus(errorMessage, isError: true, showProgress: false);
                }
                else
                {
                    SetUpdateStatus(
                        "已取消更新并清理临时文件，未对程序文件做任何改动。",
                        isError: false,
                        isSuccess: false,
                        showProgress: false);
                }
            }
            else
            {
                var applyResult = await Task.Run(() => UpdateService.ApplyPreparedUpdate(prepared));
                _updateAppliedPendingExit = true;
                _pendingUpdateManifest = null;
                UpdateService.LaunchRestartHelperForResult(applyResult);
            }
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            progressStopped = true;
            return;
        }
        catch (OperationCanceledException)
        {
            progressStopped = true;
            SetUpdateStatus("已取消更新并清理临时文件，未对程序文件做任何改动。", isError: false, isSuccess: false, showProgress: false);
        }
        catch (Exception ex)
        {
            progressStopped = true;
            UpdateService.AppendUpdateTrace(destDir, "SettingsView.OnApplyUpdateClick", "Update operation failed", ex);
            SetUpdateStatus($"更新失败：{UpdateService.FormatExceptionForUi(ex)}", isError: true, showProgress: false);
        }
        finally
        {
            progressStopped = true;
            if (ReferenceEquals(_updateOpCts, opCts))
                _updateOpCts = null;
            SetUpdateBusy(false);
        }
    }

    private void OnAutoStartChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingDesktopPrefs || CheckAutoStart is null)
            return;

        var enable = CheckAutoStart.IsChecked == true;
        if (GuiSettingsService.SetAutoStartEnabled(enable, out var err))
        {
            var actual = GuiSettingsService.IsAutoStartEnabled();
            if (actual != enable)
            {
                _isSyncingDesktopPrefs = true;
                try { CheckAutoStart.IsChecked = actual; }
                finally { _isSyncingDesktopPrefs = false; }
            }
            ShowFeedback(
                actual
                    ? "已开启开机自启动（Windows 计划任务，登录时以最高权限启动）"
                    : "已关闭开机自启动",
                false);
        }
        else
        {
            _isSyncingDesktopPrefs = true;
            try
            {
                CheckAutoStart.IsChecked = GuiSettingsService.IsAutoStartEnabled();
            }
            finally
            {
                _isSyncingDesktopPrefs = false;
            }
            ShowFeedback($"设置开机自启动失败：{err}", true);
        }
    }

    private void OnStartMinimizedChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingDesktopPrefs || CheckStartMinimized is null)
            return;

        var settings = GuiSettingsService.Load();
        settings.StartMinimizedToTray = CheckStartMinimized.IsChecked == true;
        if (GuiSettingsService.Save(settings, out var err))
            ShowFeedback(settings.StartMinimizedToTray ? "已开启“启动时最小化到托盘”" : "已关闭“启动时最小化到托盘”", false);
        else
            ShowFeedback($"保存托盘启动设置失败：{err}", true);
    }

    private void OnCloseBehaviorChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingDesktopPrefs || ComboCloseBehavior is null)
            return;
        if (ComboCloseBehavior.SelectedItem is not ComboBoxItem { Tag: string mode })
            return;

        var settings = GuiSettingsService.Load();
        settings.CloseBehavior = GuiSettings.NormalizeCloseBehavior(mode);
        if (GuiSettingsService.Save(settings, out var err))
        {
            var desc = settings.CloseBehavior switch
            {
                GuiSettings.CloseTray => "隐藏到任务栏托盘",
                GuiSettings.CloseExit => "退出认证并关闭（注销）",
                _ => "每次询问"
            };
            ShowFeedback($"关闭窗口时行为已设为：{desc}", false);
        }
        else
        {
            ShowFeedback($"保存关闭行为失败：{err}", true);
        }
    }

    private void ApplySessionsConfigToUi(SessionsConfigDto cfg)
    {
        _isSyncingSessions = true;
        try
        {
            var mainIsWifi = string.Equals(cfg.MainNic, "wifi", StringComparison.OrdinalIgnoreCase);
            var ethIsMobile = string.Equals(cfg.Auth?.Ethernet, "mobile", StringComparison.OrdinalIgnoreCase);
            var wifiIsMobile = string.Equals(cfg.Auth?.Wifi, "mobile", StringComparison.OrdinalIgnoreCase);

            ComboMainNic.SelectedIndex = mainIsWifi ? 1 : 0;
            ComboAuthEth.SelectedIndex = ethIsMobile ? 1 : 0;
            ComboAuthWifi.SelectedIndex = wifiIsMobile ? 1 : 0;
            _lastChangedAuthNic = null;
            _pendingSwapNotice = string.Empty;
            ShowSessionSwapNotice(string.Empty);
            UpdateSessionSummaryPill();
        }
        finally
        {
            _isSyncingSessions = false;
        }
    }

    private void UpdateSessionSummaryPill()
    {
        if (!_isInitialized ||
            ComboMainNic is null ||
            ComboAuthEth is null ||
            ComboAuthWifi is null ||
            SessionSummaryPillText is null)
            return;

        var mainIsWifi = ComboMainNic.SelectedIndex == 1;
        var ethAuth = ComboAuthEth.SelectedIndex == 1 ? "移动端" : "Windows 端";
        var wifiAuth = ComboAuthWifi.SelectedIndex == 1 ? "移动端" : "Windows 端";
        SessionSummaryPillText.Text = mainIsWifi
            ? $"主会话：Wi‑Fi ({wifiAuth}) · 副会话：以太网 ({ethAuth})"
            : $"主会话：以太网 ({ethAuth}) · 副会话：Wi‑Fi ({wifiAuth})";
    }

    private void ShowSessionSwapNotice(string message)
    {
        if (!_isInitialized || SessionSwapBanner is null || SessionSwapText is null)
            return;

        if (string.IsNullOrWhiteSpace(message))
        {
            SessionSwapBanner.IsVisible = false;
            return;
        }

        SessionSwapText.Text = message;
        SessionSwapBanner.IsVisible = true;
    }

    private void OnSessionMainNicChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingSessions)
            return;
        UpdateSessionSummaryPill();
    }

    private void OnSessionAuthEthChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingSessions || ComboAuthEth is null || ComboAuthWifi is null)
            return;

        _lastChangedAuthNic = "ethernet";
        if (ComboAuthEth.SelectedIndex == ComboAuthWifi.SelectedIndex)
        {
            _isSyncingSessions = true;
            try
            {
                ComboAuthWifi.SelectedIndex = ComboAuthEth.SelectedIndex == 0 ? 1 : 0;
            }
            finally
            {
                _isSyncingSessions = false;
            }

            var ethName = ComboAuthEth.SelectedIndex == 1 ? "移动端" : "Windows 端";
            var wifiName = ComboAuthWifi.SelectedIndex == 1 ? "移动端" : "Windows 端";
            _pendingSwapNotice = $"已自动交换认证方式：以太网 → {ethName}，Wi‑Fi → {wifiName}";
            ShowSessionSwapNotice($"{_pendingSwapNotice}（点击“应用会话分配”生效）");
        }
        else
        {
            _pendingSwapNotice = string.Empty;
            ShowSessionSwapNotice(string.Empty);
        }

        UpdateSessionSummaryPill();
    }

    private void OnSessionAuthWifiChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingSessions || ComboAuthEth is null || ComboAuthWifi is null)
            return;

        _lastChangedAuthNic = "wifi";
        if (ComboAuthWifi.SelectedIndex == ComboAuthEth.SelectedIndex)
        {
            _isSyncingSessions = true;
            try
            {
                ComboAuthEth.SelectedIndex = ComboAuthWifi.SelectedIndex == 0 ? 1 : 0;
            }
            finally
            {
                _isSyncingSessions = false;
            }

            var ethName = ComboAuthEth.SelectedIndex == 1 ? "移动端" : "Windows 端";
            var wifiName = ComboAuthWifi.SelectedIndex == 1 ? "移动端" : "Windows 端";
            _pendingSwapNotice = $"已自动交换认证方式：以太网 → {ethName}，Wi‑Fi → {wifiName}";
            ShowSessionSwapNotice($"{_pendingSwapNotice}（点击“应用会话分配”生效）");
        }
        else
        {
            _pendingSwapNotice = string.Empty;
            ShowSessionSwapNotice(string.Empty);
        }

        UpdateSessionSummaryPill();
    }

    private async void OnApplySessionsClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isApplyingSessions || _appCt.IsCancellationRequested)
            return;

        var mainNic = ComboMainNic.SelectedIndex == 1 ? "wifi" : "ethernet";
        var authEth = ComboAuthEth.SelectedIndex == 1 ? "mobile" : "windows";
        var authWifi = ComboAuthWifi.SelectedIndex == 1 ? "mobile" : "windows";
        var localSwap = _pendingSwapNotice;
        var changedNic = _lastChangedAuthNic;

        _isApplyingSessions = true;
        BtnApplySessions.IsEnabled = false;
        BtnReloadConfig.IsEnabled = false;
        ComboMainNic.IsEnabled = false;
        ComboAuthEth.IsEnabled = false;
        ComboAuthWifi.IsEnabled = false;
        BtnApplySessions.Content = "应用中…";
        try
        {
            ShowFeedback(string.Empty, false);
            _markUserMutation?.Invoke();

            var resp = await _api.UpdateSessionsConfigAsync(
                mainNic: mainNic,
                authEthernet: authEth,
                authWifi: authWifi,
                changedNic: changedNic,
                ct: _appCt);

            ApplySessionsConfigToUi(resp);

            var effectiveSwapMessage = resp.Swapped && !string.IsNullOrWhiteSpace(resp.SwapMessage)
                ? resp.SwapMessage
                : localSwap;

            if (!string.IsNullOrWhiteSpace(effectiveSwapMessage))
                ShowSessionSwapNotice(effectiveSwapMessage);
            else
                ShowSessionSwapNotice(string.Empty);

            if (!resp.Changed)
            {
                ShowFeedback("会话分配未发生变化", false);
                return;
            }

            BtnApplySessions.Content = "正在注销并重连…";
            var finalState = resp;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(25);
            while (finalState.ReinitPending && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(300, _appCt);
                try
                {
                    finalState = await _api.GetSessionsConfigAsync(_appCt);
                }
                catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Transient timeout/connection drop while mihomo restarts; keep polling until deadline
                }
            }

            ApplySessionsConfigToUi(finalState);
            if (!string.IsNullOrWhiteSpace(effectiveSwapMessage))
                ShowSessionSwapNotice(effectiveSwapMessage);
            _markUserMutation?.Invoke();

            if (!string.IsNullOrWhiteSpace(finalState.LastError))
            {
                ShowFeedback($"会话分配已保存，但重新初始化/认证存在提示：{finalState.LastError}", true);
            }
            else if (finalState.ReinitPending)
            {
                ShowFeedback("会话分配已保存，核心仍在完成重新认证，请稍后查看概览状态或日志。", true);
            }
            else
            {
                var summary = !string.IsNullOrWhiteSpace(effectiveSwapMessage)
                    ? $"{effectiveSwapMessage}；已注销旧会话并触发重新认证"
                    : "会话分配已生效，已注销旧会话并触发重新认证";
                ShowFeedback(summary, false);
            }

            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowFeedback($"应用会话分配失败：{ex.Message}", true);
        }
        finally
        {
            _isApplyingSessions = false;
            BtnApplySessions.Content = "应用会话分配";
            BtnApplySessions.IsEnabled = true;
            ComboMainNic.IsEnabled = true;
            ComboAuthEth.IsEnabled = true;
            ComboAuthWifi.IsEnabled = true;
            BtnReloadConfig.IsEnabled = !_isRefreshing && !_isSaving;
        }
    }

    private async void OnReloadClick(object? sender, RoutedEventArgs e)
    {
        ShowFeedback(string.Empty, false);
        await RefreshAsync();
    }

    private void OnAddAccountClick(object? sender, RoutedEventArgs e)
    {
        if (_accounts.Count >= MaxAccounts)
        {
            ShowFeedback($"最多只能配置 {MaxAccounts} 个账号", true);
            return;
        }

        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var id = $"acc-{stamp}";
        var suffix = 1;
        while (_accounts.Any(a => string.Equals(a.Id, id, StringComparison.Ordinal)))
        {
            id = $"acc-{stamp}-{suffix++}";
        }

        var draft = new AccountDraftItem(id)
        {
            Province = "hunan",
            Portal = "175.12.104.1",
            PortalPort = 10001,
            PortalPortText = "10001"
        };
        _accounts.Add(draft);
        if (string.IsNullOrWhiteSpace(_selectedAccountId))
            SetSelectedAccountForAuth(id);

        SetEditingAccount(draft);
        MarkDirty();
        ShowFeedback(string.Empty, false);
    }

    private void OnEditAccountRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var target = _accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (target is not null)
            SetEditingAccount(target);
    }

    private void OnSelectAccountForAuthClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        SetSelectedAccountForAuth(id);
    }

    private void OnSetEditingAsSelectedClick(object? sender, RoutedEventArgs e)
    {
        if (_editingAccount is null)
            return;

        SetSelectedAccountForAuth(_editingAccount.Id);
    }

    private void OnDeleteAccountClick(object? sender, RoutedEventArgs e)
    {
        if (_editingAccount is null)
            return;

        if (_accounts.Count <= 1)
        {
            ShowFeedback("至少需要保留 1 个账号，无法删除", true);
            return;
        }

        var idx = _accounts.IndexOf(_editingAccount);
        var removedId = _editingAccount.Id;
        _accounts.Remove(_editingAccount);

        if (string.Equals(_selectedAccountId, removedId, StringComparison.Ordinal))
            SetSelectedAccountForAuth(_accounts[0].Id);

        var nextIdx = Math.Clamp(idx, 0, _accounts.Count - 1);
        SetEditingAccount(_accounts[nextIdx]);
        UpdateSelectedAccountPill();
        MarkDirty();
        ShowFeedback(string.Empty, false);
    }

    private void OnAccountFieldTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingEditor || _editingAccount is null)
            return;

        _editingAccount.Username = TxtAccUsername.Text ?? string.Empty;
        _editingAccount.Portal = TxtAccPortal.Text ?? string.Empty;
        _editingAccount.Mscgip = TxtAccMscgip.Text ?? string.Empty;
        _editingAccount.PortalPortText = TxtAccPortalPort.Text ?? string.Empty;

        if (int.TryParse(_editingAccount.PortalPortText.Trim(), out var port))
            _editingAccount.PortalPort = port;

        if (string.Equals(_editingAccount.Id, _selectedAccountId, StringComparison.Ordinal))
            UpdateSelectedAccountPill();

        MarkDirty();
    }

    private void OnAccountProvinceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingEditor || _editingAccount is null || ComboAccProvince is null)
            return;

        if (ComboAccProvince.SelectedItem is ComboBoxItem { Tag: string province })
        {
            _editingAccount.Province = province;
            MarkDirty();
        }
    }

    private void OnAccountPasswordChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingEditor || _editingAccount is null || TxtAccPassword is null)
            return;

        if (!_editingAccount.ClearPassword)
        {
            _editingAccount.NewPassword = TxtAccPassword.Text ?? string.Empty;
            UpdateAccountEditorMeta(_editingAccount);
            MarkDirty();
        }
    }

    private void OnAccountClearPasswordChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isSyncingEditor || _editingAccount is null || CheckAccClearPassword is null || TxtAccPassword is null)
            return;

        var clear = CheckAccClearPassword.IsChecked == true;
        _editingAccount.ClearPassword = clear;
        _isSyncingEditor = true;
        try
        {
            if (clear)
            {
                _editingAccount.NewPassword = string.Empty;
                TxtAccPassword.Text = string.Empty;
            }
            TxtAccPassword.IsEnabled = !clear;
        }
        finally
        {
            _isSyncingEditor = false;
        }

        UpdateAccountEditorMeta(_editingAccount);
        MarkDirty();
    }

    private static bool ExceedsUtf8Bytes(string value, int maxBytes)
        => Encoding.UTF8.GetByteCount(value) > maxBytes;

    private static bool IsPortalHostValid(string host)
    {
        if (string.IsNullOrEmpty(host) || ExceedsUtf8Bytes(host, MaxPortalBytes))
            return false;

        var colons = 0;
        foreach (var ch in host)
        {
            if (ch == ':') colons++;
            var allowed = (ch >= '0' && ch <= '9') ||
                          (ch >= 'A' && ch <= 'Z') ||
                          (ch >= 'a' && ch <= 'z') ||
                          ch is '.' or '-' or '_' or ':' or '%';
            if (!allowed)
                return false;
        }

        return colons >= 2 || (colons == 0 && !host.Contains('%'));
    }

    private static bool IsValidIpv4(string text)
    {
        var parts = text.Split('.');
        if (parts.Length != 4)
            return false;

        foreach (var part in parts)
        {
            if (part.Length is < 1 or > 3)
                return false;
            foreach (var ch in part)
            {
                if (ch < '0' || ch > '9')
                    return false;
            }
            if (!int.TryParse(part, out var octet) || octet is < 0 or > 255)
                return false;
        }

        return true;
    }

    private bool TryBuildSaveRequest(
        out ConfigV2SaveRequestDto request,
        out int webPort,
        out List<string> literalKeepPasswordIds,
        out string errorMessage)
    {
        request = new ConfigV2SaveRequestDto();
        webPort = ApiClient.DefaultPort;
        literalKeepPasswordIds = new List<string>();
        errorMessage = string.Empty;

        if (!_hasLoadedConfig)
        {
            errorMessage = "尚未成功加载配置，请先点击“重新加载”";
            return false;
        }

        if (!int.TryParse(TxtConnTimeout.Text?.Trim(), out var connTimeout) || connTimeout is < 1 or > 120)
        {
            errorMessage = "连接/探测超时 (conn_timeout) 必须为 1–120 之间的整数";
            return false;
        }

        if (!int.TryParse(TxtOpTimeout.Text?.Trim(), out var opTimeout) || opTimeout is < 1 or > 300)
        {
            errorMessage = "认证操作超时 (op_timeout) 必须为 1–300 之间的整数";
            return false;
        }

        if (!int.TryParse(TxtWebPort.Text?.Trim(), out webPort) || webPort is < 1 or > 65535)
        {
            errorMessage = "本地 API 端口 (web_port) 必须为 1–65535 之间的整数";
            return false;
        }

        var logDir = string.IsNullOrWhiteSpace(TxtLogDir.Text) ? "./" : TxtLogDir.Text.Trim();
        if (ExceedsUtf8Bytes(logDir, MaxLogDirBytes))
        {
            errorMessage = $"日志目录 (log_dir) 长度超出上限（最多 {MaxLogDirBytes} 字节）";
            return false;
        }

        if (_accounts.Count == 0 || _accounts.Count > MaxAccounts)
        {
            errorMessage = $"账号数量必须为 1–{MaxAccounts} 个";
            return false;
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var accountDtos = new List<AccountSaveDto>(_accounts.Count);
        foreach (var acc in _accounts)
        {
            if (string.IsNullOrWhiteSpace(acc.Id) || ExceedsUtf8Bytes(acc.Id, MaxIdBytes))
            {
                errorMessage = $"账号 ID 不能为空且不能超过 {MaxIdBytes} 字节";
                return false;
            }

            if (!seenIds.Add(acc.Id))
            {
                errorMessage = $"存在重复的账号 ID：{acc.Id}";
                return false;
            }

            var username = (acc.Username ?? string.Empty).Trim();
            if (ExceedsUtf8Bytes(username, MaxUsernameBytes))
            {
                errorMessage = $"账号 {acc.Id} 的用户名长度超出上限（最多 {MaxUsernameBytes} 字节）";
                return false;
            }

            var province = string.IsNullOrWhiteSpace(acc.Province) ? "hunan" : acc.Province.Trim();
            if (!string.Equals(province, "hunan", StringComparison.Ordinal))
            {
                errorMessage = $"账号 {acc.Id} 的省份无效（仅支持 hunan）";
                return false;
            }

            var portal = string.IsNullOrWhiteSpace(acc.Portal) ? "175.12.104.1" : acc.Portal.Trim();
            if (!IsPortalHostValid(portal))
            {
                errorMessage = $"账号 {acc.Id} 的认证门户主机 (portal) 无效：请填写域名或 IP，不要包含 http://、空格或 :端口";
                return false;
            }

            if (!int.TryParse(acc.PortalPortText?.Trim(), out var accPort) || accPort is < 1 or > 65535)
            {
                errorMessage = $"账号 {acc.Id} 的门户端口 (portal_port) 必须为 1–65535 之间的整数";
                return false;
            }

            var mscgip = (acc.Mscgip ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(mscgip))
            {
                if (ExceedsUtf8Bytes(mscgip, MaxMscgipBytes) || !IsValidIpv4(mscgip))
                {
                    errorMessage = $"账号 {acc.Id} 的 MSCG IP (mscgip) 格式无效：请填写合法 IPv4 地址，或留空自动探测";
                    return false;
                }
            }

            var omitPasswordForPatch = false;
            if (!acc.ClearPassword && !string.IsNullOrEmpty(acc.NewPassword))
            {
                if (ExceedsUtf8Bytes(acc.NewPassword, MaxPasswordBytes))
                {
                    errorMessage = $"账号 {acc.Id} 的密码长度超出上限（最多 {MaxPasswordBytes} 字节）";
                    return false;
                }

                // Full-config POST treats literal "keep" as "keep original password";
                // defer setting literal "keep" to a follow-up patch request (password_action="set").
                if (string.Equals(acc.NewPassword, "keep", StringComparison.Ordinal))
                {
                    omitPasswordForPatch = true;
                    literalKeepPasswordIds.Add(acc.Id);
                }
            }

            acc.Portal = portal;
            acc.PortalPort = accPort;
            acc.PortalPortText = accPort.ToString();
            accountDtos.Add(acc.ToSaveDto(omitPasswordForPatch));
        }

        if (string.IsNullOrWhiteSpace(_selectedAccountId) ||
            !seenIds.Contains(_selectedAccountId) ||
            ExceedsUtf8Bytes(_selectedAccountId, MaxIdBytes))
        {
            _selectedAccountId = _accounts[0].Id;
        }

        var logLv = Math.Clamp(ComboLogLevel.SelectedIndex, 0, 6);

        request = new ConfigV2SaveRequestDto
        {
            ApiVersion = 2,
            Revision = _revision,
            SelectedAccountId = _selectedAccountId,
            Config = new ConfigSaveBodyDto
            {
                Enabled = CheckProgramEnabled.IsChecked == true,
                AutoAuth = CheckAutoAuth.IsChecked == true,
                WebExternalAcc = CheckWebExternalAcc.IsChecked == true,
                LogLv = logLv,
                LogDir = logDir,
                ConnTimeout = connTimeout,
                OpTimeout = opTimeout,
                WebPort = webPort,
                Accounts = accountDtos
            }
        };
        return true;
    }

    private async void OnSaveApplyClick(object? sender, RoutedEventArgs e)
    {
        if (_api is null || _isSaving || _appCt.IsCancellationRequested)
            return;

        if (!TryBuildSaveRequest(out var request, out var targetPort, out var literalKeepPasswordIds, out var validationError))
        {
            ShowFeedback(validationError, true);
            return;
        }

        var oldPort = _api.CurrentPort;
        var portChanged = targetPort != oldPort;
        var effectiveOpTimeout = Math.Max(_loadedOpTimeout, request.Config.OpTimeout);

        _isSaving = true;
        BtnSaveApply.IsEnabled = false;
        BtnReloadConfig.IsEnabled = false;
        BtnSaveApply.Content = "保存中…";

        ConfigV2ResponseDto? savedResp = null;

        try
        {
            ShowFeedback(string.Empty, false);
            _markUserMutation?.Invoke();

            // Step 1: POST /api/v2/config (full config request)
            try
            {
                savedResp = await _api.SaveConfigV2Async(request, _appCt);
            }
            catch (ApiException ex) when (ex.StatusCode == 409)
            {
                ShowFeedback("配置已变更，请重新加载", true);
                return;
            }
            catch (ApiException ex) when (ex.StatusCode == 422)
            {
                ShowFeedback(
                    $"配置校验失败（HTTP 422）：{ex.Message}。请检查表单字段（如省份仅支持 hunan），或检查磁盘 config.json 后点击「重新加载」；详情可查看「日志」页。",
                    true);
                return;
            }

            // Step 1b: For any account whose new password is literal "keep",
            // apply via patch protocol (password_action="set") so backend doesn't treat it as no-op.
            foreach (var accId in literalKeepPasswordIds)
            {
                try
                {
                    savedResp = await _api.PatchAccountPasswordAsync(savedResp.Revision, accId, "keep", _appCt);
                }
                catch (Exception ex)
                {
                    TryApplyConfigToUi(savedResp);
                    ShowFeedback($"配置已保存（修订号 #{savedResp.Revision}），但为账号 {accId} 设置密码失败：{ex.Message}", true);
                    return;
                }
            }

            // Update local revision immediately from server projection
            _revision = savedResp.Revision;
            ConfigRevisionText.Text = $"修订号 #{_revision}";

            // Step 2: POST /api/applyConfigs {"apply": true}
            BtnSaveApply.Content = "应用中…";
            try
            {
                await _api.ApplyConfigsAsync(_appCt);
            }
            catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
            {
                throw;
            }
            catch (ApiException ex) when (ex.StatusCode == 409)
            {
                TryApplyConfigToUi(savedResp);
                ShowFeedback($"配置已保存（修订号 #{savedResp.Revision}），但应用冲突：{ex.Message}", true);
                return;
            }
            catch (ApiException ex) when (ex.StatusCode == 422)
            {
                TryApplyConfigToUi(savedResp);
                ShowFeedback(
                    $"配置已保存（修订号 #{savedResp.Revision}），但应用校验失败（HTTP 422）：{ex.Message}。请检查 config.json（如 province 须为 \"hunan\"）后重试。",
                    true);
                return;
            }
            catch (Exception ex)
            {
                TryApplyConfigToUi(savedResp);
                ShowFeedback($"配置已保存（修订号 #{savedResp.Revision}），但触发应用失败：{ex.Message}", true);
                return;
            }

            // Step 3: Verify apply completion (and atomically switch API port only after targetPort responds)
            if (portChanged)
            {
                BtnSaveApply.Content = "切换端口…";
                await SwitchPortAfterApplyAsync(oldPort, targetPort, effectiveOpTimeout, savedResp);
            }
            else
            {
                var (confirmed, _) = await _api.GetConfigV2Async(_appCt);
                TryApplyConfigToUi(confirmed);

                var waitSeconds = Math.Clamp(effectiveOpTimeout + 3, 6, 30);
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(waitSeconds);
                var activeConfirmed = false;

                while (DateTimeOffset.UtcNow < deadline)
                {
                    try
                    {
                        var sys = await _api.GetSysStatusAsync(TimeSpan.FromSeconds(3), _appCt);
                        if (!sys.RestartPending)
                        {
                            activeConfirmed = true;
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Retry while core is finishing apply
                    }

                    await Task.Delay(300, _appCt);
                }

                ShowFeedback(
                    activeConfirmed
                        ? $"配置已保存并应用生效（修订号 #{confirmed.Revision}）"
                        : $"配置已保存（修订号 #{confirmed.Revision}），但尚未确认应用生效（restart_pending 仍为 true），请检查核心日志。",
                    !activeConfirmed);
            }

            _markUserMutation?.Invoke();
            if (_refreshStatusRequested is not null)
                await _refreshStatusRequested();
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (savedResp is not null)
                TryApplyConfigToUi(savedResp);
            ShowFeedback($"保存或应用配置失败：{ex.Message}", true);
        }
        finally
        {
            BtnSaveApply.Content = "保存并应用";
            BtnSaveApply.IsEnabled = true;
            BtnReloadConfig.IsEnabled = true;
            _isSaving = false;
        }
    }

    private async Task SwitchPortAfterApplyAsync(
        int oldPort,
        int targetPort,
        int effectiveOpTimeout,
        ConfigV2ResponseDto savedResp)
    {
        if (_api is null)
            return;

        // Core service keeps accepting on oldPort while DISCONNECT runs (up to op_timeout,
        // retried up to twice), and only commits targetPort afterwards. Probe targetPort
        // directly without mutating global ApiClient port until targetPort actually answers.
        var waitSeconds = Math.Clamp(effectiveOpTimeout * 2 + 5, 10, 310);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(waitSeconds);
        var consecutiveTargetRefusedWhileOldAlive = 0;

        ConfigV2ResponseDto? reconnected = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            var targetRefused = false;
            try
            {
                var (cfg, _) = await _api.ProbeConfigV2Async(targetPort, TimeSpan.FromMilliseconds(1500), _appCt);
                reconnected = cfg;
                break;
            }
            catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                // Target listener was refused/closed (possible rollback via cancel_port)
                targetRefused = true;
            }
            catch
            {
                // Timeout while target listener is still pending commit_port
            }

            var oldPortAlive = false;
            try
            {
                _ = await _api.ProbeSysStatusAsync(oldPort, TimeSpan.FromMilliseconds(1000), _appCt);
                oldPortAlive = true;
            }
            catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Old listener likely just closed as commit_port switched to targetPort
            }

            if (targetRefused && oldPortAlive)
            {
                consecutiveTargetRefusedWhileOldAlive++;
                if (consecutiveTargetRefusedWhileOldAlive >= 2)
                    break;
            }
            else
            {
                consecutiveTargetRefusedWhileOldAlive = 0;
            }

            await Task.Delay(oldPortAlive ? 250 : 100, _appCt);
        }

        if (reconnected is null)
        {
            try
            {
                var (cfg, _) = await _api.ProbeConfigV2Async(targetPort, TimeSpan.FromSeconds(2), _appCt);
                reconnected = cfg;
            }
            catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Still unreachable
            }
        }

        if (reconnected is not null)
        {
            _api.SetPort(targetPort);
            TryApplyConfigToUi(reconnected);
            ShowFeedback($"配置已保存并应用，API 端口已切换至 {targetPort}，GUI 已自动重连新端口。", false);
            return;
        }

        // Target port did not become ready; check whether core remained on oldPort (e.g. rollback).
        try
        {
            var (fallbackCfg, _) = await _api.ProbeConfigV2Async(oldPort, TimeSpan.FromSeconds(2), _appCt);
            TryApplyConfigToUi(fallbackCfg);
            ShowFeedback($"配置已保存，但端口切换至 {targetPort} 未生效（服务仍在 {oldPort}），请检查核心日志。", true);
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _api.SetPort(targetPort);
            TryApplyConfigToUi(savedResp);
            ShowFeedback($"配置已提交并将端口改为 {targetPort}，暂未能自动重连新端口，请稍候或重启 GUI。", true);
        }
    }
}
