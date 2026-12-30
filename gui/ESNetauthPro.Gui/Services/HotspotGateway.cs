using ESNetauthPro.Gui.Models;
using System.Text.Json;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace ESNetauthPro.Gui.Services;

public sealed record GatewayOptions(bool Aggregate = true, bool UseProxy = false, bool StrictUdp = false,
                                    string Node = "", bool Global = false);
public sealed record GatewayState(bool Enabled, bool Busy, bool Pending, string Status, string Detail,
                                  int Connections, long Upload, long Download, int Devices = 0);

internal sealed record GatewayStats(int Connections, long Upload, long Download, string[] Nodes,
                                    long DirectBytes = 0, long ProxyBytes = 0, int Session = 0,
                                    long Blocked = 0, long LastBlocked = 0, IngressStats? Ingress = null);
internal sealed record IngressStats(long Tcp, long Udp, long Dns, long Replies, long Dropped, int Devices);
internal sealed record GatewayLink(string Name, int Weight);

internal sealed record GatewayPlan(GatewayOptions Options, bool Pin, string Primary, GatewayLink[] Links, long Revision,
                                   bool CnDomain, bool CnIp, bool CnAggregate)
{
    internal const string Device = "ESNetauth-Hotspot";
    // Set only after the parent has identified the active private adapter.
    public HotspotNetwork? Ingress { get; init; }
    private static readonly string[] DomesticSuffixes = ["music.163.com","music.126.net",
        "cn","xn--fiqs8s","xn--55qx5d","xn--io0a7i"];

    public static GatewayPlan Create(LinksSnapshot links, ProxyStatusDto pc, GatewayOptions options, long revision)
    {
        if (options.UseProxy && revision == 0)
            throw new InvalidOperationException("请先在订阅管理中导入节点或更新订阅。");
        // Compare effective options only. Desktop mode, TUN and disabled proxy settings must not restart sharing.
        if (!options.UseProxy) options = new(options.Aggregate);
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
            ["tun"]=new { enable=false },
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
        var dns = new Map
        {
            ["enable"]=true, ["ipv6"]=false, ["enhanced-mode"]="redir-host",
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
    void Start(GatewayPlan plan);
    void UpdateLinks(GatewayPlan plan);
    GatewayStats Read();
    void Stop();
}

// Only an explicit request can start forwarding. Windows keeps its own sharing configuration.
internal sealed class HotspotGateway(IHotspotPlatform platform, IHotspotSharing sharing, IGatewayWorker worker)
{
    private HotspotNetwork? _network;
    private GatewayPlan? _plan;

    private static void CheckExit(HotspotNetwork network, GatewayPlan plan)
    {
        if (plan.Links.Any(link=>string.Equals(link.Name,network.Name,StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(plan.Primary,network.Name,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("移动热点自身不能作为上行网卡，请检查聚合线路和主网卡。");
    }
    public bool OwnsSession { get; private set; }
    public GatewayState State { get; private set; } = new(false,false,false,"热点共享已关闭","",0,0,0);
    public string[] Nodes { get; private set; } = [];
    public GatewayStats? LastStats { get; private set; }

    public void InspectRecovery()
    {
        if (!OwnsSession && sharing.Pending)
            State = new(false,false,true,"旧版共享尚未恢复","请先恢复 Windows 共享源。",0,0,0);
    }

    public void RefreshCurrent()
    {
        if (_plan != null) Refresh(_plan);
    }

    // Only a user edit can roll back. Never retry a failed cleanup, an
    // automatic refresh, or a lease that changed while the worker stopped.
    public bool ApplyEdit(GatewayPlan plan, CancellationToken ct)
    {
        var old = _plan;
        bool canRestore = TryApply(plan);
        if (State.Enabled) return true;
        if (old == null || !canRestore || ct.IsCancellationRequested) return false;
        var error = State.Detail;
        Apply(old);
        if (State.Enabled)
            State = State with { Status = "未能切换出口，已恢复原设置", Detail = State.Detail + " · " + error };
        return false;
    }

    public void Apply(GatewayPlan plan) => TryApply(plan);

    // True only when starting the replacement failed cleanly and rollback is safe.
    private bool TryApply(GatewayPlan plan)
    {
        bool starting = false;
        var previous = _network;
        if (_plan != null)
        {
            if (_plan.Equivalent(plan)) { Refresh(plan); return false; }
            Stop();
            if (State.Pending || State.Detail.Length>0) return false;
        }
        string stage = "识别移动热点";
        try
        {
            LastStats = null;
            if (OwnsSession) throw new InvalidOperationException("上一次热点转发尚未停止。");
            if (sharing.Pending) { InspectRecovery(); return false; }
            var snapshot = platform.Inspect();
            _network = snapshot.Network ?? throw new InvalidOperationException(snapshot.Detail);
            if (previous != null && _network != previous)
                throw new InvalidOperationException("移动热点已变化，请重新开启热点共享。");
            CheckExit(_network,plan);
            stage = "启动热点转发";
            OwnsSession = true;
            starting = true;
            worker.Start(plan with { Ingress = _network });
            starting = false;
            stage = "确认转发状态";
            if (!worker.Running || platform.Inspect().Network != _network)
                throw new InvalidOperationException("移动热点已关闭或网卡已变化。");
            _plan = plan;
            Present(worker.Read());
            return false;
        }
        catch (Exception ex)
        {
            return StopCore($"{stage} · {Explain(ex)}", false) && starting && ex is not IngressCleanupException;
        }
    }

    public void Refresh(GatewayPlan plan)
    {
        if (_plan == null) return;
        try
        {
            if (_network == null || !worker.Running || platform.Inspect().Network != _network)
                throw new InvalidOperationException("热点已关闭、转发进程已停止或网卡已变化。");
            CheckExit(_network,plan);
            if (!_plan.SameCore(plan)) { Apply(plan); return; }
            if (!_plan.Equivalent(plan))
            {
                worker.UpdateLinks(plan with { Ingress = _network });
                _plan = plan;
            }
            Present(worker.Read());
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Present(GatewayStats stats)
    {
        if (stats.Ingress is not { } counters)
            throw new InvalidOperationException("热点收发状态不可用。");
        LastStats = stats;
        Nodes = stats.Nodes;
        string uplink = _plan!.Options.Aggregate ? $"聚合 {_plan.Links.Length} 条线路" : "主网卡";
        string mode = !_plan.Options.UseProxy ? "直连" :
            (_plan.Options.Global ? "全局代理" : "规则代理") + (_plan.Pin ? " · 节点固定主网卡" : "");
        string status = stats.Download > 0 ? "已向热点设备回送数据" :
            stats.Upload > 0 ? "已收到设备流量，等待回包" : "热点共享已开启，等待设备流量";
        string detail = $"{uplink} · {mode} · {_network!.Address}";
        State = new(true,false,false,status,detail,stats.Connections,stats.Upload,stats.Download,counters.Devices);
    }

    public void Fail(Exception error) => Stop(Explain(error));
    private static string Explain(Exception ex) => ex is InvalidOperationException ? ex.Message : "热点转发服务不可用，请检查移动热点与系统权限。";

    public void Stop(string detail = "", bool recover = false) => StopCore(detail, recover);

    private bool StopCore(string detail, bool recover)
    {
        _plan = null;
        _network = null;
        try
        {
            if (OwnsSession)
            {
                worker.Stop();
                OwnsSession = false;
            }
            else if (recover && sharing.Pending)
            {
                // Only a separate, explicit recovery action may touch a previous version's journal.
                sharing.Restore();
            }
            if (sharing.Pending) { InspectRecovery(); return false; }
            State = new(false,false,false,detail.Length == 0 ? "热点共享已关闭" : "热点共享已暂停",detail,0,0,0);
            return true;
        }
        catch (IngressCleanupException ex)
        {
            OwnsSession = false;
            State = new(false,false,sharing.Pending,"未确认热点驱动状态",ex.Message,0,0,0);
        }
        catch (Exception ex)
        {
            State = new(false,false,true,"尚未完成恢复，请重试",Explain(ex),0,0,0);
        }
        return false;
    }
}
