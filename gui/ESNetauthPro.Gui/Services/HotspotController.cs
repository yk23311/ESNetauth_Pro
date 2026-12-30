using System.Net.Sockets;
using ESNetauthPro.Gui.Models;

namespace ESNetauthPro.Gui.Services;

public sealed record HotspotState(bool Enabled, string Status, string Address, int Port,
    int ClientCount, bool TunEnabled, bool TunShared, string Detail, bool UseProxy = true);

// No persisted switch: every process starts closed. A slow ICS query must
// never block shutdown or reopen a listener after a disable / restart.
internal sealed class HotspotController(IHotspotPlatform platform, IHotspotRelay relay, Func<int, bool> ownsProxy)
{
    private readonly object _gate = new();
    private static readonly HotspotState Off = new(false, "共享已关闭", "", 0, 0, false, false, "");
    private HotspotState _state = Off;
    private bool _useProxy = true;
    private Task<HotspotSnapshot>? _inspection;
    private long _generation;
    private long _active = -1;

    public HotspotState State { get { lock (_gate) return _state; } }

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            ++_generation;
            relay.Stop();
            _state = Off with { Enabled = enabled, UseProxy = _useProxy, Status = enabled ? "正在检测热点…" : Off.Status };
        }
    }

    public void SetUseProxy(bool useProxy)
    {
        lock (_gate)
        {
            if (_useProxy == useProxy) return;
            _useProxy = useProxy;
            ++_generation;
            if (_state.Enabled) Pause("正在切换热点出口…", _state.TunEnabled);
            else _state = _state with { UseProxy = useProxy };
        }
    }

    private void Pause(string message, bool tun)
    {
        relay.Stop();
        _state = Off with { Enabled = true, Status = message, TunEnabled = tun, UseProxy = _useProxy };
    }

    public async Task RefreshAsync(ProxyStatusDto? proxy)
    {
        bool tun = proxy?.TunNow == true;
        long generation;
        Task<HotspotSnapshot> inspection;
        lock (_gate)
        {
            if (!_state.Enabled) return;
            if (proxy is not { Running: true, ApiReady: true } || !(proxy.LinkAggregation || proxy.NetworkProxy))
            {
                ++_generation;
                Pause(proxy == null ? "等待核心服务连接" : "请开启链路聚合或网络代理，并等待内核就绪。", tun);
                return;
            }
            // A retired query might already have captured a stale NIC before
            // blocking in COM. Never reuse it for a later toggle or retry.
            if (_active == _generation || _inspection is { IsCompleted: false }) return;
            generation = _active = ++_generation;
            inspection = _inspection = Task.Run(platform.Inspect);
        }

        try
        {
            var snapshot = await inspection.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            bool verified = snapshot.Network != null && ownsProxy(7899);
            lock (_gate)
            {
                if (generation != _generation) return;
                if (snapshot.Network is not { } nic)
                {
                    Pause(snapshot.Detail, tun);
                    return;
                }
                if (!verified)
                {
                    Pause("无法确认本机代理端口归属，已暂停共享。", tun);
                    return;
                }
                int port = relay.Start(nic, _useProxy);
                string route = !_useProxy
                    ? proxy.LinkAggregation ? "仅链路聚合" : "主网卡直连"
                    : !proxy.NetworkProxy ? "跟随电脑 · 未启用网络代理" : proxy.ModeNow switch
                    {
                        "global" => "跟随电脑 · 全局代理",
                        "direct" => "跟随电脑 · 直连",
                        _ => "跟随电脑 · 规则分流"
                    };
                string status = port == 7898 ? $"热点代理已就绪 · {route}" : $"7898 已占用，已切换端口 · {route}";
                string detail = tun ? snapshot.Detail : "";
                _state = new(true, status, nic.Address, port, relay.ClientCount, tun, tun && snapshot.TunShared, detail, _useProxy);
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (generation != _generation) return;
                Pause(ex switch
                {
                    SocketException se => $"暂时无法监听热点端口（{se.ErrorCode}），正在重试。",
                    TimeoutException => "热点检测超时，已暂停共享并等待重试。",
                    _ => "热点状态暂时不可用，已暂停共享并等待重试。"
                }, tun);
            }
        }
        finally
        {
            lock (_gate)
                if (_active == generation) _active = -1;
        }
    }
}
