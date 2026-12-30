using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

namespace ESNetauthPro.Gui;

public partial class MainWindow
{
    private readonly HotspotSession _gateway = new(new WindowsHotspotPlatform(), new HotspotSharing(), new HotspotWorker());
    private readonly SemaphoreSlim _gatewayGate = new(1, 1);
    private CancellationTokenSource? _gatewayRequest;
    private static readonly TimeSpan GatewayStopTimeout = TimeSpan.FromSeconds(20);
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
        HotspotSnapshot snapshot;
        try
        {
            // A delayed HNetShare query must not hold the stop/recovery gate.
            snapshot = await ReadHotspotAsync(_cts.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception)
        {
            snapshot = new(null, false, false, "未能读取移动热点状态。请检查 Windows 共享信息及权限。");
        }
        if (_isExiting || _cts.IsCancellationRequested) return;
        int usable = _gatewayLinks?.Links.Count(l => l.IsActive && l.Online &&
            !string.IsNullOrWhiteSpace(l.Name) &&
            !l.Name.Equals(GatewayPlan.Device,StringComparison.OrdinalIgnoreCase) &&
            !l.Name.Equals(WindowsHotspotPlatform.TunName,StringComparison.OrdinalIgnoreCase)) ?? 0;
        var report = HotspotDiagnostics.Describe(snapshot, _gateway.State, _gateway.LastStats, usable);
        ProxyPage.SetHotspotDiagnostic(report, false, snapshot.Network != null);
    }

    private static Task<HotspotSnapshot> ReadHotspotAsync(CancellationToken ct) =>
        Task.Run(new WindowsHotspotPlatform().Inspect, ct).WaitAsync(TimeSpan.FromSeconds(6), ct);

    // Only a new toggle request can start a Windows hotspot. A policy edit is
    // rejected if its session disappeared while a refresh was still running.
    private async void RequestGateway(GatewayOptions? options)
    {
        if (_changingGateway || GatewayStopping || _isExiting || _cts.IsCancellationRequested ||
            _shutdownCancelPending) return;
        if (options == null)
        {
            _ = BeginGatewayStop(recover: _gateway.State is { Enabled: false, Pending: true });
            return;
        }
        if (_hostStartFailed || _gateway.State.Pending) return;
        _changingGateway = true;
        int epoch = Interlocked.Increment(ref _gatewayEpoch);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _gatewayRequest = request;
        bool editing = _activeGateway != null;
        ProxyPage.SetGatewayState(_gateway.State with
        {
            Busy = true, Status = editing ? "正在更新热点出口…" : "正在检查热点组件…", Detail = ""
        });
        try
        {
            if (!editing)
            {
                // Check the chosen route and node provider before prompting to install.
                _ = Plan(_gatewayLinks, _gatewayProxy, options);
                if (!await EnsureHotspotDriverAsync(request.Token))
                {
                    if (epoch == _gatewayEpoch) PresentGateway();
                    return;
                }
                if (epoch != _gatewayEpoch || _isExiting || request.IsCancellationRequested) return;
                ProxyPage.SetGatewayState(_gateway.State with { Busy = true, Status = "正在开启热点共享…", Detail = "" });
            }
            var links = _gatewayLinks;
            var proxy = _gatewayProxy;
            await Task.Run(async () =>
            {
                await _gatewayGate.WaitAsync(request.Token);
                try
                {
                    if (epoch != Volatile.Read(ref _gatewayEpoch) || editing != _gateway.State.Enabled) return;
                    await _gateway.ApplyAsync(Plan(links, proxy, options), links!, request.Token);
                }
                finally { _gatewayGate.Release(); }
            });
            if (epoch != _gatewayEpoch || _isExiting) return;
            _activeGateway = _gateway.State.Enabled ? options : null;
            PresentGateway();
            if (_activeGateway != null) SaveGatewayOptions(ProxyPage.CurrentGatewayOptions);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (epoch == _gatewayEpoch) PresentGateway();
        }
        catch (Exception ex)
        {
            if (epoch == _gatewayEpoch && !_isExiting)
                ProxyPage.SetGatewayState(_gateway.State with { Status = "未能应用热点设置",
                    Detail = ex is InvalidOperationException ? ex.Message : "请检查当前热点和代理配置。" });
        }
        finally { _changingGateway = false; _gatewayRequest = null; }
    }

    private void PresentGateway()
    {
        if (_cts.IsCancellationRequested || _isExiting) return;
        ProxyPage.SetGatewayState(GatewayStopping
            ? _gateway.State with { Busy = true, Status = "正在停止热点转发…",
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
            await Task.Run(async () =>
            {
                await _gatewayGate.WaitAsync();
                try
                {
                    if (epoch != Volatile.Read(ref _gatewayEpoch)) return;
                    await _gateway.RefreshAsync(() => Plan(links, proxy, options));
                }
                finally { _gatewayGate.Release(); }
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
        _gatewayRequest?.Cancel();
        _activeGateway = null;
        if (!recover && !_changingGateway && !_checkingGateway && !_gateway.OwnsSession)
        {
            PresentGateway();
            return Task.FromResult(true);
        }
        var stop = Task.Run(async () =>
        {
            await _gatewayGate.WaitAsync();
            try
            {
                // Old sharing journals require an explicit recovery request.
                if (!_gateway.OwnsSession && !recover) return true;
                return await _gateway.StopAsync(recover);
            }
            finally { _gatewayGate.Release(); }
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
            SetConnectionIndicator(null, "正在停止热点转发", "正在等待热点服务退出…");
        try { return await stop.WaitAsync(GatewayStopTimeout); }
        catch (TimeoutException)
        {
            // A COM call can still be in flight. Never start another writer on timeout.
            return false;
        }
    }
}
