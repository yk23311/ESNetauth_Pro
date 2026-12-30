using ESNetauthPro.Gui.Services;
using ESNetauthPro.Gui.Views;

namespace ESNetauthPro.Gui;

public partial class MainWindow
{
    private readonly RouteMeter _routes = new(AppContext.BaseDirectory, DateOnly.FromDateTime(DateTime.Now));
    private long _lastSave;
    private int _gatewaySession;
    private bool _ruleBusy;

    private void PresentTraffic()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var bytes = RouteMeter.ReadCore();
        _routes.Record(today, false, bytes.Direct, bytes.Proxy);
        var loops = RouteMeter.ReadLoops();
        _routes.RecordLoops(today, false, loops.Blocked, loops.LastUnix);
        if (_gateway.LastStats is { } stats)
        {
            if (_gatewaySession != stats.Session)
            {
                _gatewaySession = stats.Session;
                _routes.ResetGateway();
            }
            _routes.Record(today, true, stats.DirectBytes, stats.ProxyBytes);
            _routes.RecordLoops(today, true, stats.Blocked, stats.LastBlocked);
        }
        ProxyPage.SetRouteTraffic(_routes.Direct, _routes.Proxied);
        ProxyPage.SetLoopStatus(_routes.Blocked, _routes.LastBlocked);
        if (Environment.TickCount64 - _lastSave > 30000)
        {
            _lastSave = Environment.TickCount64;
            _routes.Save();
        }
    }

    private string _ruleState = "检查中";
    private string _ruleDate = "—";

    private async void RequestRuleData(bool restore)
    {
        if (_ruleBusy || _isExiting || _cts.IsCancellationRequested) return;
        _ruleBusy = true;
        ProxyPage.SetRuleDataStatus(_ruleState, _ruleState, _ruleDate, true);
        try
        {
            if (!await Confirm.AskAsync(this, restore ? "恢复内置规则库" : "更新国内规则库",
                (restore ? "使用本版本内置的域名库和 IP 库。" : "从 GitHub 下载域名库和 IP 库并校验两份文件。") +
                "下次启动客户端时生效，当前连接和自定义规则保持不变。", restore ? "恢复" : "更新")) return;
            var token = _cts.Token;
            using var client = UpdateService.CreateHttpClient();
            ProxyPage.SetRuleDataStatus("处理中", "处理中", _ruleDate, true);
            var date = await Task.Run(() => RuleDataService.Current.StageAsync(restore, client, token), token);
            _ruleState = "重启后生效";
            _ruleDate = date.ToString("yyyy-MM-dd");
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch
        {
            _ruleState = "操作失败，保留原库";
        }
        finally
        {
            _ruleBusy = false;
            if (!_isExiting && !_cts.IsCancellationRequested)
                ProxyPage.SetRuleDataStatus(_ruleState, _ruleState, _ruleDate, false);
        }
    }
}
