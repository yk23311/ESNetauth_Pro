using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public partial class ConnectionsView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private ApiClient? _api;
    private CancellationToken _appCt;
    private CancellationTokenSource? _request;
    private Window? _window;
    private Visual[] _ancestors = [];
    private ConnectionSnapshot? _snapshot;
    private bool _selected, _paused;
    private int _page;
    private DateTime _updated;

    public ConnectionsView()
    {
        InitializeComponent();
        LiveSearch.TextChanged += (_, _) => ResetPage();
        LiveFilter.SelectionChanged += (_, _) => ResetPage();
        _timer.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) =>
        {
            _window = TopLevel.GetTopLevel(this) as Window;
            _ancestors = this.GetSelfAndVisualAncestors().ToArray();
            foreach (var visual in _ancestors) visual.PropertyChanged += VisibilityChanged;
            UpdatePolling();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            foreach (var visual in _ancestors) visual.PropertyChanged -= VisibilityChanged;
            _ancestors = [];
            _window = null;
            UpdatePolling();
        };
    }

    public void Configure(ApiClient api, CancellationToken ct)
    {
        _request?.Cancel();
        _api = api;
        _appCt = ct;
        UpdatePolling();
    }

    public void SetPageActive(bool active)
    {
        _selected = active;
        if (!active)
        {
            _snapshot = null;
            LiveRows.ItemsSource = null;
            LiveEmptyPanel.IsVisible = true;
            LivePager.IsVisible = false;
            LiveEmpty.Text = "正在读取电脑内核的活跃连接…";
            LiveSummary.Text = "电脑内核连接";
            LiveStatus.Text = "等待刷新";
            _page = 0;
            _paused = false;
            BtnLivePause.Content = "暂停更新";
        }
        UpdatePolling();
    }

    private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowBase.IsActiveProperty || e.Property == Window.WindowStateProperty ||
            e.Property == IsEffectivelyEnabledProperty || e.Property == IsVisibleProperty)
        {
            // Parent visibility changes propagate after the property notification.
            Dispatcher.UIThread.Post(UpdatePolling);
        }
    }

    private bool CanRefresh => _selected && _api != null && !_appCt.IsCancellationRequested &&
        IsEffectivelyEnabled && IsEffectivelyVisible && _window is { IsActive: true, WindowState: not WindowState.Minimized };

    private void UpdatePolling()
    {
        if (!CanRefresh || _paused)
        {
            _timer.Stop();
            _request?.Cancel();
            return;
        }
        if (_timer.IsEnabled) return;
        _timer.Start();
        Refresh();
    }

    private async void Refresh(bool manual = false)
    {
        if (!CanRefresh)
        {
            _timer.Stop();
            return;
        }
        if (_request != null || (!manual && _paused)) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_appCt);
        _request = request;
        BtnLiveRefresh.IsEnabled = false;
        try
        {
            var json = await _api!.GetConnectionsAsync(request.Token);
            var snapshot = await Task.Run(() => ConnectionSnapshot.Parse(json, request.Token), request.Token);
            if (!request.IsCancellationRequested && CanRefresh) PresentSnapshot(snapshot);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested && CanRefresh)
            {
                // Do not show raw controller errors, URLs or a stale list as current.
                _snapshot = null;
                LiveRows.ItemsSource = null;
                LiveEmptyPanel.IsVisible = true;
                LivePager.IsVisible = false;
                LiveSummary.Text = "电脑内核连接";
                LiveEmpty.Text = "暂时无法读取连接，请确认电脑已开启网络代理或链路聚合。";
                LiveStatus.Text = _paused ? "自动更新已暂停" : "等待下次刷新";
            }
        }
        finally
        {
            _request = null;
            BtnLiveRefresh.IsEnabled = true;
            // A quick tab switch can return here while the cancelled request
            // finishes. Keep at most one request in flight.
            if (request.IsCancellationRequested && CanRefresh && !_paused)
                Dispatcher.UIThread.Post(() => Refresh());
        }
    }

    public void PresentSnapshot(ConnectionSnapshot snapshot)
    {
        _snapshot = snapshot;
        _updated = DateTime.Now;
        LiveSummary.Text = $"共 {snapshot.Rows.Count} 条　直连 {snapshot.DirectCount}　代理 {snapshot.ProxyCount}" +
            (snapshot.UnknownCount == 0 ? "" : $"　未识别 {snapshot.UnknownCount}");
        SetStatus();
        RenderPage();
    }

    private void SetStatus()
    {
        string state = _paused ? "自动更新已暂停" : "每 3 秒更新";
        LiveStatus.Text = _snapshot == null ? state : $"电脑内核 · {_updated:HH:mm:ss} · {state}";
    }

    private void RenderPage()
    {
        if (_snapshot == null) return;
        var page = _snapshot.Page(LiveSearch.Text, (ConnectionFilter)Math.Max(0, LiveFilter.SelectedIndex), _page);
        _page = page.Index;
        LiveRows.ItemsSource = page.Rows;
        LiveEmptyPanel.IsVisible = page.Matches == 0;
        LiveEmpty.Text = _snapshot.Rows.Count == 0 ? "暂无活跃连接" : "未找到匹配的连接，请更换关键词或出口。";
        LivePager.IsVisible = page.PageCount > 1;
        LivePageNumber.Text = $"共 {page.Matches} 条　第 {page.Index + 1} / {page.PageCount} 页";
        BtnLivePrevious.IsEnabled = page.Index > 0;
        BtnLiveNext.IsEnabled = page.Index + 1 < page.PageCount;
    }

    private void OnPause(object? sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        BtnLivePause.Content = _paused ? "继续更新" : "暂停更新";
        if (_snapshot == null) LiveEmpty.Text = _paused ? "已暂停，可手动刷新。" : "正在读取电脑内核的活跃连接…";
        SetStatus();
        UpdatePolling();
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => Refresh(manual: true);
    private void ResetPage() { _page = 0; RenderPage(); }
    private void OnPrevious(object? sender, RoutedEventArgs e) { _page--; RenderPage(); }
    private void OnNext(object? sender, RoutedEventArgs e) { _page++; RenderPage(); }
}
