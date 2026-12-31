using System.Text.Json;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

int checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    checks++;
}

var config = new ConfigV2ResponseDto
{
    SelectedAccountId = "one",
    Config = new ConfigBodyDto
    {
        Accounts = [
            new() { Id = "one", Username = "10112341234" },
            new() { Id = "same", Username = "10112341234" },
            new() { Id = "other", Username = "other" }
        ]
    }
};
const string response = """
{
  "revision":7, "show_virtual":false, "weight_mode":"manual", "primary_id":"a", "pending":false, "error":"",
  "links":[
    {"id":"a","name":"LAN","kind":"ethernet","physical":true,"present":true,"up":true,"enabled":true,"ipv4":"192.0.2.8",
     "mode":"auto","account_id":"@default","auth":"windows","aggregate":true,"weight":12,"effective_weight":12,
     "speed_mbps":1000,"state":"online","online":true,"no_auth":false,"busy":false,"error":""},
    {"id":"b","name":"Other","kind":"other","physical":false,"present":true,"up":true,"enabled":true,
     "mode":"direct","account_id":"","auth":"mobile","aggregate":true,"weight":1,"effective_weight":1,
     "speed_mbps":54,"state":"open","online":true,"no_auth":true,"busy":false,"error":""}
  ]
}
""";
var snapshot = JsonSerializer.Deserialize<LinksSnapshot>(response)!;
var first = snapshot.Links[0];
var open = snapshot.Links[1];
Check(snapshot.Revision == 7 && snapshot.WeightMode == "manual", "snapshot");
Check(snapshot.Visible.Single() == first && first.StateText == "已认证", "physical first");
Check(first.SpeedMbps == 1000 && first.EffectiveWeight == 12 && first.Ipv4 == "192.0.2.8", "card details");
var row = LinkRow.From(first, config, snapshot.PrimaryId);
Check(row.IsPrimary && row.Details.Contains("101****1234") && !row.Details.Contains("10112341234"), "masked row");
Check(open.StateText == "无需认证" && !open.CanAuthenticate, "open network");
Check(LinkPresentation.Summary(snapshot, true) == "2 条线路已连接", "multiple connections");
Check(LinkPresentation.Summary(new LinksSnapshot(), true) == "未发现网卡", "empty list");
Check(new LinksSnapshot { ShowVirtual = true, Links = snapshot.Links }.Visible.Count() == 2, "show virtual");
Check(new LinksSnapshot { Links = Enumerable.Repeat(first, 128).ToList() }.Visible.Count() == 128, "unbounded list");
Check((first with { State = "conflict", Online = false }).StateText == "账号冲突", "conflict text");
Check((first with { Present = false }).StateText == "网卡已移除", "hot removal");
Check(LinkPresentation.Uptime(90061000) == "25:01:01", "uptime");
var next = first with { Id = "new", AccountId = "same", Online = false, State = "idle" };
Check(LinkPresentation.Occupant(snapshot, config, next) == first, "same username on second ID");
Check(LinkPresentation.Occupant(snapshot, config, next with { Auth = "mobile" }) is null, "different client");
Check(LinkPresentation.Occupant(snapshot, config, next with { AccountId = "other" }) is null, "different account");
Check(LinkPresentation.Occupant(snapshot, config, next with { Mode = "direct" }) is null, "direct exempt");
Check(LinkPresentation.Occupant(new() { Links = [first with { State = "open", NoAuth = true }] }, config, next) is null,
    "auto open network does not reserve");
Check(LinkPresentation.Occupant(new() { Links = [first with { State = "stopping", Online = false }] }, config, next) is not null,
    "unconfirmed logout");
var waiting = JsonSerializer.Deserialize<LinkDto>("""
{"id":"w","name":"WLAN","physical":true,"present":true,"up":true,"enabled":true,"auth":"mobile","account_id":"one",
 "state":"waiting_expiry","expiry_remaining":1800,"expiry_auto_auth":true,"error":"网卡 IP 已变化"}
""")!;
var waitingRow = LinkRow.From(waiting, config, "a");
Check(waiting.StateText == "等待到期" && !waitingRow.Good && !waitingRow.Problem && !waitingRow.HasError, "expiry is pending, not error");
Check(waitingRow.CanRun && waitingRow.Primary == "暂停", "can pause pending recovery");
Check(LinkRow.From(waiting with { ExpiryAutoAuth = false, ExpiryPaused = true }, config, "a").Primary == "解除暂停", "can unpause");
Check(!LinkRow.From(waiting with { ExpiryAutoAuth = false }, config, "a").CanRun, "manual connect must wait for expiry");
Check(waiting.ExpiryMessage(0).Contains("30:00") && waiting.ExpiryMessage(1).Contains("29:59") &&
      waiting.ExpiryMessage(1799).Contains("00:01") && waiting.ExpiryMessage(1800).Contains("核对"), "bounded expiry countdown");
Check(!waiting.IsActive && !(waiting with { Online = true }).IsActive, "waiting must not count as active");
Check(LinkPresentation.Summary(new() { Links = [first, waiting] }, true) == "校园网已连接", "only Ethernet online");
Check(LinkPresentation.Summary(new() { Links = [waiting] }, true) == "等待旧会话到期", "no active link and pending expiry");
Check(LinkPresentation.Occupant(new() { Links = [waiting] }, config, next with { Auth = "mobile" }) == waiting, "unexpired mobile slot retained");
Check(LinkPresentation.Occupant(new() { Links = [waiting] }, config, next) is null, "unexpired mobile slot separate from desktop");
Check(LinkPresentation.ValidWeight("1", out _) && LinkPresentation.ValidWeight("100", out _), "weight inclusive");
Check(!LinkPresentation.ValidWeight("0", out _) && !LinkPresentation.ValidWeight("101", out _) &&
      !LinkPresentation.ValidWeight("1.5", out _), "weight rejection");
var patch = new LinkPatch { Revision = 7, Id = "a", Enabled = false, AccountId = "" };
var payload = JsonSerializer.SerializeToElement(patch);
Check(payload.EnumerateObject().Count() == 4 && !payload.GetProperty("enabled").GetBoolean() &&
      payload.GetProperty("account_id").GetString() == "", "partial patch retains false and empty");
var readCount = 0;
await LinkUpdate.AwaitCommitAsync(patch, _ => Task.FromResult(++readCount switch
{
    1 => new LinksSnapshot { Revision = 7, Pending = true },
    2 => new LinksSnapshot { Revision = 7, Pending = false },
    _ => new LinksSnapshot { Revision = 8, Pending = false }
}), default);
Check(readCount == 3, "wait for confirmed revision");
try
{
    await LinkUpdate.AwaitCommitAsync(patch, _ => Task.FromResult(new LinksSnapshot { Error = "save failed" }), default);
    throw new Exception("expected error");
}
catch (InvalidOperationException ex) { Check(ex.Message == "save failed", "failed pending patch"); }

var old = JsonSerializer.Deserialize<GuiSettings>("{}")!;
Check(!old.DarkMode, "legacy light theme");
old.DarkMode = true;
old.StartMinimizedToTray = true;
old.CloseBehavior = GuiSettings.CloseTray;
var persisted = JsonSerializer.Serialize(GuiSettingsService.Normalize(old));
var restored = JsonSerializer.Deserialize<GuiSettings>(persisted)!;
Check(restored.DarkMode && restored.StartMinimizedToTray && restored.CloseBehavior == GuiSettings.CloseTray, "theme round trip");
Check(UpdateService.IsProtectedUserDataFile("links.jsonl") && UpdateService.IsProtectedUserDataFile("session-link-123.json"), "update protection");
var log = LogEntry.ParseAll("1700000000 [INFO] test\n1700000001 [WARN] retry\nraw text");
Check(log.Length == 3 && log[0].Message == "raw text" && log[1].Matches("RETRY", 2) && !log[2].Matches("", 2), "log filters");
Check(new ProxyNodeItem("HK 01") { DelayMs = 40 }.IsFast, "node latency");
var quality = ProxyNodesParser.Parse("""
{"main_nic":"wifi","providers":{"providers":{
 "sub-delay-wifi":{"proxies":[{"name":"[W] HK","history":[{"delay":999}]}]},
 "sub":{"proxies":[
   {"name":"HK","history":[{"delay":962}],"esnQuality":{"at":1800000000,"cold":345,"median":79,"success":3,"total":3,"jitter":6,"score":121,"error":""}},
   {"name":"JP","history":[{"delay":52}],"esnQuality":{"at":1800000001,"cold":210,"median":0,"success":1,"total":3,"jitter":0,"score":0,"error":"tls"}},
   {"name":"Old","history":[{"delay":111},{"delay":0}]},
   {"name":"Bad","esnQuality":{"at":1800000001,"median":77,"success":9,"total":3}}
 ]}}}}
""");
Check(quality.Quality.Count == 2 && quality.Quality["HK"].Median == 79, "primary provider and valid samples");
var testNode = new ProxyNodeItem("HK");
testNode.ApplyQuality(quality.Quality["HK"], 1800000005);
Check(testNode.IsFast && testNode.DelayText == "79 ms" && testNode.ColdText == "345 ms" &&
      testNode.JitterText == "6 ms" && testNode.SuccessText == "100%", "multi-sample summary");
Check(quality.Quality["HK"].IsCurrent(1800000900) && !quality.Quality["HK"].IsCurrent(1799999999), "core age boundaries");
testNode.ExpireQuality(1800000901);
Check(testNode.DelayMs == null && testNode.DelayText == "已过期", "sample expiry");
testNode.ApplyQuality(quality.Quality["JP"], 1800000006);
Check(testNode.DelayMs == null && testNode.DelayText.Contains("TLS") && testNode.SuccessText == "33%", "failure clears history");
testNode.ApplyQuality(null, 1800000007);
Check(!testNode.IsTimedOut && testNode.DelayText == "—", "reset metrics");
testNode.ApplyQuality(null, 0, "排队中");
testNode.ClearPending();
Check(testNode.DelayText == "—", "canceled batch clears unstarted indicators");
Console.WriteLine($"GuiV3: {checks} offline checks passed.");
