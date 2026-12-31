using Avalonia.Controls;
using Avalonia.Interactivity;
using ESNetauthPro.Gui.Models;

namespace ESNetauthPro.Gui.Views;

public partial class LinkEditor : DialogWindow
{
    private LinksSnapshot _links = new();
    private ConfigV2ResponseDto? _config;
    private LinkDto? _source;
    public LinkPatch? Patch { get; private set; }
    public string? Command { get; private set; }

    public LinkEditor() => InitializeComponent();

    public void LoadCard(LinksSnapshot links, LinkDto card, ConfigV2ResponseDto? config)
    {
        _links = links;
        _config = config;
        CardName.Text = card.Label;
        ToolTip.SetTip(CardName, card.Id);
        Enable.IsChecked = card.Enabled;
        Mode.SelectedIndex = card.Mode switch { "campus" => 1, "direct" => 2, _ => 0 };
        Client.SelectedIndex = card.Auth == "mobile" ? 1 : 0;
        Account.Items.Add(new ComboBoxItem { Content = "不分配账号", Tag = "" });
        Account.Items.Add(new ComboBoxItem { Content = "跟随默认账号", Tag = "@default" });
        foreach (var item in config?.Config?.Accounts ?? [])
            Account.Items.Add(new ComboBoxItem { Content = $"{LinkPresentation.Mask(item.Username)} · {item.Id}", Tag = item.Id });
        var selected = Account.Items.OfType<ComboBoxItem>().FirstOrDefault(x => (string?)x.Tag == card.AccountId);
        if (selected is null)
        {
            selected = new ComboBoxItem { Content = $"原账号 · {card.AccountId}", Tag = card.AccountId };
            Account.Items.Add(selected);
        }
        Account.SelectedItem = selected;
        Aggregate.IsChecked = card.Aggregate;
        Weight.Text = Math.Clamp(card.Weight, 1, 100).ToString();
        Weight.IsVisible = links.WeightMode == "manual";
        WeightLabel.Text = Weight.IsVisible ? "手动权重（1–100）" : "自动权重";
        WeightHint.Text = Weight.IsVisible
            ? $"当前有效权重 {card.EffectiveWeight}，数值越大分配的新连接越多。"
            : $"当前权重 {card.EffectiveWeight}，切换为手动分配后可修改。";
        SetPrimary.IsEnabled = card.Id != links.PrimaryId && card.Enabled && card.Present;
        if (card.Id == links.PrimaryId) SetPrimary.Content = "已是主网卡";
        _source = card;
        UpdateStatus(links);
        UpdateOptions();
    }

    // Refresh only the live status, leaving unsaved edits intact.
    public void UpdateStatus(LinksSnapshot? links)
    {
        var card = links?.Links.FirstOrDefault(c => c.Id == _source?.Id);
        ExpiryHint.Link = card;
        if (card is null)
        {
            CardInfo.Text = "暂时无法确认网卡状态";
            Reauth.IsEnabled = Logout.IsEnabled = false;
            return;
        }
        CardInfo.Text = $"{card.StateText} · {(card.Ipv4.Length > 0 ? card.Ipv4 : "暂无 IPv4")} · " +
                        (card.SpeedMbps > 0 ? $"{card.SpeedMbps} Mbps" : "速率未知") +
                        (!card.WaitingExpiry && card.Error.Length > 0 ? $"\n{card.Error}" : "");
        bool available = card.Enabled && card.Present && card.Up && !card.Busy && !links!.Pending;
        Reauth.IsEnabled = available && card.CanAuthenticate && !card.WaitingExpiry;
        Logout.IsEnabled = available && card.Mode != "direct" && !card.IsOpen;
    }

    private static string Value(ComboBox combo) => (string?)((ComboBoxItem?)combo.SelectedItem)?.Tag ?? "";

    private LinkDto Draft() => _source! with
    {
        Mode = Value(Mode), AccountId = Value(Mode) == "direct" ? "" : Value(Account), Auth = Value(Client),
        Enabled = Enable.IsChecked == true, Aggregate = Aggregate.IsChecked == true
    };

    private void OnChoiceChanged(object? sender, RoutedEventArgs e) => UpdateOptions();

    private void UpdateOptions()
    {
        if (_source is null) return;
        var draft = Draft();
        Account.IsEnabled = draft.Mode != "direct";
        Client.IsEnabled = Account.IsEnabled && draft.AccountId.Length > 0;
        Weight.IsEnabled = draft.Aggregate && _links.WeightMode == "manual";
        var other = LinkPresentation.Occupant(_links, _config, draft);
        AccountHint.Classes.Set("warning", other is not null);
        AccountHint.Text = other is not null
            ? other.WaitingExpiry
                ? $"「{other.Label}」仍保留该账号的{draft.Client}会话，请等待到期。"
                : $"「{other.Label}」正在使用该账号的{draft.Client}。认证前请先断开，或更换账号或认证方式。"
            : draft.Mode == "direct" ? "普通网络无需认证，只检查能否访问互联网。"
            : "同一账号可同时使用一个 Windows 端和一个安卓端。自动识别时，无需认证的网络不占名额。";
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (_source is not { } old) return;
        var draft = Draft();
        var weight = old.Weight;
        if (Weight.IsEnabled && !LinkPresentation.ValidWeight(Weight.Text, out weight))
        {
            Error.Text = "请输入 1–100 的整数权重。";
            return;
        }
        if (draft.Enabled && draft.Mode == "campus" && draft.AccountId.Length == 0)
        {
            Error.Text = "请为校园网选择认证账号。";
            return;
        }
        if (draft == old && weight == old.Weight) { Close(); return; }
        if (old.IsActive && (!draft.Enabled || draft.Mode != old.Mode || draft.AccountId != old.AccountId || draft.Auth != old.Auth) &&
            !await Confirm.AskAsync(this, "修改已连接线路", "应用新的认证设置可能会断开该线路并注销原会话。", "继续修改")) return;

        Patch = new LinkPatch
        {
            Revision = _links.Revision, Id = old.Id, Enabled = draft.Enabled, Mode = draft.Mode,
            AccountId = draft.AccountId, Auth = draft.Auth, Aggregate = draft.Aggregate, Weight = weight
        };
        Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    private async Task<bool> MayRunAsync()
    {
        if (_source is not { } source) return false;
        if (Draft() == source && (!Weight.IsEnabled || Weight.Text == source.Weight.ToString())) return true;
        return await Confirm.AskAsync(this, "放弃修改", "本次操作将使用已保存的网卡设置。", "放弃并继续");
    }

    private async void OnPrimary(object? sender, RoutedEventArgs e)
    {
        if (!await MayRunAsync()) return;
        Patch = new LinkPatch { Revision = _links.Revision, PrimaryId = _source!.Id };
        Close();
    }

    private async void OnReauth(object? sender, RoutedEventArgs e)
    {
        if (!await MayRunAsync()) return;
        Command = "reauth";
        Close();
    }

    private async void OnLogout(object? sender, RoutedEventArgs e)
    {
        if (!await MayRunAsync()) return;
        Command = "force_logout";
        Close();
    }
}
