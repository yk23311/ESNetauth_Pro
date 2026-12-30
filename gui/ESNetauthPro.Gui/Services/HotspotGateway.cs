using ESNetauthPro.Gui.Models;
using System.Text.Json;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace ESNetauthPro.Gui.Services;

public sealed record GatewayOptions(bool Aggregate = true, bool UseProxy = false, bool StrictUdp = false,
                                    string Node = "", bool Global = false, bool Legacy = false);
public sealed record GatewayState(bool Enabled, bool Busy, bool Pending, string Status, string Detail,
                                  int Connections, long Upload, long Download);

internal sealed record GatewayStats(int Connections, long Upload, long Download, string[] Nodes,
                                    long DirectBytes = 0, long ProxyBytes = 0, int Session = 0,
                                    string TunnelAddress = GatewayPlan.Address, long Blocked = 0, long LastBlocked = 0,
                                    string RouteDetail = "", IngressStats? Ingress = null);
internal sealed record IngressStats(long Tcp, long Udp, long Dns, long Replies, long Dropped, int Devices);
internal sealed record GatewayLink(string Name, int Weight);

internal sealed record GatewayPlan(GatewayOptions Options, bool Pin, string Primary, GatewayLink[] Links, long Revision,
                                   bool CnDomain, bool CnIp, bool CnAggregate)
{
    internal const string Device = "ESNetauth-Hotspot";
    internal const string Address = "198.19.254.1";
    public string TunnelAddress { get; init; } = Address;
    // Set only after the parent has identified the active private adapter.
    public HotspotNetwork? Ingress { get; init; }
    private static readonly string[] DomesticSuffixes = ["music.163.com","music.126.net",
        "cn","xn--fiqs8s","xn--55qx5d","xn--io0a7i"];

    public static GatewayPlan Create(LinksSnapshot links, ProxyStatusDto pc, GatewayOptions options, long revision)
    {
        if (options.UseProxy && revision == 0)
            throw new InvalidOperationException("请先在订阅管理中导入节点或更新订阅。");
        // Compare effective options only. Desktop mode, TUN and disabled proxy settings must not restart sharing.
        if (!options.UseProxy) options = new(options.Aggregate, Legacy: options.Legacy);
        bool pin = pc.PinProxy && options.UseProxy;
        bool ruleMode = options.UseProxy && !options.Global;
        bool domain = ruleMode && pc.CnDomain;
        bool ip = ruleMode && pc.CnIp;
        bool cnAggregate = (domain || ip) && options.Aggregate && pc.CnAggregate;
        bool primaryDirect = (domain || ip) && !cnAggregate;
        var usable = links.Links.Where(card =>
            card.IsActive && card.Online && !string.IsNullOrWhiteSpace(card.Name) && !card.Name.Any(char.IsControl) &&
            !card.Name.Equals(Device, StringComparison.OrdinalIgnoreCase) &&
            !card.Name.Equals(WindowsHotspotPlatform.TunName, StringComparison.OrdinalIgnoreCase)).ToList();
        string primary = usable.Find(x => x.Id == links.PrimaryId)?.Name ?? "";
        if ((pin || primaryDirect || !options.Aggregate) && primary.Length == 0)
            throw new InvalidOperationException("主网卡不可用。请检查主网卡，或改用可用的聚合线路。");
        GatewayLink[] routes = options.Aggregate
            ? usable.Where(x => x.Aggregate && x.EffectiveWeight is > 0 and <= 100)
                .OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => new GatewayLink(x.Name, x.EffectiveWeight)).ToArray()
            : [new(primary, 1)];
        if (routes.Length == 0)
            throw new InvalidOperationException("暂无在线的聚合网卡。请先为可用网卡开启「参与链路聚合」。");
        return new(options, pin, pin || primaryDirect ? primary : "", routes, options.UseProxy ? revision : 0,
            domain, ip, cnAggregate);
    }

    public bool SameCore(GatewayPlan next) => Options == next.Options && Pin == next.Pin &&
        Primary == next.Primary && Revision == next.Revision && CnDomain == next.CnDomain &&
        CnIp == next.CnIp && CnAggregate == next.CnAggregate;
    public bool Equivalent(GatewayPlan next) => SameCore(next) && Links.SequenceEqual(next.Links);

    // Keep the same normalized, interleaved round-robin slots as the PC.
    private IEnumerable<(string Name,string Card)> Slots()
    {
        static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
        int divisor = Links.Select(x => x.Weight).Aggregate(Gcd);
        return Links.SelectMany((card, i) => Enumerable.Range(0, card.Weight / divisor)
            .Select(j => (Midpoint: (2 * j + 1) / (double)card.Weight, Name: $"slot-{i}-{j}", Card: card.Name)))
            .OrderBy(x => x.Midpoint).Select(x => (x.Name,x.Card));
    }

    public string RenderLinks() => JsonSerializer.Serialize(new { proxies = Slots().Select(x => new Map
    {
        ["name"]=x.Name, ["type"]="direct", ["interface-name"]=x.Card
    }) });

    // A successful kernel startup does not imply the file provider loaded.
    internal void ValidateUplink(JsonElement group)
    {
        if (!group.TryGetProperty("all",out var all) || all.ValueKind!=JsonValueKind.Array ||
            all.GetArrayLength()==0 || !all.EnumerateArray().Select(x=>x.GetString()).SequenceEqual(Slots().Select(x=>x.Name)))
            throw new InvalidOperationException("热点出口列表未完整加载，请检查网卡和权重。");
    }

    // JSON is valid YAML. Interface names and policy text are never interpolated into YAML.
    public string Render(int port, string secret)
    {
        var groups = new List<Map> {
            new() { ["name"]="uplink", ["type"]="load-balance", ["strategy"]="round-robin",
                    ["use"]=new[]{"routes"}, ["empty-fallback"]="REJECT" }
        };
        var providers = new Map
        {
            ["routes"]=new Map { ["type"]="file", ["path"]="./routes.yaml", ["health-check"]=new {enable=false} }
        };
        var rules = new List<string> {
            "DOMAIN-SUFFIX,localhost,REJECT", "DOMAIN-SUFFIX,local,REJECT",
            // Resolve once before checking every local range, including hosts matched by GEOSITE.
            Options.UseProxy ? "IP-CIDR,0.0.0.0/8,REJECT" : "IP-CIDR,0.0.0.0/8,REJECT,no-resolve",
            "IP-CIDR,127.0.0.0/8,REJECT,no-resolve",
            "IP-CIDR,169.254.0.0/16,REJECT,no-resolve", "IP-CIDR,10.0.0.0/8,REJECT,no-resolve",
            "IP-CIDR,172.16.0.0/12,REJECT,no-resolve", "IP-CIDR,192.168.0.0/16,REJECT,no-resolve",
            "IP-CIDR,100.64.0.0/10,REJECT,no-resolve", "IP-CIDR,198.18.0.0/15,REJECT,no-resolve",
            "IP-CIDR,224.0.0.0/3,REJECT,no-resolve", "IP-CIDR6,::/0,REJECT,no-resolve"
        };
        var cfg = new Map
        {
            ["mode"]="rule", ["allow-lan"]=false, ["bind-address"]="127.0.0.1",
            ["external-controller"]=$"127.0.0.1:{port}", ["secret"]=secret,
            ["log-level"]="silent", ["ipv6"]=false, ["geo-auto-update"]=false,
            ["geodata-mode"]=false, ["geox-url"]=new {geosite="",mmdb="",geoip="",asn=""},
            ["find-process-mode"]="off", ["profile"]=new Map {["store-selected"]=false},
            ["tun"]=new Map
            {
                ["enable"]=Options.Legacy, ["device"]=Device, ["stack"]="gvisor", ["mtu"]=1500,
                ["auto-route"]=false, ["auto-detect-interface"]=false, ["strict-route"]=false,
                ["dns-mode"]="disabled", ["dns-hijack"]=new[]{"any:53","tcp://any:53"},
                ["disable-icmp-forwarding"]=true
            },
            ["dns"]=Dns(),
            ["proxy-providers"]=providers, ["proxy-groups"]=groups, ["rules"]=rules
        };
        if (Options.UseProxy)
        {
            var proxies = new List<Map>();
            var dial = new Map {["dialer-proxy"]=Pin ? "pinned" : "uplink"};
            if (Pin)
            {
                dial["interface-name"] = Primary;
                proxies.Add(new() {["name"]="pinned",["type"]="direct",["interface-name"]=Primary});
            }
            if (DomesticExit=="primary")
                proxies.Add(new() {["name"]="primary",["type"]="direct",["interface-name"]=Primary});
            if (proxies.Count>0) cfg["proxies"]=proxies;
            bool auto = string.IsNullOrEmpty(Options.Node);
            providers["nodes"]=new Map
            {
                ["type"]="file", ["path"]="./proxy-nodes.yaml", ["override"]=dial,
                ["exclude-type"]="rematch|dns|direct",
                ["health-check"]=new {enable=auto,lazy=true,interval=600,url="https://www.gstatic.com/generate_204"}
            };
            groups.Add(new Map {["name"]="selected", ["type"]=auto?"url-test":"select",
                ["use"]=new[]{"nodes"}, ["empty-fallback"]="REJECT"});
            if (CnDomain)
            {
                rules.Add($"GEOSITE,CN,{DomesticExit}");
                rules.AddRange(DomesticSuffixes.Select(s=>$"DOMAIN-SUFFIX,{s},{DomesticExit}"));
            }
            if (CnIp) rules.Add($"GEOIP,CN,{DomesticExit}");
            // Unsupported UDP skips its first match. Never fall through to direct for TCP.
            rules.Add("MATCH,selected");
            rules.Add(Options.StrictUdp ? "NETWORK,udp,REJECT" : "NETWORK,udp,uplink");
            rules.Add("MATCH,REJECT");
        }
        else rules.Add("MATCH,uplink");
        return JsonSerializer.Serialize(cfg);
    }

    private string DomesticExit => (CnDomain || CnIp) && !CnAggregate ? "primary" : "uplink";

    private Map Dns()
    {
        static string[] Direct(string route) => [$"https://223.5.5.5/dns-query#esn=cn&{route}",
            $"https://1.12.12.12/dns-query#esn=cn&{route}", $"https://dns.alidns.com/dns-query#esn=cn&{route}"];
        string bootstrap = Pin ? "pinned" : "uplink";
        // The pinned core derives the Wintun /30 from this range even in redir-host mode.
        var dns = new Map
        {
            ["enable"]=true, ["ipv6"]=false, ["enhanced-mode"]="redir-host",
            ["fake-ip-range"]=TunnelAddress+"/30",
            ["default-nameserver"]=new[]{$"https://223.6.6.6/dns-query#esn=cn&{bootstrap}",
                $"https://120.53.53.53/dns-query#esn=cn&{bootstrap}"},
            ["nameserver"]=Direct("uplink")
        };
        if (!Options.UseProxy) return dns;

        // A node's dialer-proxy can itself use the direct resolver. Neither resolver may depend on selected.
        var direct = Direct(DomesticExit);
        dns["proxy-server-nameserver"]=Direct(bootstrap);
        dns["direct-nameserver"]=direct;
        dns["nameserver"]=new[]{"https://1.1.1.1/dns-query#selected","https://8.8.8.8/dns-query#selected"};
        var policy = new Map { ["+.localhost,+.local,+.lan,+.home.arpa"]="rcode://name_error" };
        if (CnDomain)
        {
            policy["geosite:cn"]=direct;
            foreach (var suffix in DomesticSuffixes) policy["+."+suffix]=direct;
        }
        dns["nameserver-policy"]=policy;
        return dns;
    }
}

internal interface IGatewayWorker
{
    bool Running { get; }
    string TunnelAddress { get; }
    void Start(GatewayPlan plan);
    void UpdateLinks(GatewayPlan plan);
    GatewayStats Read();
    void Stop();
}

// Called serially off the UI thread. Never destroy the adapter before restoring its share.
internal sealed class HotspotGateway(IHotspotPlatform platform, IHotspotSharing sharing, IGatewayWorker worker)
{
    private HotspotNetwork? _network;
    private GatewayPlan? _plan;
    private bool _ownsIngress;

    private static void CheckExit(HotspotNetwork network, GatewayPlan plan)
    {
        if (plan.Links.Any(link=>string.Equals(link.Name,network.Name,StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(plan.Primary,network.Name,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("移动热点自身不能作为上行网卡，请检查聚合线路和主网卡。");
    }
    public bool OwnsSession { get; private set; }
    public GatewayState State { get; private set; } = new(false,false,false,"自动共享已关闭","",0,0,0);
    public string[] Nodes { get; private set; } = [];
    public GatewayStats? LastStats { get; private set; }

    public void InspectRecovery()
    {
        if (_plan == null && sharing.Pending)
            State = new(false,false,true,"上次共享尚未恢复","请先恢复 Windows 共享源。",0,0,0);
    }

    public void Apply(GatewayPlan plan)
    {
        if (_plan != null)
        {
            if (_plan.Equivalent(plan)) { Refresh(plan); return; }
            Stop();
            if (State.Pending || State.Detail.Length>0) return;
        }
        string stage = "识别移动热点";
        try
        {
            LastStats = null;
            if (sharing.Pending) { InspectRecovery(); return; }
            var snapshot = platform.Inspect();
            _network = snapshot.Network ?? throw new InvalidOperationException(snapshot.Detail);
            CheckExit(_network,plan);
            OwnsSession = true;
            _ownsIngress = !plan.Options.Legacy;
            if (plan.Options.Legacy)
            {
                stage = "准备专用网卡和路由";
                worker.Start(plan);
                stage = "切换 Windows 共享源";
                sharing.Attach(_network, worker.TunnelAddress);
                if (!sharing.IsAttached(_network)) throw new InvalidOperationException("Windows 未确认热点共享源。");
            }
            else
            {
                stage = "网卡直收";
                worker.Start(plan with { Ingress = _network });
            }
            stage = "确认转发状态";
            _plan = plan;
            Present(worker.Read());
        }
        catch (Exception ex) { Stop($"{stage} · {Explain(ex)}"); }
    }

    public void Refresh(GatewayPlan plan)
    {
        if (_plan == null) return;
        try
        {
            if (_network == null || !worker.Running || (_plan.Options.Legacy
                ? !sharing.IsAttached(_network) : platform.Inspect().Network != _network))
                throw new InvalidOperationException("热点、专用内核或 Windows 共享状态已改变。");
            CheckExit(_network,plan);
            if (!_plan.SameCore(plan)) { Apply(plan); return; }
            if (!_plan.Equivalent(plan))
            {
                worker.UpdateLinks(plan.Options.Legacy ? plan : plan with { Ingress = _network });
                _plan = plan;
            }
            Present(worker.Read());
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Present(GatewayStats stats)
    {
        LastStats = stats;
        Nodes = stats.Nodes;
        bool observed = stats.Upload > 0 || stats.Download > 0 || stats.Connections > 0;
        string uplink = _plan!.Options.Aggregate ? $"聚合 {_plan.Links.Length} 条线路" : "主网卡";
        string mode = !_plan.Options.UseProxy ? "直连" :
            (_plan.Options.Global ? "全局代理" : "规则代理") + (_plan.Pin ? " · 节点固定主网卡" : "");
        if (!_plan.Options.Legacy)
        {
            string status = stats.Download > 0 ? "已向热点设备回送数据" :
                stats.Upload > 0 ? "已收到设备流量，等待回包" : "网卡直收已开启，等待设备流量";
            string detail = $"网卡直收 · {uplink} · {mode} · {_network!.Address}";
            if (stats.Ingress is { } counters)
                detail += $" · {counters.Devices} 台设备";
            State = new(true,false,false,status,detail,stats.Connections,stats.Upload,stats.Download);
            return;
        }
        State = new(true,false,false,observed ? "专用网卡已检测到流量" : "共享源已切换，等待设备流量",
            $"{uplink} · {mode} · {_network!.Address}" + (observed ? " · 未核验设备来源" : "。若手机上网后仍无流量，请停止共享并恢复原网络。"),
            stats.Connections,stats.Upload,stats.Download);
    }

    public void Fail(Exception error) => Stop(Explain(error));
    private static string Explain(Exception ex) => ex is InvalidOperationException ? ex.Message : "热点转发服务不可用，请检查移动热点与系统权限。";

    public void Stop(string detail = "", bool recover = false)
    {
        if (!OwnsSession && sharing.Pending && !recover) { InspectRecovery(); return; }
        _plan = null;
        _network = null;
        try
        {
            if (!_ownsIngress && (OwnsSession || recover))
            {
                if (sharing.Pending) sharing.Restore();
                if (sharing.Pending) throw new InvalidOperationException("Windows 共享源尚未恢复。");
            }
            worker.Stop();
            OwnsSession = _ownsIngress = false;
            if (sharing.Pending) { InspectRecovery(); return; }
            State = new(false,false,false,detail.Length == 0 ? "自动共享已关闭" : "自动共享已暂停",detail,0,0,0);
        }
        catch (IngressCleanupException ex)
        {
            OwnsSession = _ownsIngress = false;
            State = new(false,false,sharing.Pending,"未确认热点驱动状态",ex.Message,0,0,0);
        }
        catch (Exception ex)
        {
            State = new(false,false,true,"尚未完成恢复，请重试",Explain(ex),0,0,0);
        }
    }
}
