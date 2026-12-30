using ESNetauthPro.Gui.Models;
using System.Text.Json;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace ESNetauthPro.Gui.Services;

public sealed record GatewayOptions(bool Aggregate = true, bool UseProxy = false, bool StrictUdp = false, string Node = "");
public sealed record GatewayState(bool Enabled, bool Busy, bool Pending, string Status, string Detail,
                                  int Connections, long Upload, long Download);

internal sealed record GatewayStats(int Connections, long Upload, long Download, string[] Nodes);
internal sealed record GatewayLink(string Name, int Weight);

internal sealed record GatewayPlan(GatewayOptions Options, bool Pin, string Primary, GatewayLink[] Links, long Revision)
{
    internal const string Device = "ESNetauth-Hotspot";
    internal const string Address = "198.19.254.1";
    public static GatewayPlan Create(LinksSnapshot links, ProxyStatusDto pc, GatewayOptions options, long revision)
    {
        if (options.UseProxy && revision == 0)
            throw new InvalidOperationException("请先在订阅管理中导入节点或更新订阅。");
        bool pin = pc.PinProxy && options.UseProxy;
        var usable = links.Links.Where(card =>
            card.IsActive && card.Online && !string.IsNullOrWhiteSpace(card.Name) && !card.Name.Any(char.IsControl) &&
            !card.Name.Equals(Device, StringComparison.OrdinalIgnoreCase) &&
            !card.Name.Equals(WindowsHotspotPlatform.TunName, StringComparison.OrdinalIgnoreCase)).ToList();
        string primary = usable.Find(x => x.Id == links.PrimaryId)?.Name ?? "";
        if ((pin || !options.Aggregate) && primary.Length == 0)
            throw new InvalidOperationException("主网卡不可用。请检查主网卡，或改用可用的聚合线路。");
        GatewayLink[] routes = options.Aggregate
            ? usable.Where(x => x.Aggregate && x.EffectiveWeight is > 0 and <= 100)
                .OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => new GatewayLink(x.Name, x.EffectiveWeight)).ToArray()
            : [new(primary, 1)];
        if (routes.Length == 0)
            throw new InvalidOperationException("暂无在线的聚合网卡。请先为可用网卡开启「参与链路聚合」。");
        return new(options, pin, pin ? primary : "", routes, options.UseProxy ? revision : 0);
    }

    public bool SameCore(GatewayPlan next) => Options == next.Options && Pin == next.Pin &&
        Primary == next.Primary && Revision == next.Revision;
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
            "IP-CIDR,0.0.0.0/8,REJECT,no-resolve", "IP-CIDR,127.0.0.0/8,REJECT,no-resolve",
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
            ["find-process-mode"]="off", ["profile"]=new Map {["store-selected"]=false},
            ["tun"]=new Map
            {
                ["enable"]=true, ["device"]=Device, ["stack"]="gvisor", ["mtu"]=1500,
                ["auto-route"]=false, ["auto-detect-interface"]=false, ["strict-route"]=false,
                ["dns-mode"]="disabled", ["dns-hijack"]=new[]{"any:53","tcp://any:53"},
                ["disable-icmp-forwarding"]=true
            },
            // The pinned core derives the Wintun /30 from this range even in redir-host mode.
            ["dns"]=new Map
            {
                ["enable"]=true, ["ipv6"]=false, ["enhanced-mode"]="redir-host",
                ["fake-ip-range"]=Address+"/30", ["default-nameserver"]=new[]{"223.5.5.5","119.29.29.29"},
                ["nameserver"]=Pin ? new[]{"223.5.5.5#pinned","119.29.29.29#pinned"} : new[]{"223.5.5.5#uplink","119.29.29.29#uplink"}
            },
            ["proxy-providers"]=providers, ["proxy-groups"]=groups, ["rules"]=rules
        };
        if (Options.UseProxy)
        {
            var dial = new Map {["dialer-proxy"]=Pin ? "pinned" : "uplink"};
            if (Pin)
            {
                dial["interface-name"] = Primary;
                cfg["proxies"]=new[]{new Map {["name"]="pinned",["type"]="direct",["interface-name"]=Primary}};
            }
            bool auto = string.IsNullOrEmpty(Options.Node);
            providers["nodes"]=new Map
            {
                ["type"]="file", ["path"]="./proxy-nodes.yaml", ["override"]=dial,
                ["exclude-type"]="rematch|dns|direct",
                ["health-check"]=new {enable=auto,lazy=true,interval=600,url="https://www.gstatic.com/generate_204"}
            };
            groups.Add(new Map {["name"]="selected", ["type"]=auto?"url-test":"select",
                ["use"]=new[]{"nodes"}, ["empty-fallback"]="REJECT"});
            // Unsupported UDP skips its first match. Never fall through to direct for TCP.
            rules.Add("MATCH,selected");
            rules.Add(Options.StrictUdp ? "NETWORK,udp,REJECT" : "NETWORK,udp,uplink");
            rules.Add("MATCH,REJECT");
        }
        else rules.Add("MATCH,uplink");
        return JsonSerializer.Serialize(cfg);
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

// Called serially off the UI thread. Never destroy the adapter before restoring its share.
internal sealed class HotspotGateway(IHotspotPlatform platform, IHotspotSharing sharing, IGatewayWorker worker)
{
    private HotspotNetwork? _network;
    private GatewayPlan? _plan;
    public bool OwnsSession { get; private set; }
    public GatewayState State { get; private set; } = new(false,false,false,"自动共享已关闭","",0,0,0);
    public string[] Nodes { get; private set; } = [];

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
            if (State.Pending) return;
        }
        try
        {
            if (sharing.Pending) { InspectRecovery(); return; }
            var snapshot = platform.Inspect();
            _network = snapshot.Network ?? throw new InvalidOperationException(snapshot.Detail);
            OwnsSession = true;
            worker.Start(plan);
            sharing.Attach(_network);
            if (!sharing.IsAttached(_network)) throw new InvalidOperationException("Windows 未确认热点共享源。");
            _plan = plan;
            Present(worker.Read());
        }
        catch (Exception ex) { Fail(ex); }
    }

    public void Refresh(GatewayPlan plan)
    {
        if (_plan == null) return;
        try
        {
            if (_network == null || !worker.Running || !sharing.IsAttached(_network))
                throw new InvalidOperationException("热点、专用内核或 Windows 共享状态已改变。");
            if (!_plan.SameCore(plan)) { Apply(plan); return; }
            if (!_plan.Equivalent(plan))
            {
                worker.UpdateLinks(plan);
                _plan = plan;
            }
            Present(worker.Read());
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Present(GatewayStats stats)
    {
        Nodes = stats.Nodes;
        bool observed = stats.Upload > 0 || stats.Download > 0 || stats.Connections > 0;
        string uplink = _plan!.Options.Aggregate ? $"聚合 {_plan.Links.Length} 条线路" : "主网卡";
        string mode = _plan.Options.UseProxy ? _plan.Pin ? "节点固定主网卡" : "使用代理节点" : "直连";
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
            if (sharing.Pending) sharing.Restore();
            if (sharing.Pending) throw new InvalidOperationException("Windows 共享源尚未恢复。");
            worker.Stop();
            OwnsSession = false;
            State = new(false,false,false,detail.Length == 0 ? "自动共享已关闭" : "自动共享已暂停",detail,0,0,0);
        }
        catch (Exception ex)
        {
            State = new(false,false,true,"尚未完成恢复，请重试",Explain(ex),0,0,0);
        }
    }
}
