using System.Text.Json;
using ESNetauthPro.Gui.Models;

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

var snapshot = ConnectionSnapshot.Parse("""
{"connections":[
  {"metadata":{"network":"tcp","processPath":"C:\\Users\\private\\CloudMusic\\cloudmusic.exe","destinationIP":"198.18.1.5","host":"music.163.com","destinationPort":"443"},"upload":1024,"download":8192,
   "chains":["na-w-2-7","dual-direct"],"providerChains":["na-links"],"rule":"GeoSite","rulePayload":"CN"},
  {"metadata":{"network":"udp","process":"service.exe","destinationIP":"2001:db8::1","destinationPort":123},
   "chains":["na-e-2-0","na-windows-direct"],"providerChains":["na-links"],"rule":"AND","rulePayload":"(private)"},
  {"metadata":{"network":"tcp","host":"example.org"},"chains":["na-w-1-0","dual-direct","private","proxy-select"],"rule":"Match"},
  {"metadata":{"network":"tcp","sniffHost":"edge.example.org"},"chains":["na-primary-direct","private"],"providerChains":["na-links","sub"]},
  {"metadata":{"network":"udp","host":"https://private@host.invalid/q?private=1","destinationIP":"10.0.0.5","destinationPort":"0","inboundUser":"private"},
   "chains":["unrecognized","private"],"providerChains":["private"],"rule":"private?secret","upload":-5},
  {"metadata":{"network":"udp","process":"C:\\private\\sample.exe","host":"other.test"},"chains":["DIRECT"]},
  {"metadata":{},"providerChains":null,"chains":null,"rule":"PROCESS-NAME","rulePayload":"C:\\private\\sample.exe"},
  42,null,{"metadata":false}
]}
""");
Check(snapshot.Rows.Count == 7, "Malformed records must not take down the page");
Check(snapshot.DirectCount == 3 && snapshot.ProxyCount == 2 && snapshot.UnknownCount == 2, "Route totals");
var music = snapshot.Page("CLOUDmusic", ConnectionFilter.Direct, 0).Rows.Single();
Check(snapshot.Page("网易云音乐", ConnectionFilter.All, 0).Rows.Single()==music, "Search by application name");
Check(music.Target == "music.163.com:443" && music.Process == "cloudmusic.exe", "Domain and application identity");
Check(music.Network == "TCP" && music.Rule == "GeoSite · CN" && music.Route == "聚合直连", "Display metadata");
Check(music.Upload == 1024 && music.Download == 8192 && music.Exit.Contains("Wi-Fi"), "Traffic and egress");
Check(snapshot.Page("2001:db8",ConnectionFilter.All,0).Rows.Single().Target=="[2001:db8::1]:123", "IPv6 endpoint");
Check(snapshot.Page("example.org",ConnectionFilter.Proxy,0).Rows.Count==2, "Proxy chain overrides dialer route");
Check(snapshot.Page("udp",ConnectionFilter.Unknown,0).Rows.Single().Upload==0, "Unknown classification and bad counters");
Check(snapshot.Page("missing",ConnectionFilter.All,15).Rows.Count==0, "Empty results");
Check(!JsonSerializer.Serialize(snapshot).Contains("private"), "Raw paths, chain labels and credentials are private");
Check(ConnectionSnapshot.Parse("""{"connections":null}""").Rows.Count==0,"No connections in kernel");
foreach (var invalid in new[]{ "{}", "null", """{"connections":false}""", "{" })
{
    try { ConnectionSnapshot.Parse(invalid); throw new Exception("Malformed response accepted"); }
    catch(JsonException) { }
}

try { ConnectionSnapshot.Parse("""{"connections":[]}""",new CancellationToken(true)); throw new Exception("Cancelled snapshot parsed"); }
catch (OperationCanceledException) { }

var many = ConnectionSnapshot.Parse(JsonSerializer.Serialize(new { connections = Enumerable.Range(1, 2013)
    .Select(i=>new {metadata = new {host=$"example-{i}.test"}, start=DateTimeOffset.UnixEpoch.AddSeconds(i)}) }));
var page = many.Page("", ConnectionFilter.All, 9000);
Check(page.Index==201 && page.PageCount==202 && page.Rows.Count==3 && page.Rows[^1].Target=="example-1.test", "Clamped pages and ordering");
Check(many.Page("", ConnectionFilter.All, -1).Rows[0].Target=="example-2013.test","Newest first");
Check(many.Page("example-2",ConnectionFilter.All,0).Rows.Count==10,"Page limit applies after filtering");
Console.WriteLine("PASS  Live connection route priority, display safety, traffic, search, empty states and 2,013-row pagination (synthetic)");
