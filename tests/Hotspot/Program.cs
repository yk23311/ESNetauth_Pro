using System.Buffers.Binary;
using System.Net.Sockets;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

static void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
}

NetworkCases.Run();
MobileCases.Run();
SharingCases.Run();
RouteCases.Run();
Console.WriteLine("PASS  Simulated mobile hotspot, ICS, rollback, on-link selection, route lifetime, delayed registration, metrics and external edits (memory tables)");
GatewayCases.Run();
NdisCases.Run();
IngressCases.Run();
Console.WriteLine("PASS  Windows adapter selection, overlapping subnets and ICS pairing (synthetic)");

var table = new byte[28];
table[0] = 1;
table[4] = 2;
table[8] = 127;
table[11] = 1;
BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(12), 7899);
BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(24), 172);
Check(ProxyOwner.HasListener(table, 7899, 172), "loopback port ownership");
Check(!ProxyOwner.HasListener(table, 7899, 173), "foreign process");
Check(!ProxyOwner.HasListener(table, 9099, 172), "wrong port");
Check(!ProxyOwner.HasListener(table.AsSpan(0, 27), 7899, 172), "truncated table");
table[8] = table[11] = 0;
Check(!ProxyOwner.HasListener(table, 7899, 172), "wildcard listener");
Console.WriteLine("PASS  Local port ownership (synthetic TCP table)");

var ap = new HotspotNetwork("one", "192.168.137.1", 24, "hotspot");
var platform = new FakePlatform { Snapshot = new(ap, false, false, "手动代理") };
var relay = new FakeRelay();
var owned = true;
var service = new HotspotController(platform, relay, p => owned && p == 7899);
var core = new ProxyStatusDto { Running = true, LinkAggregation = true, ApiReady = true };
await service.RefreshAsync(core);
Check(platform.Calls == 0 && !service.State.Enabled && !relay.Listening, "disabled by default");
service.SetUseProxy(false);
Check(!service.State.UseProxy && !relay.Listening && !service.State.Enabled, "preselect direct route without opening port");
service.SetEnabled(true);
core.ApiReady = false;
await service.RefreshAsync(core);
Check(platform.Calls == 0 && !relay.Listening, "kernel not ready");
core.ApiReady = true;
core.LinkAggregation = false;
await service.RefreshAsync(core);
Check(platform.Calls == 0 && !relay.Listening, "no proxy or aggregation");
core.LinkAggregation = true;
await service.RefreshAsync(core);
Check(service.State is { Address: "192.168.137.1", Port: 7898, ClientCount: 3 } && relay.Starts == 1, "aggregation only");
core.NetworkProxy = true;
core.TunNow = true;
await service.RefreshAsync(core);
Check(service.State is { TunEnabled: true, TunShared: false } && relay.Starts == 1, "TUN + proxy + aggregation");
Check(!relay.UseProxy && service.State.Status.Contains("仅链路聚合"), "proxy bypass while desktop is proxied");
service.SetUseProxy(true);
Check(!relay.Listening && core.NetworkProxy && core.TunNow, "changing the hotspot must not toggle the desktop");
await service.RefreshAsync(core);
Check(service.State.UseProxy && relay.UseProxy && relay.Listening, "resume desktop rules");
platform.Snapshot = new(ap with { Address = "192.168.8.1" }, true, true, "已共享");
relay.Port = 50412;
await service.RefreshAsync(core);
Check(service.State is { TunShared: true, Port: 50412, Address: "192.168.8.1" } && relay.Starts == 3, "TUN ICS and address change");
platform.Snapshot = new(null, true, false, "等待热点");
await service.RefreshAsync(core);
Check(service.State is { Status: "等待热点", Port: 0, Address: "" } && !relay.Listening, "hotspot off");
platform.Snapshot = new(ap, true, false, "");
core.LinkAggregation = false;
await service.RefreshAsync(core);
Check(relay.Listening && service.State.Port > 0, "proxy only, hotspot recovery");
service.SetUseProxy(false);
await service.RefreshAsync(core);
Check(!relay.UseProxy && service.State.Status.Contains("主网卡直连"), "direct without aggregation");
owned = false;
await service.RefreshAsync(core);
Check(!relay.Listening && service.State.Port == 0, "foreign process takeover");
owned = true;
relay.Fail = true;
await service.RefreshAsync(core);
Check(!relay.Listening && service.State.Port == 0, "bind failed");
relay.Fail = false;
await service.RefreshAsync(core);
Check(relay.Listening, "recovered");
await service.RefreshAsync(null);
Check(!relay.Listening && service.State.Port == 0, "status unavailable");
platform.Block = new(false);
var pending = service.RefreshAsync(core);
service.SetEnabled(false);
service.SetEnabled(true);
var refreshed = service.RefreshAsync(core);
Check(refreshed.IsCompleted, "re-enabled service reused a pending inspection");
platform.Block.Set();
await pending;
Check(!relay.Listening && service.State.Port == 0, "pending inspection reopened listener");
await service.RefreshAsync(core);
Check(relay.Listening && !relay.UseProxy, "fresh inspection after cancellation");
service.SetEnabled(false);
Check(!relay.Listening && !service.State.Enabled, "shutdown");
Console.WriteLine("PASS  Opt-in, proxy/aggregation/TUN, rebind, pause, recovery and cancellation (fakes)");

await RelayCases.RunAsync();
Console.WriteLine("PASS  TCP relay, filtering, half-close, port conflict, ownership loss and shutdown (loopback)");

sealed class FakePlatform : IHotspotPlatform
{
    public required HotspotSnapshot Snapshot;
    public int Calls;
    public ManualResetEventSlim? Block;
    public HotspotSnapshot Inspect()
    {
        Interlocked.Increment(ref Calls);
        Block?.Wait(TimeSpan.FromSeconds(2));
        return Snapshot;
    }
}

sealed class FakeRelay : IHotspotRelay
{
    private HotspotNetwork? _active;
    public int Starts;
    public bool Fail;
    public int Port = 7898;
    public bool Listening => _active != null;
    public int ClientCount => Listening ? 3 : 0;
    public bool UseProxy;
    public int Start(HotspotNetwork network, bool useProxy)
    {
        UseProxy = useProxy;
        if (Fail) throw new SocketException((int)SocketError.AddressAlreadyInUse);
        if (network != _active) ++Starts;
        _active = network;
        return Port;
    }
    public void Stop() => _active = null;
}
