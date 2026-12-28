using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace ESNetauthPro.Gui.Services;

public static class NativeHost
{
    public const string DllName = "ESNetauthProHost.dll";

    static NativeHost()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeHost).Assembly, ResolveLibrary);
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            var candidate = Path.Combine(Path.GetFullPath(baseDir), DllName);
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, DllImportSearchPath.ApplicationDirectory, out var defaultHandle))
            return defaultHandle;

        return IntPtr.Zero;
    }

    public static bool IsRunning => esnetauth_host_is_running() != 0;

    public static bool ExitRequested => esnetauth_host_exit_requested() != 0;

    public static int Port => esnetauth_host_port();

    internal static string Token => Marshal.PtrToStringUTF8(esnetauth_host_token()) ?? string.Empty;

    public static string LastError
    {
        get
        {
            var buf = new byte[1024];
            var len = esnetauth_host_copy_last_error(buf, (UIntPtr)buf.Length);
            if (len == UIntPtr.Zero)
                return string.Empty;

            var nulIdx = Array.IndexOf(buf, (byte)0);
            var byteCount = nulIdx >= 0 ? nulIdx : Math.Min((int)len, buf.Length);
            return byteCount <= 0 ? string.Empty : Encoding.UTF8.GetString(buf, 0, byteCount);
        }
    }

    public static int Start(string? configPath, string? probeUrl, out string error)
    {
        var rc = esnetauth_host_start(configPath, probeUrl);
        error = rc == 0 ? string.Empty : LastError;
        return rc;
    }

    public static void Stop()
    {
        esnetauth_host_stop();
    }

    public static bool Stop(uint timeoutMs)
    {
        return esnetauth_host_stop_timeout(timeoutMs) != 0;
    }

    public static int RunHeadlessMain(string[] args)
    {
        var progName = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(progName))
            progName = "ESNetauth_Pro";

        var argvStrings = new List<string>(args.Length + 1) { progName };
        foreach (var arg in args)
        {
            if (!string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase))
                argvStrings.Add(arg);
        }

        var ptrs = new IntPtr[argvStrings.Count + 1];
        try
        {
            for (var i = 0; i < argvStrings.Count; i++)
                ptrs[i] = Marshal.StringToHGlobalUni(argvStrings[i]);
            ptrs[argvStrings.Count] = IntPtr.Zero;

            return esnetauth_headless_main(argvStrings.Count, ptrs);
        }
        finally
        {
            for (var i = 0; i < argvStrings.Count; i++)
            {
                if (ptrs[i] != IntPtr.Zero)
                    Marshal.FreeHGlobal(ptrs[i]);
            }
        }
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int esnetauth_host_start(
        [MarshalAs(UnmanagedType.LPWStr)] string? configPath,
        [MarshalAs(UnmanagedType.LPWStr)] string? probeUrl);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void esnetauth_host_stop();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int esnetauth_host_stop_timeout(uint timeoutMs);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int esnetauth_host_is_running();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int esnetauth_host_exit_requested();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int esnetauth_host_port();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr esnetauth_host_token();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern UIntPtr esnetauth_host_copy_last_error([Out] byte[] buf, UIntPtr cap);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int esnetauth_headless_main(int argc, [In] IntPtr[] argv);
}
