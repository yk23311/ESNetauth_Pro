using System.Buffers.Binary;
using ESNetauthPro.Gui.Services;

static void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
}

Check(typeof(GatewayOptions).GetProperty("Legacy")==null, "No compatibility fallback in gateway settings");
Check(typeof(IHotspotSharing).GetMethod("Attach")==null,"No ICS switching capability for new sessions");
Check(typeof(ISharingJournal).GetMethod("Save")==null,"Recovery must never create new sharing records");
Check(typeof(GatewayState).GetProperty("Devices")!=null,"Gateway state needs active device counts");
foreach (var old in new[] { "HotspotRoute","HotspotController","IHotspotRelay","HotspotRelay" })
    Check(typeof(HotspotGateway).Assembly.GetType("ESNetauthPro.Gui.Services." + old)==null, "Retired sharing type " + old);
NetworkCases.Run();
MobileCases.Run();
SharingCases.Run();
Console.WriteLine("PASS  Simulated Windows hotspot, explicit previous-version sharing recovery and external edits");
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
