using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public partial class LogsView : UserControl
{
    private readonly ObservableCollection<LogFileDto> _files = new();
    private ApiClient? _api;
    private CancellationToken _appCt;
    private CancellationTokenSource? _loadFileCts;
    private long _loadFileSeq;
    private bool _isInitialized;
    private bool _isRefreshingList;
    private bool _isUpdatingSelection;
    private string? _selectedFileName;
    private string _raw = "";
    private LogEntry[] _entries = [];
    private int _filter;

    public LogsView()
    {
        InitializeComponent();
        _isInitialized = true;
        LogFilesListBox.ItemsSource = _files;
    }

    public void Initialize(ApiClient api, CancellationToken appCt)
    {
        _api = api;
        _appCt = appCt;
    }

    public async Task RefreshAsync()
    {
        if (_api is null || _isRefreshingList || _appCt.IsCancellationRequested)
            return;

        _isRefreshingList = true;
        BtnRefreshLogs.IsEnabled = false;
        try
        {
            ShowError(string.Empty);
            var list = await _api.GetLogsListAsync(_appCt);
            if (_appCt.IsCancellationRequested)
                return;

            LogsDirText.Text = string.IsNullOrWhiteSpace(list.Dir)
                ? "查看核心服务运行日志"
                : $"日志目录：{list.Dir}";

            var desired = _selectedFileName;
            if (string.IsNullOrWhiteSpace(desired) ||
                !list.Files.Any(f => string.Equals(f.Name, desired, StringComparison.Ordinal)))
            {
                desired = !string.IsNullOrWhiteSpace(list.Current)
                    ? list.Current
                    : list.Files.FirstOrDefault()?.Name;
            }

            _isUpdatingSelection = true;
            try
            {
                _files.Clear();
                foreach (var f in list.Files)
                    _files.Add(f);

                var targetItem = _files.FirstOrDefault(f => string.Equals(f.Name, desired, StringComparison.Ordinal));
                LogFilesListBox.SelectedItem = targetItem;
                _selectedFileName = targetItem?.Name;
            }
            finally
            {
                _isUpdatingSelection = false;
            }

            if (!string.IsNullOrWhiteSpace(_selectedFileName))
            {
                await LoadLogFileAsync(_selectedFileName);
            }
            else
            {
                _loadFileSeq++;
                _loadFileCts?.Cancel();
                SelectedFileTitle.Text = "暂无日志文件";
                SetContent("", []);
            }
        }
        catch (OperationCanceledException) when (_appCt.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowError($"加载日志列表失败：{ex.Message}");
        }
        finally
        {
            BtnRefreshLogs.IsEnabled = true;
            _isRefreshingList = false;
        }
    }

    private async Task LoadLogFileAsync(string fileName)
    {
        if (_api is null || _appCt.IsCancellationRequested)
            return;

        var seq = ++_loadFileSeq;
        _loadFileCts?.Cancel();
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(_appCt);
        _loadFileCts = localCts;
        var ct = localCts.Token;

        SelectedFileTitle.Text = fileName;
        SetContent("", []);
        try
        {
            ShowError(string.Empty);
            var text = await _api.GetLogContentAsync(fileName, ct);
            if (seq != _loadFileSeq || ct.IsCancellationRequested)
                return;

            var entries = await Task.Run(() => LogEntry.ParseAll(text), ct);
            if (seq == _loadFileSeq && !ct.IsCancellationRequested) SetContent(text, entries);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _appCt.IsCancellationRequested)
        {
            // Superseded by a newer log selection or window closing
        }
        catch (Exception ex)
        {
            if (seq != _loadFileSeq)
                return;

            ShowError($"读取日志 {fileName} 失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_loadFileCts, localCts))
                _loadFileCts = null;
        }
    }

    private void SetContent(string text, LogEntry[] entries)
    {
        _raw = text;
        _entries = entries;
        FilterRows();
    }

    private void OnSearch(object? sender, TextChangedEventArgs e)
    {
        if (_isInitialized) FilterRows();
    }

    private void OnFilter(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out _filter))
            FilterRows();
    }

    private void OnRaw(object? sender, RoutedEventArgs e)
    {
        Table.IsVisible = !Table.IsVisible;
        LogContentBox.IsVisible = !Table.IsVisible;
        BtnRaw.Content = Table.IsVisible ? "查看原文" : "返回列表";
        FilterRows();
    }

    private void FilterRows()
    {
        All.Classes.Set("selected", _filter == 0);
        Info.Classes.Set("selected", _filter == 1);
        Warn.Classes.Set("selected", _filter == 2);
        var query = Query.Text?.Trim() ?? "";
        bool all = _filter == 0 && query.Length == 0;
        var matches = all ? _entries : _entries.Where(row => row.Matches(query, _filter)).ToArray();
        Rows.ItemsSource = matches;
        EmptyLogs.IsVisible = matches.Length == 0;
        LogContentBox.Text = !LogContentBox.IsVisible ? "" : all ? _raw :
            string.Join(Environment.NewLine, matches.Reverse().Select(x => x.Raw));
    }

    private void ShowError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            FeedbackBanner.IsVisible = false;
            return;
        }

        FeedbackText.Text = message;
        FeedbackBanner.IsVisible = true;
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private async void OnLogFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingSelection || LogFilesListBox is null) return;
        if (LogFilesListBox.SelectedItem is not LogFileDto file || string.IsNullOrWhiteSpace(file.Name))
            return;

        _selectedFileName = file.Name;
        await LoadLogFileAsync(file.Name);
    }

    private void OnWrapChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isInitialized || CheckWrapText is null || LogContentBox is null) return;
        bool wrap = CheckWrapText.IsChecked == true;
        Rows.Classes.Set("nowrap", !wrap);
        ScrollViewer.SetHorizontalScrollBarVisibility(Rows, wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        LogContentBox.TextWrapping = wrap
            ? TextWrapping.Wrap
            : TextWrapping.NoWrap;
    }
}
