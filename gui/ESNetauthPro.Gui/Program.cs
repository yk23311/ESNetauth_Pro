using System.Runtime.InteropServices;
using Avalonia;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\ESNetauth_Pro_SingleInstance";
    private const string ActivateEventName = @"Local\ESNetauth_Pro_ActivateEvent";

    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint FileTypeUnknown = 0x0000;

    private static readonly object ExitCleanupLock = new();
    private static Mutex? _instanceMutex;
    private static int _exitCleanupDone;

    internal static EventWaitHandle? ActivateWaitHandle { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--setup-hotspot-driver"]) return DriverProvisioning.Setup();
        if (args is ["--hotspot-worker", var pipeName])
        {
            int workerExit = HotspotWorker.RunChild(pipeName);
            TerminateCurrentProcessImmediately(workerExit);
            return workerExit;
        }
        if (IsHeadlessInvocation(args))
            return RunHeadless(args);

        if (OperatingSystem.IsWindows())
        {
            var instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var existingEvent))
                    {
                        using (existingEvent)
                            existingEvent.Set();
                    }
                }
                catch
                {
                    // Ignore activation IPC failure
                }

                instanceMutex.Dispose();
                return 0;
            }

            _instanceMutex = instanceMutex;

            try
            {
                ActivateWaitHandle = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            }
            catch
            {
                ActivateWaitHandle = null;
            }
        }

        int exitCode;
        try
        {
            exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            CleanupProcessResources();
        }

        // All managed & native cleanup (host stop, logout, logs, tray, single-instance mutex) is complete.
        // On Windows, bypass LdrShutdownProcess / DllMain(DLL_PROCESS_DETACH) where in-process Go c-shared
        // (mihomo.dll) + ANGLE/Skia/D3D11 DLLs can deadlock after NtTerminateProcess(NULL) kills worker threads.
        if (OperatingSystem.IsWindows())
        {
            TerminateCurrentProcessImmediately(exitCode);
        }

        return exitCode;
    }

    internal static void CleanupProcessResources()
    {
        if (Interlocked.Exchange(ref _exitCleanupDone, 1) != 0)
            return;

        lock (ExitCleanupLock)
        {
            if (CoreServiceLauncher.IsHostRunning)
            {
                // Keep bounded timeout so GUI graceful/OS shutdown caps cannot be bypassed.
                var fallbackTimeout = CoreServiceLauncher.StopAlreadyAttempted
                    ? TimeSpan.FromMilliseconds(200)
                    : TimeSpan.FromSeconds(3);
                CoreServiceLauncher.StopSync(fallbackTimeout);
            }

            try
            {
                ActivateWaitHandle?.Dispose();
            }
            catch
            {
                // Ignore handle cleanup failure during exit
            }
            ActivateWaitHandle = null;

            try
            {
                _instanceMutex?.Dispose();
            }
            catch
            {
                // Ignore mutex cleanup failure during exit
            }
            _instanceMutex = null;
        }
    }

    internal static void ForceExitProcess(int exitCode)
    {
        try
        {
            CleanupProcessResources();
        }
        catch
        {
            // Best-effort cleanup before forced exit
        }

        if (OperatingSystem.IsWindows())
        {
            TerminateCurrentProcessImmediately(exitCode);
        }

        Environment.Exit(exitCode);
    }

    private static void TerminateCurrentProcessImmediately(int exitCode)
    {
        try
        {
            Console.Out.Flush();
            Console.Error.Flush();
        }
        catch
        {
            // Ignore stream flush errors in WinExe
        }

        try
        {
            _ = TerminateProcess(GetCurrentProcess(), unchecked((uint)exitCode));
        }
        catch
        {
            // Fall back to CLR exit if P/Invoke fails unexpectedly
        }

        Environment.Exit(exitCode);
    }

    private static bool IsHeadlessInvocation(string[] args)
    {
        if (args.Length == 0)
            return false;

        foreach (var arg in args)
        {
            if (string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var first = args[0];
        return string.Equals(first, "--help", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(first, "-h", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(first, "--check-config", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(first, "once", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(first, "run", StringComparison.OrdinalIgnoreCase);
    }

    private static int RunHeadless(string[] args)
    {
        if (OperatingSystem.IsWindows())
            AttachConsoleForHeadless();

        try
        {
            if (!args.Any(a => a is "--help" or "-h" or "--check-config"))
            {
                try { RuleDataService.Current.Prepare(); }
                catch { Console.Error.WriteLine("国内规则库不可用，请在客户端中恢复内置库。"); }
            }
            return NativeHost.RunHeadlessMain(args);
        }
        catch (DllNotFoundException ex)
        {
            Console.Error.WriteLine($"无法加载核心组件 {NativeHost.DllName}：{ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"无界面模式运行失败：{ex.Message}");
            return 1;
        }
    }

    private static void AttachConsoleForHeadless()
    {
        var origIn = GetStdHandle(StdInputHandle);
        var origOut = GetStdHandle(StdOutputHandle);
        var origErr = GetStdHandle(StdErrorHandle);

        var hasIn = IsValidStdHandle(origIn);
        var hasOut = IsValidStdHandle(origOut);
        var hasErr = IsValidStdHandle(origErr);

        // Fully redirected output: never attach or allocate a console so scripts cannot hang on stdin.
        if (hasOut && hasErr)
            return;

        if (hasOut || hasErr)
        {
            // Partially redirected (e.g. stdout piped/redirected): attach parent console if available,
            // preserve redirected streams, and never bind stdin to the parent console when stdout is redirected.
            if (!AttachConsole(AttachParentProcess))
                return;

            if (hasIn) SetStdHandle(StdInputHandle, origIn);
            else if (hasOut) SetStdHandle(StdInputHandle, IntPtr.Zero);

            if (hasOut) SetStdHandle(StdOutputHandle, origOut);
            if (hasErr) SetStdHandle(StdErrorHandle, origErr);
            return;
        }

        // Interactive headless launch (neither stdout nor stderr redirected):
        // attach parent console when available, otherwise allocate a dedicated console window.
        if (!AttachConsole(AttachParentProcess))
        {
            if (!AllocConsole())
                return;
        }

        if (hasIn) SetStdHandle(StdInputHandle, origIn);
    }

    private static bool IsValidStdHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            return false;
        return GetFileType(handle) != FileTypeUnknown;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
}
