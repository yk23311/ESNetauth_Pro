using Avalonia.Controls;
using Avalonia.Interactivity;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public enum CloseConfirmAction
{
    Cancel,
    HideToTray,
    Exit
}

public sealed record CloseConfirmDecision(CloseConfirmAction Action, bool RememberChoice);

public partial class CloseConfirmDialog : Window
{
    private CloseConfirmDecision _decision = new(CloseConfirmAction.Cancel, false);

    public CloseConfirmDialog()
    {
        InitializeComponent();
        Icon = AppIconFactory.CreateIcon();
    }

    public async Task<CloseConfirmDecision> ShowDialogAsync(Window owner)
    {
        await ShowDialog(owner);
        return _decision;
    }

    private void OnHideToTrayClick(object? sender, RoutedEventArgs e)
    {
        _decision = new CloseConfirmDecision(CloseConfirmAction.HideToTray, CheckRemember.IsChecked == true);
        Close();
    }

    private void OnExitClick(object? sender, RoutedEventArgs e)
    {
        _decision = new CloseConfirmDecision(CloseConfirmAction.Exit, CheckRemember.IsChecked == true);
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _decision = new CloseConfirmDecision(CloseConfirmAction.Cancel, false);
        Close();
    }
}
