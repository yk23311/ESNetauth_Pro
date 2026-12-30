using System.Runtime.InteropServices;
using System.Text.Json;

namespace ESNetauthPro.Gui.Services;

internal sealed class RouteMeter
{
    private sealed record Totals(DateOnly Day, long Direct, long Proxied);
    private readonly string _file;
    private DateOnly _day;
    private readonly (long Direct, long Proxy)[] _sources = new (long,long)[2];
    private bool _dirty;
    internal long Direct { get; private set; }
    internal long Proxied { get; private set; }

    internal RouteMeter(string directory, DateOnly today)
    {
        _day = today;
        _file = Path.Combine(directory, "route-traffic.json");
        try
        {
            var f = new FileInfo(_file);
            if (!f.Exists || f.Length > 1024 || f.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            var saved = JsonSerializer.Deserialize<Totals>(File.ReadAllBytes(_file));
            if (saved?.Day == today && saved.Direct >= 0 && saved.Proxied >= 0)
                (Direct, Proxied) = (saved.Direct, saved.Proxied);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    internal void ResetGateway() => _sources[1] = default;

    internal void Record(DateOnly today, bool gateway, long direct, long proxied)
    {
        if (_day != today)
        {
            _day = today;
            Direct = Proxied = 0;
            _dirty = true;
        }
        if (direct < 0 || proxied < 0) return;
        ref var prev = ref _sources[gateway ? 1 : 0];
        if (prev == (direct, proxied)) return;
        static long Add(long total, long now, long before) =>
            total + Math.Min(long.MaxValue - total, now >= before ? now - before : now);
        Direct = Add(Direct, direct, prev.Direct);
        Proxied = Add(Proxied, proxied, prev.Proxy);
        prev = (direct, proxied);
        _dirty = true;
    }

    internal void Save()
    {
        if (!_dirty) return;
        var temp = _file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, new Totals(_day, Direct, Proxied));
            File.Move(temp, _file, true);
            _dirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { try { File.Delete(temp); } catch { } }
    }

    // The host keeps the Go runtime loaded. Never load a DLL just to poll totals.
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr Module(string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadTotals(out long direct, out long proxy);

    internal static (long Direct, long Proxy) ReadCore()
    {
        if (!OperatingSystem.IsWindows()) return default;
        var module = Module(Path.Combine(AppContext.BaseDirectory, "mihomo.dll"));
        if (module == IntPtr.Zero || !NativeLibrary.TryGetExport(module, "mihomo_route_totals", out var address))
            return default;
        Marshal.GetDelegateForFunctionPointer<ReadTotals>(address)(out var direct, out var proxy);
        return (direct, proxy);
    }
}
