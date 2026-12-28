using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ESNetauthPro.Gui.Views;

public partial class DialogTitleBar : UserControl
{
    public DialogTitleBar() => InitializeComponent();

    public bool CanClose
    {
        get => CloseButton.IsEnabled;
        set => CloseButton.IsEnabled = value;
    }

    internal void SetMaximized(bool maximized)
    {
        MaxGlyph.IsVisible = !maximized;
        RestoreGlyph.IsVisible = maximized;
        ToolTip.SetTip(MaxButton, maximized ? "还原" : "最大化");
    }

    private void OnMaximize(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window { CanResize: true } window)
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnClose(object? sender, RoutedEventArgs e)
    {
        if (CanClose && TopLevel.GetTopLevel(this) is Window window) window.Close();
    }
}
