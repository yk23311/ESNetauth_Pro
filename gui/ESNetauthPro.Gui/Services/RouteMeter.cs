using System.Runtime.InteropServices;
using System.Text.Json;

namespace ESNetauthPro.Gui.Services;

internal sealed class RouteMeter
{
    private sealed record Totals(DateOnly Day, long Direct, long Proxied, long Blocked = 0, long LastBlocked = 0);
    private readonly long[] _loops = new long[2];
    internal long Blocked { get; private set; }
    internal long LastBlocked { get; private set; }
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
            {
                (Direct, Proxied) = (saved.Direct, saved.Proxied);
                if (saved.Blocked >= 0 && saved.LastBlocked is >= 0 and < 253402214400)
                    (Blocked, LastBlocked) = (saved.Blocked, saved.LastBlocked);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    internal void ResetGateway()
    {
        _sources[1] = default;
        _loops[1] = 0;
    }

    private void EnsureDay(DateOnly today)
    {
        if (_day != today)
        {
            _day = today;
            Direct = Proxied = Blocked = LastBlocked = 0;
            _dirty = true;
        }
    }

    internal void RecordLoops(DateOnly today, bool gateway, long blocked, long lastUnix)
    {
        EnsureDay(today);
        ref long previous = ref _loops[gateway ? 1 : 0];
        if (blocked < 0 || previous == blocked) return;
        long delta = blocked < previous ? blocked : blocked - previous;
        previous = blocked;
        // A delayed snapshot can arrive after midnight. Consume its baseline
        // without attributing a previous day's events to the new day.
        if (delta == 0 || lastUnix is <= 0 or >= 253402214400 ||
            DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(lastUnix).LocalDateTime) != today) return;
        Blocked += Math.Min(long.MaxValue - Blocked, delta);
        LastBlocked = Math.Max(LastBlocked, lastUnix);
        _dirty = true;
    }

    internal void Record(DateOnly today, bool gateway, long direct, long proxied)
    {
        EnsureDay(today);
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
                JsonSerializer.Serialize(stream, new Totals(_day, Direct, Proxied, Blocked, LastBlocked));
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

    internal static (long Direct, long Proxy) ReadCore() => ReadPair("mihomo_route_totals");
    internal static (long Blocked, long LastUnix) ReadLoops() => ReadPair("mihomo_loop_stats");

    private static (long, long) ReadPair(string symbol)
    {
        if (!OperatingSystem.IsWindows()) return default;
        var module = Module(Path.Combine(AppContext.BaseDirectory, "mihomo.dll"));
        if (module == IntPtr.Zero || !NativeLibrary.TryGetExport(module, symbol, out var address))
            return default;
        Marshal.GetDelegateForFunctionPointer<ReadTotals>(address)(out var direct, out var proxy);
        return (direct, proxy);
    }
}
