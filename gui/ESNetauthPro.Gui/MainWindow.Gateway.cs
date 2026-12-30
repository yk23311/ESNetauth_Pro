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
    private readonly Queue<string> _gatewayEvents = new();
    private string? _lastTopology;

    private void RecordGateway(string message)
    {
        if (_gatewayEvents.Count >= 8) _gatewayEvents.Dequeue();
        _gatewayEvents.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}");
    }

    private async Task<HotspotInputs> ReadInputsAsync(CancellationToken ct)
    {
        var links = _api.GetLinksAsync(ct);
        var status = _api.GetProxyStatusAsync(ct);
        await Task.WhenAll(links, status).ConfigureAwait(false);
        return new(links.Result, status.Result);
    }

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
        if (_gatewayEvents.Count > 0) report += "\n最近事件\n" + string.Join("\n", _gatewayEvents);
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
            var readiness = new HotspotReadiness(ReadInputsAsync, _api.NotifyDriverRebindAsync);
            var links = _gatewayLinks;
            var proxy = _gatewayProxy;
            if (!editing)
            {
                var before = await ReadInputsAsync(request.Token);
                _ = Plan(before.Links, before.Proxy, options);
                int generation = before.Proxy.TunGeneration;
                var driver = await EnsureHotspotDriverAsync(request.Token);
                if (driver.Outcome != DriverOutcome.Ready)
                {
                    if (epoch == _gatewayEpoch) PresentGateway();
                    return;
                }
                if (epoch != _gatewayEpoch || _isExiting || request.IsCancellationRequested) return;
                RecordGateway(driver.InstalledNow ? "驱动安装完成，等待网络恢复" : "驱动已安装，复核上行");
                ProxyPage.SetGatewayState(_gateway.State with { Busy = true, Status = "正在确认电脑网络状态…",
                    Detail = driver.InstalledNow ? "等待网卡重新绑定和电脑 TUN 自检完成。" : "正在检查可用上行和电脑代理。" });
                (links, proxy) = await readiness.WaitAsync(driver.InstalledNow ? generation : 0,
                    driver.InstalledNow ? 3 : 1, request.Token);
                await Task.Run(HotspotNdis.CheckAvailable, request.Token);
                if (epoch != _gatewayEpoch || _isExiting || request.IsCancellationRequested) return;
                ProxyPage.SetGatewayState(_gateway.State with { Busy = true, Status = "正在开启热点共享…",
                    Detail = "移动热点就绪后将再次检查电脑出口。" });
            }
            async Task<GatewayPlan> Recheck(CancellationToken ct)
            {
                var fresh = await readiness.WaitAsync(0, 3, ct).ConfigureAwait(false);
                return Plan(fresh.Links, fresh.Proxy, options);
            }
            bool applied = false;
            await Task.Run(async () =>
            {
                await _gatewayGate.WaitAsync(request.Token);
                try
                {
                    if (epoch != Volatile.Read(ref _gatewayEpoch) || editing != _gateway.State.Enabled) return;
                    applied = await _gateway.ApplyAsync(Plan(links, proxy, options), links!, request.Token,
                        editing ? null : Recheck);
                }
                finally { _gatewayGate.Release(); }
            });
            if (epoch != _gatewayEpoch || _isExiting) return;
            if (!_gateway.State.Enabled) _activeGateway = null;
            if (applied && _gateway.State.Enabled)
            {
                _activeGateway = options;
                var saved = ProxyPage.CurrentGatewayOptions;
                ProxyPage.CommitGatewayOptions(saved);
                SaveGatewayOptions(saved);
                RecordGateway("共享已生效 · " + (!options.UseProxy ? "直连" : options.Global ? "全局代理" : "规则代理"));
            }
            else RecordGateway(editing ? "热点出口变更未生效" : "热点启动未完成");
            PresentGateway();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (epoch == _gatewayEpoch) PresentGateway();
        }
        catch (Exception ex)
        {
            if (epoch == _gatewayEpoch && !_isExiting)
            {
                RecordGateway("热点设置检查未通过");
                ProxyPage.SetGatewayState(_gateway.State with { Status = "未能应用热点设置",
                    Detail = ex is InvalidOperationException ? ex.Message : "请检查当前热点和代理配置。" });
            }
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
        if (_changingGateway || _activeGateway != null)
        {
            string? topology = links == null ? null : HotspotReadiness.Topology(links);
            if (topology != _lastTopology) RecordGateway(topology == null ? "等待电脑网络状态" : "已更新上行网卡状态");
            if (proxy != null && proxy.TunHealth != _gatewayProxy?.TunHealth)
                RecordGateway("电脑 TUN · " + Views.ProxyView.DescribeTun(proxy));
            _lastTopology = topology;
        }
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
                    await _gateway.RefreshAsync(links == null || proxy == null || links.Pending
                        ? null : () => Plan(links, proxy, options));
                }
                finally { _gatewayGate.Release(); }
            });
            if (epoch!=_gatewayEpoch || _isExiting) return;
            if (!_gateway.State.Enabled)
            {
                RecordGateway("热点转发已停止");
                _activeGateway=null;
            }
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
        bool stopped = await stop;
        if (epoch == _gatewayEpoch)
        {
            RecordGateway(stopped ? "已关闭热点转发" : "未能确认热点转发已关闭");
            PresentGateway();
        }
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
