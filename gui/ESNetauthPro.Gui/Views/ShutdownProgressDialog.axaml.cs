using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui.Views;

public enum ShutdownDialogResult
{
    Completed,
    ForceExit,
    Cancel
}

public partial class ShutdownProgressDialog : Window
{
    private static readonly IBrush ErrorFg = new SolidColorBrush(Color.Parse("#B91C1C"));
    private static readonly IBrush NormalFg = new SolidColorBrush(Color.Parse("#374151"));

    private readonly Func<Action<string>, Task<(bool Ok, string Message)>> _runCleanup;
    private bool _isBusy;
    private ShutdownDialogResult _result = ShutdownDialogResult.Cancel;

    public ShutdownProgressDialog()
        : this(_ => Task.FromResult((true, string.Empty)))
    {
    }

    public ShutdownProgressDialog(Func<Action<string>, Task<(bool Ok, string Message)>> runCleanup)
    {
        InitializeComponent();
        Icon = AppIconFactory.CreateIcon();
        _runCleanup = runCleanup;
        Opened += async (_, _) => await ExecuteCleanupAsync();
        Closing += (_, e) =>
        {
            if (_isBusy)
                e.Cancel = true;
        };
    }

    public async Task<ShutdownDialogResult> RunAsync(Window? owner)
    {
        if (owner is not null && owner.IsVisible)
        {
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            await ShowDialog(owner);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var tcs = new TaskCompletionSource();
            Closed += (_, _) => tcs.TrySetResult();
            Show();
            await tcs.Task;
        }
        return _result;
    }

    private async Task ExecuteCleanupAsync()
    {
        _isBusy = true;
        BtnTitleClose.IsEnabled = false;
        TitleText.Text = "正在执行退出保护…";
        DetailText.Foreground = NormalFg;
        DetailText.Text = "正在关闭系统代理、TUN 虚拟网卡、代理内核并注销主/副会话…";
        BusyBar.IsVisible = true;
        ActionPanel.IsVisible = false;

        try
        {
            var (ok, message) = await _runCleanup(msg =>
            {
                Dispatcher.UIThread.Post(() => DetailText.Text = msg);
            });

            if (ok)
            {
                _result = ShutdownDialogResult.Completed;
                _isBusy = false;
                Close();
                return;
            }

            TitleText.Text = "部分退出注销未确认";
            DetailText.Foreground = ErrorFg;
            DetailText.Text = string.IsNullOrWhiteSpace(message)
                ? "校园网会话注销未收到门户确认，您可以重试或选择仍要退出。"
                : $"{message}\n代理和内核已尝试关闭，您可以重试注销或选择“仍要退出”。";
            BusyBar.IsVisible = false;
            ActionPanel.IsVisible = true;
        }
        catch (Exception ex)
        {
            TitleText.Text = "安全退出遇到错误";
            DetailText.Foreground = ErrorFg;
            DetailText.Text = $"清理过程异常：{ex.Message}\n您可以重试或选择“仍要退出”。";
            BusyBar.IsVisible = false;
            ActionPanel.IsVisible = true;
        }
        finally
        {
            _isBusy = false;
            BtnTitleClose.IsEnabled = true;
        }
    }

    private async void OnRetryClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        await ExecuteCleanupAsync();
    }

    private void OnForceExitClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        _result = ShutdownDialogResult.ForceExit;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        _result = ShutdownDialogResult.Cancel;
        Close();
    }
}
