using System.Text.Json;
using System.Net;
using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

internal static class GatewayCases
{
    private static void Assert(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    private static void Invalid(Action fn)
    {
        try { fn(); } catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected unsafe activation to fail");
    }

    public static void Run()
    {
        LinkDto Card(string name, int weight) => new()
        {
            Id=name, Name=name, State="online", Enabled=true, Online=true, Present=true, Up=true,
            Aggregate=true, EffectiveWeight=weight
        };
        var wifi = Card("Wi-Fi",30);
        var lan = Card("网卡 \"有线\"",10);
        var snapshot = new LinksSnapshot {PrimaryId=lan.Id,Links=[wifi,lan,
            Card("ESNetauth-TUN",100), Card("ESNetauth-Hotspot",100),
            Card("bad",100) with {Online=false}, Card("off",1) with {Aggregate=false}]};
        foreach(bool pcProxy in new[]{false,true})
        foreach(bool pcTun in new[]{false,true})
        foreach(bool guestProxy in new[]{false,true})
        foreach(bool aggregate in new[]{false,true})
        foreach(bool pin in new[]{false,true})
        foreach(bool strict in new[]{false,true})
        {
            var pc = new ProxyStatusDto { NetworkProxy=pcProxy, TunNow=pcTun, PinProxy=pin };
            var options = new GatewayOptions(aggregate, guestProxy, strict);
            var policy = GatewayPlan.Create(snapshot,pc,options,5);
            var profile = policy.Render(48362,"unit-test");
            using var json = JsonDocument.Parse(profile);
            var cfg = json.RootElement;
            var tun = cfg.GetProperty("tun");
            Assert(!tun.GetProperty("auto-route").GetBoolean() && tun.GetProperty("device").GetString()=="ESNetauth-Hotspot","desktop TUN independence");
            Assert(tun.GetProperty("disable-icmp-forwarding").GetBoolean(), "ICMP bypass");
            var dns=cfg.GetProperty("dns").GetProperty("nameserver").EnumerateArray();
            Assert(dns.All(d=>d.GetString()!.EndsWith(guestProxy && pin ? "#pinned" : "#uplink")),"DNS uplink");
            Assert(!cfg.GetProperty("allow-lan").GetBoolean() && !cfg.TryGetProperty("mixed-port",out _),"LAN listener");
            Assert(cfg.GetProperty("external-controller").GetString()=="127.0.0.1:48362","public controller");
            using var routeFile=JsonDocument.Parse(policy.RenderLinks());
            var links=routeFile.RootElement.GetProperty("proxies").EnumerateArray().Where(n=>n.GetProperty("name").GetString()!.StartsWith("slot-")).ToArray();
            var names=links.Select(n=>n.GetProperty("name").GetString()).ToArray();
            policy.ValidateUplink(JsonSerializer.SerializeToElement(new {all=names}));
            Invalid(()=>policy.ValidateUplink(JsonSerializer.SerializeToElement(new {all=new[]{"REJECT"}})));
            Invalid(()=>policy.ValidateUplink(JsonSerializer.SerializeToElement(new {all=names.Skip(1)})));
            Assert(links.Length==(aggregate?4:1),"weight normalization");
            Assert(links.Count(n=>n.GetProperty("interface-name").GetString()==wifi.Name)==(aggregate?3:0),"weight ratio");
            var rules=cfg.GetProperty("rules").EnumerateArray().Select(x=>x.GetString()!).ToList();
            Assert(rules.Contains("IP-CIDR,127.0.0.0/8,REJECT,no-resolve"),"management protection");
            var providers=cfg.GetProperty("proxy-providers");
            Assert(providers.TryGetProperty("nodes",out _)==guestProxy, "guest independence");
            if(guestProxy)
            {
                var over=providers.GetProperty("nodes").GetProperty("override");
                Assert(over.GetProperty("dialer-proxy").GetString()==(pin?"pinned":"uplink"),"pin setting");
                if(pin) Assert(over.GetProperty("interface-name").GetString()==lan.Name,"pinned name");
                Assert(rules[^3]=="MATCH,selected" && rules[^2]==(strict?"NETWORK,udp,REJECT":"NETWORK,udp,uplink") && rules[^1]=="MATCH,REJECT","udp guard");
            }
            else Assert(rules[^1]=="MATCH,uplink","guest aggregate");
            Assert(pc.NetworkProxy==pcProxy && pc.TunNow==pcTun,"mutated host");
        }
        var offline = new LinksSnapshot {PrimaryId=lan.Id,Links=[wifi]};
        Invalid(()=>GatewayPlan.Create(offline,new(){PinProxy=true},new(true,true),1));
        Invalid(()=>GatewayPlan.Create(offline,new(),new(false),1));
        Invalid(()=>GatewayPlan.Create(new(),new(),new(),1));
        Invalid(()=>GatewayPlan.Create(snapshot,new(),new(true,true),0));
        var plan=GatewayPlan.Create(snapshot,new(),new(true,true,false,"specific"),10);
        Assert(plan.Equivalent(GatewayPlan.Create(snapshot,new(),plan.Options,10)), "same plan rebound");
        Assert(!plan.Equivalent(GatewayPlan.Create(snapshot,new(),plan.Options,11)), "provider refresh");
        Assert(!plan.Equivalent(GatewayPlan.Create(offline,new(),plan.Options,10)), "uplink loss");
        Console.WriteLine("PASS  64 host/guest proxy, TUN, aggregation, pin and UDP combinations plus invalid routes");
        ExerciseLifecycle(snapshot);
        ExerciseWorker(plan);
    }

    private static void ExerciseWorker(GatewayPlan plan)
    {
        Invalid(()=>HotspotWorker.EnsureAvailable("esnetauth-hotspot", []));
        Invalid(()=>HotspotWorker.EnsureAvailable("disabled", [(IPAddress.Parse("198.19.254.3"),32)]));
        Invalid(()=>HotspotWorker.EnsureAvailable("overlap", [(IPAddress.Parse("198.18.2.1"),15)]));
        HotspotWorker.EnsureAvailable("ESNetauth-TUN", [(IPAddress.Parse("198.18.0.1"),16)]);
        HotspotWorker.EnsureAvailable("adjacent", [(IPAddress.Parse("198.19.254.5"),30)]);
        var start=JsonSerializer.Serialize(new HotspotWorker.Command("start",plan));
        var stats=JsonSerializer.Serialize(new HotspotWorker.Command("stats"));
        foreach(string fault in new[]{stats,JsonSerializer.Serialize(new HotspotWorker.Command("update",plan)),"invalid"})
        {
            int received=0;
            using var reader = new StringReader(string.Join("\n",start,fault,stats));
            using var writer = new StringWriter();
            int result=HotspotWorker.Serve(reader,writer,cmd=>
            {
                received++;
                return cmd.Op=="start" ? new(0,0,0,[]) : throw new InvalidOperationException("fault");
            });
            var replies=writer.ToString().Split(Environment.NewLine,StringSplitOptions.RemoveEmptyEntries);
            Assert(result==1 && reader.Peek()==-1 && replies.Length==3 && received==(fault=="invalid"?1:2),
                "fault must keep adapter alive until pipe close and reject later commands");
            Assert(replies.Skip(1).All(s=>JsonSerializer.Deserialize<HotspotWorker.Reply>(s)!.Error.Length>0),"missing error");
        }
        Console.WriteLine("PASS  Worker fault, pipe lifetime, inactive adapter conflicts, route slots, ICMP and DNS (synthetic)");
    }

    private static void ExerciseLifecycle(LinksSnapshot links)
    {
        var f=new Fake();
        var gateway=new HotspotGateway(f,f,f);
        var plan=GatewayPlan.Create(links,new(),new(),0);
        Assert(!gateway.State.Enabled && f.Events.Count==0,"auto activation");
        f.Attach(new("test","192.168.137.1",24,"AP"));
        gateway.InspectRecovery();
        gateway.Stop();
        Assert(f.Pending && gateway.State.Pending,"stale journal auto restored");
        gateway.Stop(recover:true);
        Assert(!f.Pending,"explicit recovery");
        f.Events.Clear();
        gateway.Apply(plan);
        Assert(gateway.State.Enabled && f.Events.SequenceEqual(["start","attach"]),"start order");
        Assert(gateway.State.Status.Contains("等待"),"false traffic claim");
        f.Stats = new(1,10,30,["n1"]);
        gateway.Refresh(plan);
        Assert(gateway.State.Connections==1 && gateway.State.Download==30,"stats");
        gateway.Refresh(plan with { Links = [plan.Links[0]] });
        Assert(f.Events.Last()=="links" && f.Events.Count(x=>x=="attach")==1,"link hotplug reattached ICS");
        gateway.Stop();
        Assert(f.Events.TakeLast(2).SequenceEqual(["restore","stop"]),"restore order");
        f.AttachFailure=true;
        gateway.Apply(plan);
        Assert(!gateway.State.Enabled && !f.Running && !f.Pending,"partial attach rollback");
        f.AttachFailure=false;
        gateway.Apply(plan);
        f.RestoreFailure=true;
        gateway.Stop();
        Assert(gateway.State.Pending && f.Running,"lost rollback ownership");
        f.RestoreFailure=false;
        gateway.Stop();
        Assert(!f.Pending && !f.Running,"retry restore");
        gateway.Apply(plan);
        f.Attached=false;
        gateway.Refresh(plan);
        Assert(!gateway.State.Enabled && !f.Running,"stale share");
        f.NoHotspot=true;
        int starts=f.Events.Count(x=>x=="start");
        gateway.Apply(plan);
        Assert(f.Events.Count(x=>x=="start")==starts && !gateway.State.Enabled,"no hotspot");
        Console.WriteLine("PASS  Transparent sharing start, counters, rollback, retry, lost share and inactive hotspot (fakes)");
    }

    private sealed class Fake : IHotspotSharing, IHotspotPlatform, IGatewayWorker
    {
        public bool Pending {get;private set;}
        public bool Running {get;private set;}
        public bool Attached, AttachFailure, RestoreFailure, NoHotspot;
        public List<string> Events = [];
        public GatewayStats Stats = new(0,0,0,[]);
        public void Start(GatewayPlan plan) { Running=true; Events.Add("start"); }
        public GatewayStats Read() => Stats;
        public void UpdateLinks(GatewayPlan plan) => Events.Add("links");
        public void Stop() { Running=false; Events.Add("stop"); }
        public void Attach(HotspotNetwork network) {
            Events.Add("attach");
            Pending=Attached=true;
            if(AttachFailure) throw new InvalidOperationException("simulated failure");
        }
        public bool IsAttached(HotspotNetwork network) => Attached;
        public void Restore() {
            Events.Add("restore");
            if(RestoreFailure) throw new InvalidOperationException("simulated restore failure");
            Pending=Attached=false;
        }
        public HotspotSnapshot Inspect() => new(NoHotspot?null:new("ap","192.168.137.1",24,"AP"),false,false,"等待热点");
    }
}
