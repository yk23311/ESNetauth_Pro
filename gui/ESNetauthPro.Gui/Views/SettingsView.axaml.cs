using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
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
    private string? _checkedUpdateUrl;
    private bool _hostAvailable;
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
    private bool _isSyncingDesktopPrefs;
    private string _sourceChannel = GuiSettings.Stable;
    private string _stableDraft = GuiSettings.DefaultUpdateUrl;
    private string _betaDraft = GuiSettings.DefaultBetaUpdateUrl;
    private (string Channel, string Stable, string Beta)? _savedSources;
    private bool IsBeta => _sourceChannel == GuiSettings.Beta;
    private string DefaultSource => IsBeta ? GuiSettings.DefaultBetaUpdateUrl : GuiSettings.DefaultUpdateUrl;
    private bool _syncingLinks;
    private bool _savingLinks;
    private LinksSnapshot? _links;
    private ConfigV2ResponseDto? _config;
    public event Action<ConfigV2ResponseDto>? ConfigLoaded;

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
        SaveActions.IsVisible = index is 0 or 2;
        PageScroll.Offset = default;
        FeedbackBanner.IsVisible = false;
    }

    public void OpenAdapters() => SelectPage(1);

    public void UpdateLinks(LinksSnapshot? links)
    {
        _links = links;
        _syncingLinks = true;
        try
        {
            Virtual.IsChecked = links?.ShowVirtual == true;
            WeightMode.SelectedIndex = links?.WeightMode == "manual" ? 1 : 0;
            Adapters.Update(links, _config);
            UpdateEditorAvailability();
        }
        finally { _syncingLinks = false; }
    }

    private async Task SaveOptionsAsync(LinkPatch patch)
    {
        _savingLinks = true;
        UpdateEditorAvailability();
        try { await Adapters.SaveAsync(patch); }
        finally { _savingLinks = false; UpdateLinks(_links); }
    }

    private async void OnVirtual(object? sender, RoutedEventArgs e)
    {
        if (_syncingLinks || _savingLinks || _links is null) return;
        await SaveOptionsAsync(new LinkPatch { Revision = _links.Revision, ShowVirtual = Virtual.IsChecked == true });
    }

    private async void OnWeightMode(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingLinks || _savingLinks || _links is null || WeightMode.SelectedIndex < 0) return;
        await SaveOptionsAsync(new LinkPatch { Revision = _links.Revision, WeightMode = WeightMode.SelectedIndex == 1 ? "manual" : "auto" });
    }

    public async Task ChangeAutoAuthAsync(bool enabled)
    {
        if (!_hostAvailable || _api is null || _config is null || _isRefreshing || _isSaving)
            throw new InvalidOperationException("请等待账号设置加载完成。");
        if (_isDirty || ComputeIsDirty())
            throw new InvalidOperationException("请先在设置中保存或重新加载未提交的修改。");
        _isSaving = true;
        UpdateEditorAvailability();
        try
        {
            var saved = await _api.PatchAutoAuthAsync(_revision, _selectedAccountId, enabled, _appCt);
            TryApplyConfigToUi(saved);
            await _api.ApplyConfigsAsync(_appCt);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp((double)_loadedOpTimeout + 5, 10, 45));
            while (DateTimeOffset.UtcNow < deadline)
            {
                var sys = await _api.GetSysStatusAsync(TimeSpan.FromSeconds(3), _appCt);
                if (sys.ActiveRevision == saved.Revision && !sys.RestartPending) return;
                if (!sys.ApplyPending) break;
                await Task.Delay(300, _appCt);
            }
            throw new InvalidOperationException("自动认证设置已保存，尚未确认生效。请在设置中检查并重新应用。");
        }
        finally
        {
            _isSaving = false;
            UpdateEditorAvailability();
        }
    }

    public SettingsView()
    {
        InitializeComponent();
        _isInitialized = true;
        AccountsItemsControl.ItemsSource = _accounts;
        UpdateAutoAuthVisualState();
        UpdateCurrentVersionText.Text = $"当前版本：v{UpdateService.GetCurrentAppVersion()}";
        UpdateEditorAvailability();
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
        Adapters.Initialize(api, refreshStatusRequested, markUserMutation, appCt, ShowFeedback);
        LoadDesktopPreferencesToUi();
    }

    public void SetHostAvailable(bool available)
    {
        _hostAvailable = available;
        if (!available)
        {
            ApiEndpoint.Text = "等待核心服务";
            ApiPortHint.Text = string.Empty;
        }
        UpdateEditorAvailability();
    }

    private int ListeningPort(SysStatusDto sys) =>
        sys.ListeningWebPort is >= 1 and <= 65535 ? sys.ListeningWebPort : _api?.CurrentPort ?? 0;

    public void UpdateApiEndpoint(SysStatusDto sys)
    {
        // Status polls must not overwrite the user's preferred port draft.
        var actual = ListeningPort(sys);
        if (!_hostAvailable || actual == 0) return;
        var preferred = sys.PreferredWebPort;
        var fallback = preferred > 0 && preferred != actual;
        ApiEndpoint.Text = $"当前地址　127.0.0.1:{actual}";
        ApiPortHint.Classes.Set("warning", fallback);
        ApiPortHint.Text = fallback
            ? $"首选端口 {preferred} 不可用，已自动切换。可点「保存并应用」重试。"
            : "首选端口被占用时自动切换到空闲端口。";
    }

    private void OnResetWebPort(object? sender, RoutedEventArgs e)
    {
        TxtWebPort.Text = ApiClient.DefaultPort.ToString();
    }

    private void UpdateEditorAvailability()
    {
        var available = _hostAvailable && !_isRefreshing && !_isSaving;
        BtnReloadConfig.IsEnabled = available;
        AdapterOptions.IsEnabled = available && !_savingLinks && _links?.Pending == false;
        Adapters.IsEnabled = available;
        PortEditor.IsEnabled = ServiceEditor.IsEnabled = available && _hasLoadedConfig;
        GlobalEditor.IsEnabled = AccountsEditor.IsEnabled = BtnSaveApply.IsEnabled = available && _hasLoadedConfig;
    }

    public Task RefreshIfNeededAsync()
    {
        if (!_hasLoadedConfig || !_isDirty)
            return RefreshAsync();
        return Task.CompletedTask;
    }

    public async Task RefreshAsync()
    {
        if (!_hostAvailable || _api is null || _isRefreshing || _isSaving || _appCt.IsCancellationRequested)
            return;

        _isRefreshing = true;
        UpdateEditorAvailability();
        try
        {
            var (cfg, _) = await _api.GetConfigV2Async(_appCt);
            if (_appCt.IsCancellationRequested)
                return;

            if (!TryApplyConfigToUi(cfg))
                return;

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
            UpdateEditorAvailability();
        }
    }

    private void SetDirty(bool dirty)
    {
        _isDirty = dirty;
        UnsavedBadge.IsVisible = dirty;
    }

    private bool ComputeIsDirty(bool ignoreWebPort = false)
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
        if (!ignoreWebPort && !string.Equals(TxtWebPort.Text ?? string.Empty, snap.WebPortText, StringComparison.Ordinal)) return true;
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
            _config = resp;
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
            EditPanel.IsVisible = !dtoList.Any(x => x.Username.Length > 0);
            Adapters.Update(_links, resp);
            ConfigLoaded?.Invoke(resp);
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
            EditPanel.IsVisible = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => EditPanel.BringIntoView());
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

        foreach (var style in new[] { "problem", "good", "warning", "info" })
            AccPasswordStatusText.Classes.Set(style, false);
        if (account.ClearPassword)
        {
            AccPasswordStatusText.Text = "保存时将清除原密码";
            AccPasswordStatusText.Classes.Set("problem", true);
        }
        else if (!string.IsNullOrEmpty(account.NewPassword))
        {
            AccPasswordStatusText.Text = "保存时将更新为新密码";
            AccPasswordStatusText.Classes.Set("info", true);
        }
        else if (account.PasswordSet)
        {
            AccPasswordStatusText.Text = "已设置密码（留空保持不变）";
            AccPasswordStatusText.Classes.Set("good", true);
        }
        else
        {
            AccPasswordStatusText.Text = "未设置密码";
            AccPasswordStatusText.Classes.Set("warning", true);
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

        SelectedAccountPillText.Text = $"默认账号  {LinkPresentation.Mask(selected.Username)}";
        PortalInfo.Text = $"{selected.Portal} · 端口 {selected.PortalPortText}";
    }

    private void OnEditDefault(object? sender, RoutedEventArgs e)
    {
        var account = _accounts.FirstOrDefault(x => x.Id == _selectedAccountId);
        if (account is not null) SetEditingAccount(account);
    }

    private void OnHideEdit(object? sender, RoutedEventArgs e) => EditPanel.IsVisible = false;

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
        Dispatcher.UIThread.Post(() => ApplyGuiSettingsToUi(updated, checkStartup: false));
    }

    private void LoadDesktopPreferencesToUi()
    {
        var settings = GuiSettingsService.Load();
        ApplyGuiSettingsToUi(settings);
    }

    private void ApplyGuiSettingsToUi(GuiSettings settings, bool checkStartup = true)
    {
        if (!_isInitialized || CheckAutoStart is null || CheckStartMinimized is null || ComboCloseBehavior is null)
            return;

        _isSyncingDesktopPrefs = true;
        try
        {
            if (checkStartup) CheckAutoStart.IsChecked = GuiSettingsService.IsAutoStartEnabled();
            CheckStartMinimized.IsChecked = settings.StartMinimizedToTray;
            ComboCloseBehavior.SelectedIndex = GuiSettings.NormalizeCloseBehavior(settings.CloseBehavior) switch
            {
                GuiSettings.CloseTray => 1,
                GuiSettings.CloseExit => 2,
                _ => 0
            };
            // Changing the theme, tray or startup options must not discard either draft.
            if (!_isUpdating && (_savedSources is null ||
                (_savedSources == (_sourceChannel, _stableDraft, _betaDraft) && !TxtUpdateUrl.IsFocused &&
                 TxtUpdateUrl.Text == (IsBeta ? _betaDraft : _stableDraft))))
                LoadUpdateSources(settings);
        }
        finally
        {
            _isSyncingDesktopPrefs = false;
        }
    }

    private void SetUpdateBusy(bool busy, bool canCancel = false)
    {
        _isUpdating = busy;
        ComboUpdateChannel.IsEnabled = !busy;
        BtnResetUpdateUrl.IsEnabled = !busy;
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
        UpdateStatusText.Classes.Set("problem", isError);
        UpdateStatusText.Classes.Set("good", !isError && isSuccess);
        UpdateStatusText.Classes.Set("info", !isError && !isSuccess);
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

    private void LoadUpdateSources(GuiSettings settings)
    {
        var saved = (settings.UpdateChannel, settings.UpdateUrl, settings.BetaUpdateUrl);
        if (_savedSources != null && _savedSources != saved) InvalidateUpdateCheck();
        _savedSources = saved;
        (_sourceChannel, _stableDraft, _betaDraft) = saved;
        ComboUpdateChannel.SelectedIndex = IsBeta ? 1 : 0;
        ShowSelectedSource();
    }

    private void ShowSelectedSource()
    {
        TxtUpdateUrl.Text = IsBeta ? _betaDraft : _stableDraft;
        UpdateSourceLabel.Text = IsBeta ? "测试版更新源" : "正式版更新源";
        UpdateChannelHint.Text = IsBeta
            ? "提前体验新功能，可能存在问题。切回正式版不会自动降级。"
            : "只接收正式发布的版本。保存后记住通道和地址。";
        UpdateChannelHint.Classes.Set("warning", IsBeta);
    }

    private void CaptureSourceDraft()
    {
        var text = TxtUpdateUrl.Text ?? string.Empty;
        if (IsBeta) _betaDraft = text;
        else _stableDraft = text;
    }

    private void OnUpdateChannelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingDesktopPrefs || _isUpdating || ComboUpdateChannel.SelectedIndex < 0) return;
        var channel = ComboUpdateChannel.SelectedIndex == 1 ? GuiSettings.Beta : GuiSettings.Stable;
        if (_sourceChannel == channel) return;
        CaptureSourceDraft();
        _sourceChannel = channel;
        InvalidateUpdateCheck();
        ShowSelectedSource();
        SetUpdateStatus("点击「保存更新源」记住通道和两路地址。");
    }

    private void OnResetUpdateUrlClick(object? sender, RoutedEventArgs e)
    {
        if (_isUpdating) return;
        InvalidateUpdateCheck();
        TxtUpdateUrl.Text = DefaultSource;
        SetUpdateStatus("已填入当前通道的 GitHub 默认地址，保存后生效。");
    }

    private void OnUpdateSourceChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdating || _checkedUpdateUrl == null) return;
        if (!string.Equals(_checkedUpdateUrl, TxtUpdateUrl.Text?.Trim(), StringComparison.Ordinal))
            InvalidateUpdateCheck();
    }

    private void InvalidateUpdateCheck()
    {
        _pendingUpdateManifest = null;
        _checkedUpdateUrl = null;
        BtnApplyUpdate.IsEnabled = false;
        UpdateInfoSubcard.IsVisible = false;
        SetUpdateStatus("更新源已变更，请重新检查更新。");
    }

    private void OnSaveUpdateUrlClick(object? sender, RoutedEventArgs e)
    {
        if (_isUpdating)
            return;

        InvalidateUpdateCheck();
        CaptureSourceDraft();
        var settings = GuiSettingsService.Load();
        settings.UpdateChannel = _sourceChannel;
        settings.UpdateUrl = _stableDraft;
        settings.BetaUpdateUrl = _betaDraft;
        if (GuiSettingsService.Save(settings, out var err))
        {
            LoadUpdateSources(settings);
            SetUpdateStatus(IsBeta ? "已选择测试版，更新源已保存。" : "已选择正式版，更新源已保存。", isSuccess: true);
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
            source = DefaultSource;
            TxtUpdateUrl.Text = source;
        }

        await RunCheckUpdateAsync(source, _sourceChannel);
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
                Title = "选择更新清单 (update-local.json 或 update.json)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("更新清单 (*.json)")
                    {
                        Patterns = ["*.json"]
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

    private async Task RunCheckUpdateAsync(string manifestSource, string? channel = null)
    {
        _pendingUpdateManifest = null;
        _checkedUpdateUrl = TxtUpdateUrl.Text?.Trim();
        UpdateInfoSubcard.IsVisible = false;
        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(_appCt);
        _updateOpCts = opCts;
        SetUpdateBusy(true, canCancel: true);
        SetUpdateStatus("正在读取更新清单并比对版本…", showProgress: true, progressPercent: null);

        try
        {
            var result = await UpdateService.CheckForUpdateAsync(manifestSource, ct: opCts.Token, updateChannel: channel);
            if (_appCt.IsCancellationRequested)
                return;

            if (!string.Equals(_checkedUpdateUrl, TxtUpdateUrl.Text?.Trim(), StringComparison.Ordinal))
            {
                InvalidateUpdateCheck();
                return;
            }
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

        if (!string.Equals(_checkedUpdateUrl, TxtUpdateUrl.Text?.Trim(), StringComparison.Ordinal))
        {
            InvalidateUpdateCheck();
            return;
        }

        var manifest = _pendingUpdateManifest;
        if (!await Confirm.AskAsync(this, "安装更新", $"将停止代理并注销各网卡会话，更新至 v{manifest.Version} 后重启程序。", "继续更新")) return;
        if (!ReferenceEquals(manifest, _pendingUpdateManifest) || _isUpdating || _appCt.IsCancellationRequested) return;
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
            if (opCts.IsCancellationRequested)
            {
                UpdateService.CleanupWorkDirectory(prepared.WorkDir);
                opCts.Token.ThrowIfCancellationRequested();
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
                UpdateService.CleanupWorkDirectory(prepared.WorkDir);
                throw new InvalidOperationException("无法确认核心退出，已中止更新。");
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
        if (_api is null || !_isInitialized || _isSyncingDesktopPrefs || CheckAutoStart is null)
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
        if (_api is null || !_isInitialized || _isSyncingDesktopPrefs || CheckStartMinimized is null)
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
        if (_api is null || !_isInitialized || _isSyncingDesktopPrefs || ComboCloseBehavior is null)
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

    private async void OnReloadClick(object? sender, RoutedEventArgs e)
    {
        if (_isDirty && !await Confirm.AskAsync(this, "重新加载设置", "未保存的修改将丢失。", "重新加载")) return;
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

    private async void OnDeleteAccountClick(object? sender, RoutedEventArgs e)
    {
        var target = sender is Button { Tag: string id } ? _accounts.FirstOrDefault(a => a.Id == id) : _editingAccount;
        if (target is null)
            return;

        if (_accounts.Count <= 1)
        {
            ShowFeedback("至少需要保留 1 个账号，无法删除", true);
            return;
        }

        if (!await Confirm.AskAsync(this, "删除认证账号",
            $"确定删除 {target.DisplayTitle}？保存后相关网卡需重新选择账号。", "删除")) return;
        var idx = _accounts.IndexOf(target);
        if (idx < 0) return;
        var removedId = target.Id;
        _accounts.Remove(target);

        if (string.Equals(_selectedAccountId, removedId, StringComparison.Ordinal))
            SetSelectedAccountForAuth(_accounts[0].Id);

        var nextIdx = Math.Clamp(idx, 0, _accounts.Count - 1);
        if (target == _editingAccount)
        {
            SetEditingAccount(_accounts[nextIdx]);
            EditPanel.IsVisible = false;
        }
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

        if (host.All(ch => char.IsAsciiDigit(ch) || ch == '.'))
            return IsValidIpv4(host);

        return host.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_')
            && Uri.CheckHostName(host) == UriHostNameType.Dns;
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

    private bool TryBuildFullSaveRequest(
        int webPort,
        out ConfigV2SaveRequestDto request,
        out List<string> literalKeepPasswordIds,
        out string errorMessage)
    {
        request = new ConfigV2SaveRequestDto();
        literalKeepPasswordIds = new List<string>();
        errorMessage = string.Empty;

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
                errorMessage = $"账号 {acc.Id} 的认证门户主机 (portal) 无效：请填写 IPv4 地址或可解析为 IPv4 的域名。暂不支持 IPv6，请勿包含协议、空格或端口。";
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
        if (!_hostAvailable || _api is null || _isSaving || _isRefreshing || _appCt.IsCancellationRequested)
            return;

        if (!_hasLoadedConfig || _loadedSnapshot is null)
        {
            ShowFeedback("尚未成功加载配置，请先点击「重新加载」。", true);
            return;
        }
        if (!int.TryParse(TxtWebPort.Text?.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var targetPort) || targetPort is < 1 or > 65535)
        {
            ShowFeedback("本地 API 首选端口必须为 1–65535 之间的整数。", true);
            return;
        }

        // A port-only edit or retry must not normalize and resubmit account fields.
        var portChanged = targetPort != _api.CurrentPort || TxtWebPort.Text != _loadedSnapshot.WebPortText;
        var portOnly = portChanged && !ComputeIsDirty(ignoreWebPort: true);
        ConfigV2SaveRequestDto? request = null;
        List<string> literalKeepPasswordIds = [];
        if (!portOnly && !TryBuildFullSaveRequest(targetPort, out request, out literalKeepPasswordIds, out var validationError))
        {
            ShowFeedback(validationError, true);
            return;
        }

        if (request is not null && (_loadedSnapshot.Enabled && !request.Config.Enabled || _accounts.Any(x => x.ClearPassword)) &&
            !await Confirm.AskAsync(this, "应用认证设置", "保存后将按当前设置停用认证或清除所选账号的密码，相关线路可能断开。", "保存并应用")) return;
        var effectiveOpTimeout = Math.Max(_loadedOpTimeout, request?.Config.OpTimeout ?? _loadedOpTimeout);

        _isSaving = true;
        UpdateEditorAvailability();
        BtnSaveApply.Content = "保存中…";

        ConfigV2ResponseDto? savedResp = null;

        try
        {
            ShowFeedback(string.Empty, false);
            _markUserMutation?.Invoke();

            // Step 1: POST /api/v2/config
            try
            {
                savedResp = request is null
                    ? await _api.PatchWebPortAsync(_revision, _selectedAccountId, targetPort, _appCt)
                    : await _api.SaveConfigV2Async(request, _appCt);
            }
            catch (ApiException ex) when (ex.StatusCode == 409)
            {
                ShowFeedback(ex.ErrorCode == "conflict" ? "配置已变更，请重新加载。" : ex.Message, true);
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

            // Only the native host knows when a pending port becomes the active binding.
            // All probes use its current port and token, including while disconnect is running.
            BtnSaveApply.Content = portChanged ? "切换端口…" : "确认应用中…";
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(effectiveOpTimeout * 2 + 5, 10, 610));
            var actualPort = 0;
            while (DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    var sys = await _api.GetSysStatusAsync(TimeSpan.FromSeconds(3), _appCt);
                    if (sys.ActiveRevision == savedResp.Revision && !sys.RestartPending && !sys.ApplyPending &&
                        (sys.PreferredWebPort == 0 || sys.PreferredWebPort == targetPort))
                    {
                        actualPort = ListeningPort(sys);
                        UpdateApiEndpoint(sys);
                        break;
                    }
                    if (sys.ActiveRevision > savedResp.Revision || !sys.ApplyPending)
                        break;
                }
                catch (Exception ex) when (!_appCt.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
                {
                    // The old socket may close between resolving and sending the request.
                }
                await Task.Delay(300, _appCt);
            }
            TryApplyConfigToUi(savedResp);
            if (actualPort == 0)
                ShowFeedback($"配置已保存（修订号 #{savedResp.Revision}），尚未确认生效。请检查核心服务状态和日志。", true);
            else if (actualPort != targetPort)
                ShowFeedback($"配置已应用。首选端口 {targetPort} 不可用，已自动切换至 127.0.0.1:{actualPort}。", false);
            else
                ShowFeedback($"配置已保存并应用（修订号 #{savedResp.Revision}，端口 {actualPort}）", false);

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
            _isSaving = false;
            UpdateEditorAvailability();
        }
    }
}
