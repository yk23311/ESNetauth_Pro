using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

// Advance the display between host polls, including when a laptop resumes.
// This control never sends commands and never changes the connection state.
public sealed class ExpiryNotice : TextBlock
{
    public static readonly StyledProperty<LinkDto?> LinkProperty =
        AvaloniaProperty.Register<ExpiryNotice, LinkDto?>(nameof(Link));
    public LinkDto? Link { get => GetValue(LinkProperty); set => SetValue(LinkProperty, value); }
    protected override Type StyleKeyOverride => typeof(TextBlock);

    private DispatcherTimer? _timer;
    private long _receivedAt;

    public ExpiryNotice()
    {
        IsVisible = false;
        AttachedToVisualTree += (_, _) => RenderTime();
        DetachedFromVisualTree += (_, _) => _timer?.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != LinkProperty) return;
        _receivedAt = Environment.TickCount64;
        IsVisible = Link?.WaitingExpiry == true;
        RenderTime();
    }

    private void RenderTime()
    {
        if (Link is not { WaitingExpiry: true } link || !this.IsAttachedToVisualTree())
        {
            _timer?.Stop();
            return;
        }
        long elapsed = (Environment.TickCount64 - _receivedAt) / 1000;
        Text = link.ExpiryMessage(elapsed);
        if (elapsed >= link.ExpiryRemaining)
        {
            _timer?.Stop();
            return;
        }
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => RenderTime();
        }
        _timer.Start();
    }
}

public partial class LinkList : UserControl
{
    private ApiClient? _api;
    private Func<Task>? _refresh;
    private Action? _mutate;
    private Action<string, bool>? _feedback;
    private CancellationToken _ct;
    private ConfigV2ResponseDto? _config;
    private LinksSnapshot? _links;
    private bool _busy;

    private readonly ObservableCollection<LinkRow> _rows = [];
    private LinkEditor? _editor;

    public LinkList()
    {
        InitializeComponent();
        Items.ItemsSource = _rows;
    }

    public void Initialize(ApiClient api, Func<Task> refresh, Action mutate, CancellationToken ct, Action<string, bool> feedback)
    {
        _api = api;
        _refresh = refresh;
        _mutate = mutate;
        _ct = ct;
        _feedback = feedback;
    }

    public void Update(LinksSnapshot? links, ConfigV2ResponseDto? config)
    {
        _links = links;
        _config = config;
        var rows = links?.Visible.Select(link => LinkRow.From(link, config, links.PrimaryId)).ToArray() ?? [];
        Items.Classes.Set("compact", rows.Length >= 3);
        // A changing WLAN countdown must not recreate controls for unrelated cards.
        while (_rows.Count > rows.Length) _rows.RemoveAt(_rows.Count - 1);
        for (int i = 0; i < rows.Length; i++)
        {
            if (i == _rows.Count) _rows.Add(rows[i]);
            else if (_rows[i] != rows[i]) _rows[i] = rows[i];
        }
        _editor?.UpdateStatus(links);
        Empty.IsVisible = rows.Length == 0;
        Empty.Text = links is null ? "网卡状态暂不可用，正在重试…" : links.Links.Count > 0
            ? "暂无物理网卡，可在网卡设置中显示虚拟网卡。" : "未发现网卡，接入后会自动显示。";
        Notice.Text = links?.Pending == true ? "正在等待旧会话注销，确认后应用网卡设置…" : links?.Error;
        Notice.IsVisible = !string.IsNullOrWhiteSpace(Notice.Text);
        Items.IsEnabled = !_busy && links?.Pending == false;
    }

    public Task SaveAsync(LinkPatch patch) => RunAsync(async api =>
    {
        await api.PatchLinksAsync(patch, _ct);
        _feedback?.Invoke("正在确认网卡设置…", false);
        await LinkUpdate.AwaitCommitAsync(patch, api.GetLinksAsync, _ct);
    }, "网卡设置已应用。");

    private async Task RunAsync(Func<ApiClient, Task> action, string success)
    {
        if (_api is null || _busy || _ct.IsCancellationRequested || !IsEffectivelyEnabled) return;
        _busy = true;
        Items.IsEnabled = false;
        try
        {
            _mutate?.Invoke();
            await action(_api);
            _feedback?.Invoke(success, false);
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
        catch (Exception ex) { _feedback?.Invoke($"网卡操作失败，{ex.Message}", true); }
        finally
        {
            _mutate?.Invoke();
            if (_refresh is not null) await _refresh();
            _busy = false;
            Items.IsEnabled = _links?.Pending == false;
        }
    }

    public async Task CommandAsync(LinkDto card, string command)
    {
        if (_links is null || _links.Pending) return;
        var current = _links.Links.FirstOrDefault(c => c.Id == card.Id);
        if (current is null || current.WaitingExpiry != card.WaitingExpiry) return;
        if (current.WaitingExpiry && (command == "reauth" ||
            command == "connect" && !current.ExpiryPaused ||
            command == "disconnect" && !current.ExpiryAutoAuth)) return;
        if (command is "force_logout" or "disconnect")
        {
            var pause = current.WaitingExpiry && command == "disconnect";
            var label = pause ? "暂停重连" : command == "force_logout" ? "强制注销" : "断开连接";
            var detail = pause ? $"旧会话到期后，「{card.Label}」将保持断开。"
                               : $"「{card.Label}」上的网络连接可能中断。";
            if (!await Confirm.AskAsync(this, label, detail, label)) return;
            if (_links?.Links.FirstOrDefault(c => c.Id == card.Id)?.WaitingExpiry != current.WaitingExpiry) return;
        }
        // 202 is only a queue acknowledgement. The card shows the real outcome.
        await RunAsync(api => api.LinkCommandAsync(card.Id, command, _ct), string.Empty);
    }

    private async void OnAction(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LinkDto card }) return;
        if (card.WaitingExpiry)
            await CommandAsync(card, card.ExpiryPaused ? "connect" : "disconnect");
        else if (!card.Enabled || (card.State == "auth_required" && !card.CanAuthenticate))
            await EditAsync(card);
        else await CommandAsync(card, card.IsActive ? "disconnect" : "connect");
    }

    private async void OnEdit(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LinkDto card }) await EditAsync(card);
    }

    private async Task EditAsync(LinkDto card)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _links is null) return;
        var dialog = new LinkEditor();
        dialog.LoadCard(_links, card, _config);
        _editor = dialog;
        try { await dialog.ShowDialog(owner); }
        finally { _editor = null; }
        if (dialog.Patch is not null) await SaveAsync(dialog.Patch);
        else if (dialog.Command is not null && _links?.Links.FirstOrDefault(c => c.Id == card.Id) is { } current)
            await CommandAsync(current, dialog.Command);
    }
}
