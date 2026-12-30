using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui;

public partial class MainWindow
{
    private readonly HotspotGateway _gateway = new(new WindowsHotspotPlatform(), new HotspotSharing(), new HotspotWorker());
    private readonly object _gatewayGate = new();
    private static readonly TimeSpan GatewayStopTimeout = TimeSpan.FromSeconds(15);
    private Task<bool>? _gatewayStop;
    private bool GatewayStopping => _gatewayStop is { IsCompleted: false };
    private GatewayOptions? _activeGateway;
    private bool _changingGateway, _checkingGateway;
    private int _gatewayEpoch;
    private LinksSnapshot? _gatewayLinks;
    private ProxyStatusDto? _gatewayProxy;

    private static GatewayPlan Plan(LinksSnapshot? links, ProxyStatusDto? proxy, GatewayOptions options)
    {
        if (links == null || proxy == null)
            throw new InvalidOperationException("等待电脑网络状态更新，请稍后再试。");
        long stamp=0;
        if (options.UseProxy)
        {
            var file=new FileInfo(Path.Combine(AppContext.BaseDirectory,"proxy-nodes.yaml"));
            if (file.Exists) stamp=file.LastWriteTimeUtc.Ticks;
        }
        return GatewayPlan.Create(links,proxy,options,stamp);
    }

    private async void DiagnoseHotspot()
    {
        if (_isExiting || _cts.IsCancellationRequested || _changingGateway || GatewayStopping) return;
        ProxyPage.SetHotspotDiagnostic("正在读取热点网卡与 Windows 共享源…", true);
        string report;
        bool detected = false;
        try
        {
            int usable = _gatewayLinks?.Links.Count(l => l.IsActive && l.Online &&
                !string.IsNullOrWhiteSpace(l.Name) &&
                !l.Name.Equals(GatewayPlan.Device,StringComparison.OrdinalIgnoreCase) &&
                !l.Name.Equals(WindowsHotspotPlatform.TunName,StringComparison.OrdinalIgnoreCase)) ?? 0;
            // A delayed HNetShare query must not hold the stop/recovery gate.
            var snapshot = await ReadHotspotAsync(_cts.Token);
            var state = _gateway.State;
            detected = snapshot.Network != null;
            string detail = state.Enabled && _gateway.LastStats is { } stats
                ? $"专用路由 {stats.TunnelAddress}/30" : "";
            report = HotspotDiagnostics.Describe(snapshot, state.Enabled, state.Pending, usable, detail);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception) { report = "未能读取移动热点状态。请检查 Windows 共享信息及权限。"; }
        if (!_isExiting) ProxyPage.SetHotspotDiagnostic(report, false, detected);
    }

    private static Task<HotspotSnapshot> ReadHotspotAsync(CancellationToken ct) =>
        Task.Run(new WindowsHotspotPlatform().Inspect, ct).WaitAsync(TimeSpan.FromSeconds(6), ct);

    private async void StartMobile()
    {
        if (_isExiting || _cts.IsCancellationRequested || _shutdownCancelPending || _changingGateway ||
            GatewayStopping || _gateway.State.Enabled || _gateway.State.Pending || _hotspot.State.Enabled) return;
        ProxyPage.SetHotspotDiagnostic("正在请求 Windows 开启移动热点…", true);
        try
        {
            var snapshot = await ReadHotspotAsync(_cts.Token);
            if (_isExiting || _cts.IsCancellationRequested) return;
            bool detected = snapshot.Network != null;
            // The default profile may differ from the original ICS upstream.
            string result = detected ? "已识别移动热点，保留现有共享源。可直接开启自动共享。" :
                await HotspotMobile.StartAsync(_cts.Token);
            if (!_isExiting) ProxyPage.SetHotspotDiagnostic(result, false, detected);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!_isExiting) ProxyPage.SetHotspotDiagnostic("请在 Windows 移动热点设置中检查状态。", false);
        }
    }

    // UI requests and background refreshes share one serialized ICS owner.
    // Dropping a stale poll must never restart a disabled hotspot.
    private async void RequestGateway(GatewayOptions? options)
    {
        if (_changingGateway || GatewayStopping || _isExiting || _cts.IsCancellationRequested ||
            _shutdownCancelPending || _hotspot.State.Enabled) return;
        if (options == null)
        {
            _ = BeginGatewayStop(recover: _gateway.State is { Enabled: false, Pending: true });
            return;
        }
        if (_hostStartFailed) return;
        _changingGateway = true;
        int epoch = Interlocked.Increment(ref _gatewayEpoch);
        ProxyPage.SetGatewayState(_gateway.State with { Busy = true, Status = "正在准备热点专用网卡…" });
        var links = _gatewayLinks;
        var proxy = _gatewayProxy;
        try
        {
            await Task.Run(() =>
            {
                lock (_gatewayGate)
                {
                    if (epoch != Volatile.Read(ref _gatewayEpoch)) return;
                    _gateway.Apply(Plan(links,proxy,options));
                }
            });
            if (epoch != _gatewayEpoch || _isExiting) return;
            _activeGateway = _gateway.State.Enabled ? options : null;
            PresentGateway();
        }
        catch (Exception ex)
        {
            if (epoch == _gatewayEpoch && !_isExiting)
                ProxyPage.SetGatewayState(_gateway.State with { Status="未能应用热点设置",
                    Detail=ex is InvalidOperationException ? ex.Message : "请检查当前热点和代理配置。" });
        }
        finally { _changingGateway=false; }
    }

    private void PresentGateway()
    {
        if (_cts.IsCancellationRequested || _isExiting) return;
        ProxyPage.SetGatewayState(GatewayStopping
            ? _gateway.State with { Busy = true, Status = "正在等待 Windows 恢复原共享源…",
                Detail = "操作完成前无法重新开启共享。若长时间没有响应，可选择退出。" }
            : _gateway.State);
        if (_gateway.Nodes.Length>0) ProxyPage.SetGatewayNodes(_gateway.Nodes);
    }

    private void TrackGateway(LinksSnapshot? links,ProxyStatusDto? proxy)
    {
        _gatewayLinks=links;
        _gatewayProxy=proxy;
        if (!_changingGateway && !_checkingGateway && !_isExiting && _activeGateway is { } options)
            _ = CheckGatewayAsync(links,proxy,options);
    }

    private async Task CheckGatewayAsync(LinksSnapshot? links, ProxyStatusDto? proxy, GatewayOptions options)
    {
        _checkingGateway=true;
        int epoch=_gatewayEpoch;
        try
        {
            await Task.Run(() =>
            {
                lock (_gatewayGate)
                {
                    if (epoch!=Volatile.Read(ref _gatewayEpoch)) return;
                    try { _gateway.Refresh(Plan(links,proxy,options)); }
                    catch(Exception ex) { _gateway.Fail(ex); }
                }
            });
            if (epoch!=_gatewayEpoch || _isExiting) return;
            if (!_gateway.State.Enabled) _activeGateway=null;
            PresentGateway();
        }
        finally { _checkingGateway=false; }
    }

    // Called on the UI thread. Keep one owner even if a caller stops waiting.
    // OS shutdown waits synchronously, so the task itself must not need the dispatcher.
    private Task<bool> BeginGatewayStop(bool recover = false)
    {
        if (_gatewayStop is { IsCompleted: false } pending) return pending;
        int epoch = Interlocked.Increment(ref _gatewayEpoch);
        _activeGateway=null;
        if (!recover && !_changingGateway && !_checkingGateway && !_gateway.OwnsSession)
        {
            PresentGateway();
            return Task.FromResult(true);
        }
        var stop = Task.Run(() =>
        {
            lock (_gatewayGate)
            {
                // Old journals belong to a previous explicit session. They
                // are restored only via the visible recovery button.
                if (!_gateway.OwnsSession && !recover) return true;
                _gateway.Stop(recover: recover);
                return !_gateway.State.Pending;
            }
        });
        _gatewayStop = stop;
        PresentGateway();
        _ = ObserveGatewayStopAsync(stop, epoch);
        return stop;
    }

    private async Task ObserveGatewayStopAsync(Task<bool> stop, int epoch)
    {
        await stop;
        if (epoch == _gatewayEpoch) PresentGateway();
    }

    private async Task<bool> WaitForGatewayStopAsync()
    {
        var stop = BeginGatewayStop();
        if (!stop.IsCompleted && !_hostStartFailed)
            SetConnectionIndicator(null, "正在恢复热点共享", "正在等待 Windows 确认原共享源…");
        try { return await stop.WaitAsync(GatewayStopTimeout); }
        catch (TimeoutException)
        {
            // A COM call can still be in flight. Never start another writer on timeout.
            return false;
        }
    }
}
