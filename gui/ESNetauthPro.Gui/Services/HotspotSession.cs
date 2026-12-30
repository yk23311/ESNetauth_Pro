using ESNetauthPro.Gui.Models;
using System.Net;
using System.Runtime.InteropServices;

namespace ESNetauthPro.Gui.Services;

// MainWindow serializes commands on a background thread. The lease lives only
// for this explicit request. Refresh and recovery have no path to StartTethering.
internal sealed class HotspotSession : IHotspotPlatform
{
    private sealed record Lease(HotspotNetwork Network, long Stamp, Guid? StartedOn, string? Upstream);

    private readonly IHotspotPlatform _platform;
    private readonly Func<HotspotNetwork, long> _stamp;
    private readonly HotspotMobile.Command _command;
    private readonly HotspotGateway _gateway;
    private Lease? _lease;
    private int _missed;
    private string _notice = "";

    public HotspotSession(IHotspotPlatform platform, IHotspotSharing sharing, IGatewayWorker worker,
        Func<HotspotNetwork, long>? stamp = null, HotspotMobile.Command? command = null)
    {
        _platform = platform;
        _stamp = stamp ?? CreationTime;
        _command = command ?? HotspotMobile.RunAsync;
        _gateway = new(this, sharing, worker);
    }

    public GatewayState State
    {
        get
        {
            var state = _gateway.State;
            if (_notice.Length == 0) return state;
            return state with { Detail = (state.Detail + " " + _notice).Trim() };
        }
    }
    public bool OwnsSession => _lease != null || _gateway.OwnsSession;
    public GatewayStats? LastStats => _gateway.LastStats;
    public string[] Nodes => _gateway.Nodes;
    public void InspectRecovery() => _gateway.InspectRecovery();

    // A Wi-Fi Direct adapter may be reused with the same GUID and IP. An
    // observed identity change permanently invalidates this particular lease.
    HotspotSnapshot IHotspotPlatform.Inspect()
    {
        var snapshot = _platform.Inspect();
        if (_lease is not { } lease || !SameNetwork(lease, snapshot))
        {
            _lease = null;
            throw new InvalidOperationException("Windows 热点已关闭或发生变化，请重新开启共享。");
        }
        return snapshot;
    }

    private bool SameNetwork(Lease lease, HotspotSnapshot snapshot) =>
        snapshot.Network == lease.Network && _stamp(lease.Network) == lease.Stamp &&
        (lease.Upstream == null || snapshot.Upstream == null || snapshot.Upstream == lease.Upstream);

    public async Task<bool> ApplyAsync(GatewayPlan plan, LinksSnapshot links, CancellationToken ct,
        Func<CancellationToken, Task<GatewayPlan>>? afterAcquire = null)
    {
        _notice = "";
        _missed = 0;
        bool applied = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_lease == null)
            {
                InspectRecovery();
                if (_gateway.State.Pending) return false;
                await AcquireAsync(links, ct).ConfigureAwait(false);
                if (afterAcquire != null) plan = await afterAcquire(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            applied = _gateway.ApplyEdit(plan, ct);
            if (ct.IsCancellationRequested && _gateway.State.Enabled) _gateway.Stop();
        }
        catch (OperationCanceledException) { _gateway.Stop("已取消热点共享。"); }
        catch (Exception ex) { _gateway.Fail(ex); }
        if (!_gateway.State.Enabled) await ReleaseAsync().ConfigureAwait(false);
        return applied && _gateway.State.Enabled;
    }

    private async Task AcquireAsync(LinksSnapshot links, CancellationToken ct)
    {
        Guid? startedOn = null;
        var snapshot = await InspectAsync(ct).ConfigureAwait(false);
        if (snapshot.Network == null)
        {
            if (!snapshot.CanStart) throw new InvalidOperationException(snapshot.Detail);
            var source = links.Links
                .Where(l => l.Physical && l.IsActive && l.Online &&
                    !l.Name.Equals(WindowsHotspotPlatform.TunName, StringComparison.OrdinalIgnoreCase) &&
                    !l.Name.Equals(GatewayPlan.Device, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(l => l.Id.Equals(links.PrimaryId, StringComparison.OrdinalIgnoreCase))
                .Select(l => Guid.TryParse(l.Id, out var id) ? id : Guid.Empty)
                .FirstOrDefault(id => id != Guid.Empty);
            if (source == Guid.Empty)
                throw new InvalidOperationException("没有可共享的在线物理网卡，请检查主网卡或先在 Windows 设置中开启移动热点。");
            ct.ThrowIfCancellationRequested();
            // After WinRT has accepted the start, finish identifying the adapter
            // even if exit was requested, so a confirmed start can be undone.
            if (await HotspotMobile.ChangeAsync(false, source, () => !ct.IsCancellationRequested, _command)
                    .ConfigureAwait(false))
                startedOn = source;
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                do
                {
                    snapshot = await InspectAsync(ready.Token).ConfigureAwait(false);
                    if (snapshot.Network != null) break;
                    await Task.Delay(250, ready.Token).ConfigureAwait(false);
                } while (true);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                throw new InvalidOperationException($"未能确认移动热点网卡，未接管流量，请检查 Windows 热点状态。{snapshot.Detail}");
            }
        }
        var stamp = _stamp(snapshot.Network);
        if (stamp <= 0)
            throw new InvalidOperationException("无法确认本次热点网卡身份，请检查 Windows 移动热点状态。");
        _lease = new(snapshot.Network, stamp, startedOn, snapshot.Upstream);
    }

    private Task<HotspotSnapshot> InspectAsync(CancellationToken ct) =>
        Task.Run(_platform.Inspect, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

    public async Task RefreshAsync(Func<GatewayPlan>? plan)
    {
        if (!_gateway.State.Enabled) return;
        try
        {
            if (plan == null)
            {
                if (++_missed >= 3) throw new InvalidOperationException("持续无法获取电脑网络状态，请检查代理服务。");
                _gateway.RefreshCurrent();
            }
            else
            {
                _missed = 0;
                _gateway.Refresh(plan());
            }
        }
        catch (Exception ex) { _gateway.Fail(ex); }
        if (!_gateway.State.Enabled) await ReleaseAsync().ConfigureAwait(false);
    }

    public async Task<bool> StopAsync(bool recover = false)
    {
        if (_gateway.OwnsSession || recover) _gateway.Stop(recover: recover);
        var stopped = await ReleaseAsync().ConfigureAwait(false);
        return stopped && !_gateway.State.Pending;
    }

    private async Task<bool> ReleaseAsync()
    {
        // Preserve the lease for an explicit retry until the worker has released the adapter.
        if (_gateway.OwnsSession) return false;
        // Never retry a stale stop, even when the Windows helper times out.
        var lease = _lease;
        _lease = null;
        if (lease?.StartedOn is not { } source) return true;
        try
        {
            var current = await InspectAsync(default).ConfigureAwait(false);
            if (!SameNetwork(lease, current)) return true;
            return await HotspotMobile.ChangeAsync(true, source,
                () => _stamp(lease.Network) == lease.Stamp, _command).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _notice = ex is InvalidOperationException ? ex.Message : "未确认热点关闭，请检查 Windows 移动热点状态。";
            return false;
        }
    }

    // Read-only IP Helper query. x64 layout of MIB_UNICASTIPADDRESS_ROW
    // (Windows SDK netioapi.h). No default route or sharing-source mutation.
    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private struct UnicastRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint Address;
        [FieldOffset(32)] public ulong Luid;
        [FieldOffset(72)] public long Created;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint ConvertInterfaceGuidToLuid(in Guid guid, out ulong luid);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetUnicastIpAddressEntry(ref UnicastRow row);

    private static long CreationTime(HotspotNetwork ap)
    {
        if (!OperatingSystem.IsWindows() || !Guid.TryParse(ap.Id, out var id) ||
            !IPAddress.TryParse(ap.Address, out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            ConvertInterfaceGuidToLuid(in id, out var luid) != 0) return 0;
        var row = new UnicastRow { Family = 2, Luid = luid, Address = BitConverter.ToUInt32(address.GetAddressBytes()) };
        return GetUnicastIpAddressEntry(ref row) == 0 ? row.Created : 0;
    }
}
