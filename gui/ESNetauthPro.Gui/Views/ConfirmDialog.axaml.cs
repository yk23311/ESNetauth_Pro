using Avalonia.Interactivity;

namespace ESNetauthPro.Gui.Views;

public partial class ConfirmDialog : DialogWindow
{
    public ConfirmDialog() => InitializeComponent();

    public ConfirmDialog(string title, string reason, string action) : this()
    {
        Heading.Text = title;
        Reason.Text = reason;
        AcceptButton.Content = action;
    }

    internal static ConfirmDialog UpdateNotice(string message)
    {
        var dialog = new ConfirmDialog("程序已更新，请手动重启", message, "知道了")
        {
            Title = "更新提示"
        };
        dialog.CancelButton.IsVisible = false;
        dialog.AcceptButton.Classes.Set("danger", false);
        dialog.AcceptButton.Classes.Set("primary", true);
        dialog.AcceptButton.IsDefault = true;
        return dialog;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);
}
