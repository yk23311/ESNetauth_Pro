using ESNetauthPro.Gui.Models;

namespace ESNetauthPro.Gui.Services;

internal sealed record HotspotInputs(LinksSnapshot Links, ProxyStatusDto Proxy);

// Sample the local host only. A driver install can invalidate both the old
// uplink and a still-running TUN, even when their adapter IDs haven't changed.
internal sealed class HotspotReadiness(
    Func<CancellationToken, Task<HotspotInputs>> read,
    Func<int, CancellationToken, Task> notify,
    Func<CancellationToken, Task>? delay = null)
{
    internal static string? Topology(LinksSnapshot links)
    {
        var active = string.Join("|", links.Links
            .Where(l => l.IsActive && l.Online && l.Name.Length > 0 &&
                !l.Name.Equals(WindowsHotspotPlatform.TunName, StringComparison.OrdinalIgnoreCase) &&
                !l.Name.Equals(GatewayPlan.Device, StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => l.Id, StringComparer.Ordinal)
            .Select(l => $"{l.Id}/{l.Name}/{l.Ipv4}"));
        return active.Length > 0 ? links.PrimaryId + "|" + active : null;
    }

    internal async Task<HotspotInputs> WaitAsync(int rebind, int samples, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int seconds = rebind > 0 ? 36 : 16;
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        string? previous = null;
        int stable = 0;
        string reason = "电脑网络尚未稳定，请等待上行网卡恢复后重试。";
        try
        {
            for (int i = 0; i < seconds; i++)
            {
                if (i > 0) await (delay?.Invoke(limit.Token) ?? Task.Delay(1000, limit.Token)).ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
                HotspotInputs current;
                try
                {
                    // Resending the same generation is idempotent even if the
                    // previous acknowledgement was lost during the rebind.
                    if (rebind > 0)
                    {
                        await notify(rebind, limit.Token).ConfigureAwait(false);
                        rebind = 0;
                    }
                    current = await read(limit.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!limit.IsCancellationRequested &&
                    ex is IOException or HttpRequestException or TimeoutException or InvalidOperationException or OperationCanceledException)
                {
                    if (rebind > 0 && i >= 2)
                        throw new InvalidOperationException("驱动已安装，未能确认电脑 TUN 重绑，请检查代理控制。");
                    stable = 0;
                    continue;
                }
                var (links, pc) = current;
                string? topology = Topology(links);
                if (links.Pending || topology == null)
                {
                    stable = 0;
                    reason = "电脑上行网卡尚未就绪，请等待网络恢复后重试。";
                    continue;
                }
                if (pc.Tun && !pc.TunNow && (pc.Running || pc.TunHealth is "recovering" or "failed" or "degraded"))
                {
                    stable = 0;
                    reason = "电脑 TUN 尚未恢复，请查看代理控制中的状态后重试。";
                    continue;
                }
                string stamp = $"{pc.TunGeneration}|{topology}";
                stable = stamp == previous ? stable + 1 : 1;
                previous = stamp;
                if (stable >= samples) return current;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException(reason);
    }
}
