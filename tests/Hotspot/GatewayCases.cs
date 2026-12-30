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
            var dns=cfg.GetProperty("dns");
            Assert(!dns.GetRawText().Contains("skip-cert-verify") && !dns.TryGetProperty("fallback",out _),"no TLS bypass / no global DNS fallback");
            Assert(dns.GetProperty("default-nameserver").EnumerateArray().All(d=>d.GetString()!.StartsWith("https://")
                && d.GetString()!.EndsWith(guestProxy && pin?"#esn=cn&pinned":"#esn=cn&uplink")),"encrypted bootstrap on selected route");
            Assert(!profile.Contains("PROCESS-NAME"), "hotspot must not inherit desktop process rules");
            Assert(dns.GetProperty("enhanced-mode").GetString()=="redir-host","real IP required for hotspot isolation");
            Assert(tun.GetProperty("dns-hijack").EnumerateArray().Select(d=>d.GetString()).SequenceEqual(["any:53","tcp://any:53"]),"DNS capture");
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
                string direct=aggregate?"uplink":"primary";
                int domestic=rules.IndexOf($"GEOSITE,CN,{direct}");
                Assert(domestic>rules.IndexOf("IP-CIDR,127.0.0.0/8,REJECT,no-resolve") &&
                    domestic<rules.IndexOf($"GEOIP,CN,{direct}") && rules.IndexOf($"GEOIP,CN,{direct}")<rules.IndexOf("MATCH,selected"),
                    "default CN rules must follow private guards and precede selected");
                Assert(DirectDns(dns.GetProperty("proxy-server-nameserver"),pin?"pinned":"uplink"),"DNS bootstrap");
                Assert(dns.GetProperty("nameserver").EnumerateArray().All(d=>d.GetString()!.StartsWith("https://") && d.GetString()!.EndsWith("#selected")),"external DNS");
                Assert(DirectDns(dns.GetProperty("nameserver-policy").GetProperty("geosite:cn"),direct),"direct CN DNS");
                var over=providers.GetProperty("nodes").GetProperty("override");
                Assert(over.GetProperty("dialer-proxy").GetString()==(pin?"pinned":"uplink"),"pin setting");
                if(pin) Assert(over.GetProperty("interface-name").GetString()==lan.Name,"pinned name");
                Assert(rules[^3]=="MATCH,selected" && rules[^2]==(strict?"NETWORK,udp,REJECT":"NETWORK,udp,uplink") && rules[^1]=="MATCH,REJECT","udp guard");
            }
            else
            {
                Assert(rules[^1]=="MATCH,uplink" && !rules.Any(r=>r.StartsWith("GEO")),"guest direct only");
                Assert(DirectDns(dns.GetProperty("nameserver"),"uplink"),"direct guest DNS");
            }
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
        Invalid(()=>GatewayPlan.Create(offline,new(){CnAggregate=false},new(true,true),1));
        Console.WriteLine("PASS  64 host/guest proxy, TUN, aggregation, pin and UDP combinations plus invalid routes");
        ExerciseDomestic(snapshot,lan.Name);
        ExerciseModes(snapshot);
        ExerciseDatabases(snapshot);
        ExerciseIngress(snapshot);
        ExerciseLifecycle(snapshot);
        ExerciseDualTunnel(snapshot);
        ExerciseWorker(plan);
    }

    private static bool DirectDns(JsonElement servers,string route) =>
        servers.EnumerateArray().Select(s=>s.GetString()).SequenceEqual(new[]{
            $"https://223.5.5.5/dns-query#esn=cn&{route}", $"https://1.12.12.12/dns-query#esn=cn&{route}",
            $"https://dns.alidns.com/dns-query#esn=cn&{route}"});

    private static void ExerciseDomestic(LinksSnapshot links,string primary)
    {
        foreach (bool domain in new[]{false,true})
        foreach (bool ip in new[]{false,true})
        foreach (bool aggregate in new[]{false,true})
        foreach (bool cnAggregate in new[]{false,true})
        foreach (bool pin in new[]{false,true})
        {
            var pc=new ProxyStatusDto { Mode="global", ModeNow="global", CnDomain=domain, CnIp=ip, CnAggregate=cnAggregate, PinProxy=pin };
            var plan=GatewayPlan.Create(links,pc,new(aggregate,true),5);
            using var profile=JsonDocument.Parse(plan.Render(1234,"test"));
            var cfg=profile.RootElement;
            Assert(!cfg.GetProperty("geo-auto-update").GetBoolean() && !cfg.GetProperty("geodata-mode").GetBoolean() &&
                cfg.GetProperty("geox-url").EnumerateObject().All(p=>p.Value.GetString()==""),"local databases only");
            var rules=cfg.GetProperty("rules").EnumerateArray().Select(p=>p.GetString()!).ToArray();
            string direct=aggregate && cnAggregate?"uplink":"primary";
            string[] suffixes=["music.163.com","music.126.net","cn","xn--fiqs8s","xn--55qx5d","xn--io0a7i"];
            var expected=new List<string>();
            if(domain)
            {
                expected.Add($"GEOSITE,CN,{direct}");
                expected.AddRange(suffixes.Select(s=>$"DOMAIN-SUFFIX,{s},{direct}"));
            }
            if(ip) expected.Add($"GEOIP,CN,{direct}");
            int guardCount=Array.IndexOf(rules,"MATCH,selected")-expected.Count;
            var guards=rules.Take(guardCount).ToArray();
            Assert(guards.All(r=>r.Contains(",REJECT")) && guards.Contains("IP-CIDR,0.0.0.0/8,REJECT"),"resolve before private guards");
            foreach (string subnet in new[]{"127.0.0.0/8","169.254.0.0/16","10.0.0.0/8","172.16.0.0/12","192.168.0.0/16","100.64.0.0/10","198.18.0.0/15","224.0.0.0/3"})
                Assert(guards.Contains($"IP-CIDR,{subnet},REJECT,no-resolve"),"missing private guard "+subnet);
            Assert(guards.Contains("IP-CIDR6,::/0,REJECT,no-resolve") && guards.Contains("DOMAIN-SUFFIX,localhost,REJECT"),"IPv6 or localhost bypass");
            Assert(rules.Skip(guardCount).Take(expected.Count).SequenceEqual(expected),"CN toggles, aggregation or precedence");
            if ((domain || ip) && direct=="primary")
            {
                var route=cfg.GetProperty("proxies").EnumerateArray().Single(p=>p.GetProperty("name").GetString()=="primary");
                Assert(route.GetProperty("type").GetString()=="direct" && route.GetProperty("interface-name").GetString()==primary,"primary not bound");
            }
            var dns=cfg.GetProperty("dns");
            var policy=dns.GetProperty("nameserver-policy");
            Assert(policy.TryGetProperty("geosite:cn",out _)==domain,"DNS domain toggle");
            foreach(string suffix in suffixes)
                Assert(policy.TryGetProperty("+."+suffix,out var servers)==domain &&
                    (!domain || DirectDns(servers,direct)),"DNS suffix "+suffix);
            Assert(!dns.GetProperty("direct-nameserver").GetRawText().Contains("selected"),"proxy DNS loop");
            pc.Mode=pc.ModeNow="rule";
            Assert(plan.Equivalent(GatewayPlan.Create(links,pc,plan.Options,5)),"desktop mode changed hotspot");
            pc.CnAggregate=!cnAggregate;
            Assert(plan.SameCore(GatewayPlan.Create(links,pc,plan.Options,5))==(!aggregate || !(domain || ip)),"effective aggregation change");
        }
        Console.WriteLine("PASS  32 CN domain, IP, hotspot aggregation, domestic aggregation and pinned proxy combinations");
    }

    private static void ExerciseModes(LinksSnapshot links)
    {
        var disabled=new ProxyStatusDto {CnDomain=false,CnIp=false,CnAggregate=false};
        var direct=GatewayPlan.Create(links,new(),new(),0);
        var global=new GatewayOptions(UseProxy:true,Global:true);
        Assert(direct.Equivalent(GatewayPlan.Create(links,disabled,global with {UseProxy=false},5)),"irrelevant direct mode changes");
        foreach(bool strict in new[]{false,true})
        {
            var options=global with {StrictUdp=strict};
            var plan=GatewayPlan.Create(links,new(),options,5);
            Assert(plan.Equivalent(GatewayPlan.Create(links,disabled,options,5)),"irrelevant global mode changes");
            using var profile=JsonDocument.Parse(plan.Render(1234,"test"));
            var cfg=profile.RootElement;
            var rules=cfg.GetProperty("rules").EnumerateArray().Select(p=>p.GetString()!).ToArray();
            Assert(cfg.GetProperty("mode").GetString()=="rule" && rules.Contains("IP-CIDR,192.168.0.0/16,REJECT,no-resolve") &&
                rules.Take(rules.Length-3).All(r=>r.Contains(",REJECT")),"global must retain only safety guards before selected");
            Assert(rules[^3]=="MATCH,selected" && rules[^2]==(strict?"NETWORK,udp,REJECT":"NETWORK,udp,uplink") && rules[^1]=="MATCH,REJECT","global UDP policy");
            Assert(!cfg.GetProperty("dns").GetRawText().Contains("geosite:") && !cfg.GetProperty("dns").GetRawText().Contains("music."),"global DNS bypass");
        }
        var f=new Fake();
        var gateway=new HotspotGateway(f,f,f);
        var rule=GatewayPlan.Create(links,new(),new(UseProxy:true,Legacy:true),5);
        global=global with { Legacy=true };
        gateway.Apply(rule);
        gateway.Refresh(GatewayPlan.Create(links,new(){Mode="global",TunNow=true,NetworkProxy=true},rule.Options,5));
        Assert(f.Events.SequenceEqual(["start","attach"]),"desktop changes restarted hotspot");
        gateway.Refresh(GatewayPlan.Create(links,new(){CnIp=false},rule.Options,5));
        gateway.Refresh(GatewayPlan.Create(links,new(),global,5));
        gateway.Refresh(GatewayPlan.Create(links,disabled,global,5));
        Assert(f.Events.SequenceEqual(["start","attach","restore","stop","start","attach","restore","stop","start","attach"]),"restart only for effective rule changes");
        gateway.Stop();
        Console.WriteLine("PASS  Independent hotspot rule/global modes, private guards, UDP and effective changes");
    }

    private static void ExerciseDatabases(LinksSnapshot links)
    {
        using var source=new TempDatabaseDirectory();
        using var home=new TempDatabaseDirectory();
        var plan=GatewayPlan.Create(links,new(),new(UseProxy:true),5);
        void Copy(GatewayPlan p) => HotspotWorker.CopyGeoData(p,source.Path,home.Path);
        Copy(GatewayPlan.Create(links,new(),new(),0));
        Copy(GatewayPlan.Create(links,new(),new(UseProxy:true,Global:true),5));
        Assert(!Directory.EnumerateFileSystemEntries(home.Path).Any(),"unused databases copied");
        var f=new Fake {BeforeStart=Copy};
        var gateway=new HotspotGateway(f,f,f);
        gateway.Apply(plan);
        Assert(!gateway.State.Enabled && gateway.State.Detail.Contains("GeoSite.dat") && !f.Events.Contains("attach"),"missing DB switched ICS");
        File.WriteAllText(source.Site,"");
        Invalid(()=>Copy(plan));
        File.WriteAllText(source.Site,"synthetic domains");
        var ipOnly=GatewayPlan.Create(links,new(){CnDomain=false},plan.Options,5);
        Invalid(()=>Copy(ipOnly));
        Directory.CreateDirectory(source.Ip);
        try { Invalid(()=>Copy(ipOnly)); }
        finally { Directory.Delete(source.Ip); }
        Assert(!HotspotWorker.ValidDatabase(FileAttributes.ReparsePoint | FileAttributes.Archive,42) &&
            !HotspotWorker.ValidDatabase(FileAttributes.Device,42) && !HotspotWorker.ValidDatabase(FileAttributes.Directory,42) &&
            !HotspotWorker.ValidDatabase(FileAttributes.Normal,64L*1024*1024+1) &&
            HotspotWorker.ValidDatabase(FileAttributes.Normal,64L*1024*1024),"non-regular files and database size limit");
        File.WriteAllText(source.Ip,"synthetic IPs");
        Copy(ipOnly);
        Assert(File.ReadAllText(home.Ip)=="synthetic IPs" && !File.Exists(home.Site),"IP-only database");
        File.Delete(home.Ip);
        Copy(plan);
        File.WriteAllText(source.Site,"updated");
        Assert(File.ReadAllText(home.Site)=="synthetic domains" && File.ReadAllText(home.Ip)=="synthetic IPs","private DB snapshots");
        HotspotWorker.CleanupHome(home.Path);
        Assert(!Directory.Exists(home.Path) && File.Exists(source.Ip) && File.Exists(source.Site),"private DB cleanup");
        Console.WriteLine("PASS  Local database requirements, invalid files before sharing, private copies and cleanup (temporary files)");
    }

    private sealed class TempDatabaseDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("hotspot-db-").FullName;
        public string Site => System.IO.Path.Combine(Path,"GeoSite.dat");
        public string Ip => System.IO.Path.Combine(Path,"geoip.metadb");
        public void Dispose()
        {
            if (!Directory.Exists(Path)) return;
            File.Delete(Site);
            File.Delete(Ip);
            Directory.Delete(Path);
        }
    }

    private static void ExerciseIngress(LinksSnapshot links)
    {
        foreach (var pcTun in new[]{true,false})
        foreach (var proxy in new[]{false,true})
        foreach (var global in new[]{false,true})
        foreach (var aggregate in new[]{false,true})
        foreach (var strict in new[]{false,true})
        {
            var pc = new ProxyStatusDto { TunNow=pcTun, NetworkProxy=!proxy };
            var policy = GatewayPlan.Create(links,pc,new(aggregate,proxy,strict,"test",global),42);
            using var doc = JsonDocument.Parse(policy.Render(12345,"test"));
            Assert(!doc.RootElement.GetProperty("tun").GetProperty("enable").GetBoolean(),"no second TUN");
            Assert(policy.Links.Length==(aggregate ? 2 : 1) && policy.Options.UseProxy==proxy &&
                policy.Options.Global==(proxy && global) && policy.Options.StrictUdp==(proxy && strict),"independent policy");
            var f = new Fake { AttachFailure=true, RestoreFailure=true,
                BeforeStart=p=>Assert(p.Ingress?.Id=="ap" && !p.Options.Legacy, "ingress identity required") };
            var gateway = new HotspotGateway(f,f,f);
            gateway.Apply(policy);
            Assert(gateway.State.Enabled && f.Events.SequenceEqual(["start"]) && !f.Pending &&
                gateway.State.Status.Contains("等待"), "direct ingress must never change Windows sharing");
            f.Stats = new(1,93,0,[]);
            gateway.Refresh(policy);
            Assert(gateway.State.Status.Contains("回包") && gateway.State.Download==0,"no upstream claim without response");
            f.Stats = new(1,93,60,[]);
            gateway.Refresh(policy with { Links=[policy.Links[0]] });
            Assert(gateway.State.Enabled && gateway.State.Download==60 && !gateway.State.Status.Contains("等待"),
                "phone response counters");
            f.NoHotspot=true;
            gateway.Refresh(policy);
            Assert(!gateway.State.Enabled && !f.Running && !f.Events.Contains("restore") && !f.Events.Contains("attach"),
                "lost hotspot must release ingress only");
        }
        var owner = new Fake();
        var capture = new HotspotGateway(owner,owner,owner);
        var live = GatewayPlan.Create(links,new(){TunNow=true},new(),0);
        capture.Apply(live);
        owner.PendingJournal();
        capture.Stop();
        Assert(!owner.Running && !owner.Events.Contains("restore") && owner.Pending && capture.State.Pending,
            "direct stop must leave a foreign ICS journal alone");
        capture.Stop(recover:true);
        Assert(!owner.Pending && !capture.State.Pending,"explicit legacy recovery after capture");
        capture.Apply(live with { Links=[new GatewayLink("AP",1)] });
        Assert(!capture.State.Enabled && !owner.Running,"hotspot cannot be an uplink");
        capture.Apply(live);
        capture.Refresh(live with { Links=[new GatewayLink("AP",1)] });
        Assert(!capture.State.Enabled && !owner.Running,"hotplug feedback loop");
        capture.Apply(live);
        owner.DriverCleanupFailure=true;
        capture.Apply(GatewayPlan.Create(links,new(),new(UseProxy:true),42));
        Assert(!capture.State.Pending && !capture.OwnsSession && capture.State.Detail.Contains("驱动") &&
            !owner.Running,"driver cleanup failed must not claim normal shutdown or require ICS rollback");
        var fail = new Fake { BeforeStart=_=>throw new InvalidOperationException("驱动未安装") };
        var blocked = new HotspotGateway(fail,fail,fail);
        blocked.Apply(GatewayPlan.Create(links,new(){TunNow=true},new(),0));
        Assert(!blocked.State.Enabled && blocked.State.Detail.Contains("驱动未安装") &&
            !fail.Pending && !fail.Events.Contains("attach"),"no automatic fallback after failed capture");
        Console.WriteLine("PASS  32 ingress policy combinations without adapter routes or ICS switch, missing driver and lost adapter");
    }

    private static void ExerciseWorker(GatewayPlan plan)
    {
        var occupied = new (IPAddress Address, int Prefix)[] {
            (IPAddress.Parse("198.18.0.1"), 16), (IPAddress.Parse("198.19.254.3"), 32) };
        string fallback=HotspotWorker.SelectAddress(["Desktop","VPN"],occupied);
        Assert(fallback=="198.19.253.1", "conflicting /30 should use a free pool entry");
        Assert(HotspotWorker.SelectAddress([],[])==GatewayPlan.Address,"default subnet changed");
        Invalid(()=>HotspotWorker.SelectAddress(["ESNetauth-Hotspot"],[]));
        Invalid(()=>HotspotWorker.SelectAddress([], [(IPAddress.Parse("198.18.1.1"),15)]));
        using (var rendered=JsonDocument.Parse((plan with { TunnelAddress=fallback }).Render(12345,"fake")))
            Assert(rendered.RootElement.GetProperty("dns").GetProperty("fake-ip-range").GetString()==fallback+"/30","selected range not passed to TUN");
        Invalid(()=>HotspotWorker.SelectAddress(["esnetauth-hotspot"], []));
        Assert(HotspotWorker.SelectAddress(["ESNetauth-TUN","adjacent"],
            [(IPAddress.Parse("198.18.0.1"),16),(IPAddress.Parse("198.19.254.5"),30)])==GatewayPlan.Address,"adjacent");
        var session=Guid.NewGuid();
        var start=JsonSerializer.Serialize(new HotspotWorker.Command("start",plan,session));
        var sent=JsonSerializer.Deserialize<HotspotWorker.Command>(start)!;
        Assert(sent.SessionId==session && sent.Plan!=null && sent.Plan.Equivalent(plan),"worker session and routing options");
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
        var plan=GatewayPlan.Create(links,new(),new(Legacy:true),0);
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
        f.Stats = new(1,10,30,["n1"],12,28);
        gateway.Refresh(plan);
        Assert(gateway.State.Connections==1 && gateway.State.Download==30,"stats");
        Assert(gateway.LastStats is {DirectBytes:12,ProxyBytes:28},"missing route counters");
        gateway.Refresh(plan with { Links = [plan.Links[0]] });
        Assert(f.Events.Last()=="links" && f.Events.Count(x=>x=="attach")==1,"link hotplug reattached ICS");
        gateway.Stop();
        Assert(f.Events.TakeLast(2).SequenceEqual(["restore","stop"]),"restore order");
        f.AttachFailure=true;
        gateway.Apply(plan);
        Assert(!gateway.State.Enabled && !f.Running && !f.Pending && gateway.LastStats==null,"partial attach rollback");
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
        f.NoHotspot=false;
        f.BeforeStart=_=>throw new InvalidOperationException("Windows 无法在专用网卡上选择热点路由。");
        int attachCount=f.Events.Count(e=>e=="attach");
        gateway.Apply(plan);
        Assert(!gateway.State.Enabled && !gateway.State.Pending && !gateway.OwnsSession &&
            gateway.State.Detail.Contains("专用网卡") && f.Events.Count(e=>e=="attach")==attachCount, "route failure must not change ICS");
        f.BeforeStart=null;
        gateway.Apply(plan);
        Assert(gateway.State.Enabled && f.Events.Count(e=>e=="attach")==attachCount+1, "hotspot retry failed");
        gateway.Stop();
        Console.WriteLine("PASS  Transparent sharing start, counters, rollback, retry, lost share and inactive hotspot (fakes)");
    }

    private static void ExerciseDualTunnel(LinksSnapshot links)
    {
        // Use the actual lease verifier on a memory table, with no native
        // worker or OS sharing. Verify that only a confirmed lease can attach.
        var pc = new ProxyStatusDto { TunNow=true, NetworkProxy=true, Mode="global" };
        foreach (var options in new[]
        {
            new GatewayOptions(true,false),
            new GatewayOptions(true,true,false,"HK"),
            new GatewayOptions(true,true,true,"JP",true)
        })
        {
            var table = RouteCases.WithDesktop();
            var f = new Fake { Route=table.Start() };
            var gateway = new HotspotGateway(f,f,f);
            var plan = GatewayPlan.Create(links,pc,options with { Legacy=true },42);
            using var rendered = JsonDocument.Parse(plan.Render(1234,"test"));
            Assert(rendered.RootElement.GetProperty("tun").GetProperty("enable").GetBoolean(),"legacy TUN disabled");
            gateway.Apply(plan);
            Assert(gateway.State.Enabled && f.Events.SequenceEqual(["start","attach"]) &&
                gateway.State.Detail.Contains("聚合 2 条线路") &&
                gateway.State.Detail.Contains(!options.UseProxy ? "直连" : options.Global ? "全局代理" : "规则代理") &&
                gateway.LastStats!.RouteDetail.Contains("58") && gateway.LastStats.RouteDetail.Contains("41"),
                "guest egress, diagnostics or order after dual TUN verification");
            gateway.Refresh(plan);
            Assert(gateway.State.Enabled && pc.TunNow && pc.Mode=="global", "desktop changed");
            table.ScopedView = (_, _) => table.Desktop!.Value;
            gateway.Refresh(plan);
            Assert(!gateway.State.Enabled && !gateway.State.Pending && !f.Running && table.Live==null &&
                f.Events.TakeLast(2).SequenceEqual(["restore","stop"]) && table.Delays==0,
                "watchdog conflict must recover sharing before stopping the worker");
        }
        var blocked = RouteCases.WithDesktop();
        blocked.ScopedView = (_, _) => blocked.Desktop!.Value;
        var driver = new Fake { BeforeStart=plan=>
        {
            if (plan.Options.Legacy) blocked.Start().Acquire();
            else Assert(plan.Ingress?.Id=="ap","no dedicated interface required");
        }};
        var isolated = new HotspotGateway(driver,driver,driver);
        isolated.Apply(GatewayPlan.Create(links,pc,new(true,true),42));
        Assert(isolated.State.Enabled && blocked.Writes==0 && driver.Events.SequenceEqual(["start"]),
            "desktop 41 wins every route lookup, yet new engine must never create 58");
        isolated.Stop();
        var failure = new Fake { Route=blocked.Start() };
        var paused = new HotspotGateway(failure,failure,failure);
        var policy = GatewayPlan.Create(links,pc,new(true,true,Legacy:true),42);
        paused.Apply(policy);
        Assert(!paused.State.Enabled && !failure.Events.Contains("attach") && blocked.Live==null &&
            paused.State.Detail.Contains("准备专用网卡和路由") && paused.State.Detail.Contains("41") &&
            paused.State.Detail.Contains("58"), "do not change ICS before confirming dual TUN");
        var changed = RouteCases.WithDesktop();
        var interrupted = new Fake { Route=changed.Start(), AfterAttach=()=>changed.ScopedView=(_,_)=>changed.Desktop!.Value };
        var during = new HotspotGateway(interrupted,interrupted,interrupted);
        during.Apply(policy);
        Assert(!during.State.Enabled && !during.State.Pending && changed.Live==null &&
            interrupted.Events.SequenceEqual(["start","attach","restore","stop"]), "first read after ICS must restore on conflict");
        Console.WriteLine("PASS  Dual TUN with two aggregated links, independent direct/rule/global proxy, pre/post-ICS and runtime rollback (synthetic)");
    }

    private sealed class Fake : IHotspotSharing, IHotspotPlatform, IGatewayWorker
    {
        public bool Pending {get;private set;}
        public void PendingJournal()=>Pending=true;
        public bool Running {get;private set;}
        public bool Attached, AttachFailure, RestoreFailure, NoHotspot, DriverCleanupFailure;
        public List<string> Events = [];
        public GatewayStats Stats = new(0,0,0,[]);
        public Action<GatewayPlan>? BeforeStart;
        public HotspotRoute? Route;
        public Action? AfterAttach;
        public void Start(GatewayPlan plan) { BeforeStart?.Invoke(plan); Route?.Acquire(); Running=true; Events.Add("start"); }
        public GatewayStats Read()
        {
            Route?.Renew();
            return Route == null ? Stats : Stats with { RouteDetail = Route.RouteDetail };
        }
        public void UpdateLinks(GatewayPlan plan) => Events.Add("links");
        public void Stop()
        {
            Route?.Dispose(); Running=false; Events.Add("stop");
            if (DriverCleanupFailure) throw new IngressCleanupException();
        }
        public string TunnelAddress => GatewayPlan.Address;
        public void Attach(HotspotNetwork network, string expectedAddress = GatewayPlan.Address) {
            Events.Add("attach");
            Pending=Attached=true;
            AfterAttach?.Invoke();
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
