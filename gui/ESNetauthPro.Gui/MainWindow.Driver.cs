using ESNetauthPro.Gui.Services;
using ESNetauthPro.Gui.Views;

namespace ESNetauthPro.Gui;

public partial class MainWindow
{
    private void LoadGatewayOptions()
    {
        var settings = GuiSettingsService.Load();
        ProxyPage.LoadGatewayOptions(new GatewayOptions(settings.HotspotAggregate, settings.HotspotProxy,
            settings.HotspotStrictUdp, settings.HotspotNode ?? "", settings.HotspotGlobal));
    }

    private void SaveGatewayOptions(GatewayOptions options)
    {
        var settings = GuiSettingsService.Load();
        settings.HotspotAggregate = options.Aggregate;
        settings.HotspotProxy = options.UseProxy;
        settings.HotspotStrictUdp = options.StrictUdp;
        settings.HotspotNode = options.Node;
        settings.HotspotGlobal = options.Global;
        if (!GuiSettingsService.Save(settings, out _))
            ProxyPage.SetHotspotDiagnostic("本次出口设置已生效，但未能保存。请检查设置目录权限。", false);
    }

    private async Task<bool> EnsureHotspotDriverAsync(CancellationToken ct)
    {
        var result = await DriverProvisioning.Windows().EnsureAsync(async () =>
        {
            if (!await Confirm.AskAsync(this, "安装热点驱动", DriverProvisioning.Notice, "下载并安装"))
                return false;
            ct.ThrowIfCancellationRequested();
            ProxyPage.SetGatewayState(_gateway.State with { Busy=true, Status="正在下载并校验热点驱动…",
                Detail="校验通过后会自动安装，请等待 Windows 完成操作。" });
            return true;
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (result.Outcome != DriverOutcome.Ready)
        {
            ProxyPage.SetHotspotDiagnostic(result.Message, false);
            return false;
        }
        // An installed service may be stopped, pending a reboot or owned by another application.
        await Task.Run(HotspotNdis.CheckAvailable, ct);
        return true;
    }
}
