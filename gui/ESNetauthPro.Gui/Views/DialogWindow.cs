using Avalonia;
using Avalonia.Controls;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

/// <summary>Shared window frame for owned dialogs. Closing the title bar never confirms an action.</summary>
public class DialogWindow : Window
{
    public DialogWindow()
    {
        Icon = AppIconFactory.CreateIcon();
        ShowInTaskbar = false;
        CanMinimize = false;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 52;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty && change.Property != OffScreenMarginProperty)
            return;
        if (Content is not Grid root) return;
        var maximized = WindowState == WindowState.Maximized;
        root.Margin = maximized ? OffScreenMargin : default;
        foreach (var child in root.Children)
            if (child is DialogTitleBar bar) bar.SetMaximized(maximized);
    }
}
