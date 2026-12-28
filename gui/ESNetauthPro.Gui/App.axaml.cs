using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.Styling;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui;

public partial class App : Application
{
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MainWindow? _mainWindow;
    private TrayIcon? _trayIcon;
    private ManualResetEventSlim? _activateListenerStop;
    private int _shutdownWatchdogStarted;

    private static readonly TimeSpan ShutdownWatchdogTimeout = TimeSpan.FromMilliseconds(1500);

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += OnDesktopShutdownRequested;

            var settings = GuiSettingsService.Load();
            RequestedThemeVariant = settings.DarkMode ? ThemeVariant.Dark : ThemeVariant.Light;
            _ = Task.Run(() =>
            {
                UpdateService.CleanupStaleWorkDirectories(AppContext.BaseDirectory);
                GuiSettingsService.MigrateLegacyAutoStartIfNeeded();
            });
            var args = desktop.Args ?? [];
            var startMinimized = settings.StartMinimizedToTray ||
                                 args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase) ||
                                               string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            _mainWindow = new MainWindow();
            SetupTrayIcon();
            StartSingleInstanceActivationListener();

            if (startMinimized)
            {
                _mainWindow.StartBackgroundInitialization();
            }
            else
            {
                desktop.MainWindow = _mainWindow;
                _mainWindow.StartBackgroundInitialization();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTrayIcon()
    {
        var showItem = new NativeMenuItem("显示主窗口");
        showItem.Click += (_, _) => ShowMainWindow();

        var exitItem = new NativeMenuItem("退出认证并关闭");
        exitItem.Click += (_, _) =>
        {
            if (_mainWindow is not null)
                _ = _mainWindow.RequestGracefulExitFromTrayAsync();
        };

        var menu = new NativeMenu();
        menu.Items.Add(showItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = AppIconFactory.CreateIcon(),
            ToolTipText = "ESNetauth_Pro",
            IsVisible = true,
            Menu = menu
        };
        _trayIcon.Clicked += (_, _) => ShowMainWindow();

        TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
    }

    public void ShowMainWindow()
    {
        if (_mainWindow is null || _desktop is null)
            return;

        if (_desktop.MainWindow is null)
            _desktop.MainWindow = _mainWindow;

        if (!_mainWindow.IsVisible)
            _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;

        _mainWindow.Activate();
    }

    private void StartSingleInstanceActivationListener()
    {
        var activateHandle = Program.ActivateWaitHandle;
        if (activateHandle is null)
            return;

        var stopEvent = new ManualResetEventSlim(false);
        _activateListenerStop = stopEvent;

        var thread = new Thread(() =>
        {
            var handles = new[] { activateHandle, stopEvent.WaitHandle };
            while (!stopEvent.IsSet)
            {
                try
                {
                    var index = WaitHandle.WaitAny(handles);
                    if (index == 0)
                        Dispatcher.UIThread.Post(ShowMainWindow);
                    else
                        break;
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "SingleInstanceActivateListener"
        };
        thread.Start();
    }

    private void StopSingleInstanceActivationListener()
    {
        var stopEvent = Interlocked.Exchange(ref _activateListenerStop, null);
        if (stopEvent is not null)
        {
            try
            {
                stopEvent.Set();
            }
            catch
            {
                // Ignore cleanup failure
            }
        }
    }

    private void StartShutdownWatchdog()
    {
        if (Interlocked.Exchange(ref _shutdownWatchdogStarted, 1) != 0)
            return;

        // Background safety net: if Avalonia's message loop fails to unwind within 1.5s after
        // CompleteShutdown(), force-exit cleanly without affecting the normal exit path (~35ms).
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(ShutdownWatchdogTimeout);
            Program.ForceExitProcess(0);
        })
        {
            IsBackground = true,
            Name = "ShutdownWatchdog"
        };
        watchdog.Start();
    }

    public void CompleteShutdown()
    {
        StartShutdownWatchdog();
        StopSingleInstanceActivationListener();
        DisposeTrayIcon();

        try
        {
            if (Dispatcher.UIThread.CheckAccess())
                _desktop?.Shutdown();
            else
                Dispatcher.UIThread.Post(() => _desktop?.Shutdown());
        }
        catch
        {
            Program.ForceExitProcess(0);
        }
    }

    private void OnDesktopShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        StopSingleInstanceActivationListener();
        if (_mainWindow is not null && !_mainWindow.IsExitCompleted)
        {
            _mainWindow.PerformOsShutdownCleanup();
        }

        DisposeTrayIcon();
        StartShutdownWatchdog();
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is not null)
        {
            var icon = _trayIcon;
            _trayIcon = null;
            try
            {
                icon.IsVisible = false;
                TrayIcon.SetIcons(this, null);
                icon.Dispose();
            }
            catch
            {
                // Best-effort tray teardown during shutdown
            }
        }
    }
}
