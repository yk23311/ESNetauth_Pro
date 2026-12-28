using Avalonia.Controls;
using Avalonia.Interactivity;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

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

    public LinkList() => InitializeComponent();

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
        if (Items.ItemsSource is not LinkRow[] previous || !previous.SequenceEqual(rows))
            Items.ItemsSource = rows;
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
        if (command is "force_logout" or "disconnect")
        {
            var label = command == "force_logout" ? "强制注销" : "断开连接";
            if (!await Confirm.AskAsync(this, label, $"「{card.Label}」上的网络连接可能中断。", label)) return;
        }
        await RunAsync(api => api.LinkCommandAsync(card.Id, command, _ct), $"「{card.Label}」操作已提交。");
    }

    private async void OnAction(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LinkDto card }) return;
        if (!card.Enabled || (card.State == "auth_required" && !card.CanAuthenticate))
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
        await dialog.ShowDialog(owner);
        if (dialog.Patch is not null) await SaveAsync(dialog.Patch);
        else if (dialog.Command is not null) await CommandAsync(card, dialog.Command);
    }
}
