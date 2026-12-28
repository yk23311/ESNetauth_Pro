using ESNetauthPro.Gui.Models;

namespace ESNetauthPro.Gui.Services;

internal static class LinkUpdate
{
    // Accepted changes may wait for the previous session to log out. Never replay an uncertain write.
    public static async Task AwaitCommitAsync(LinkPatch patch,
        Func<CancellationToken, Task<LinksSnapshot>> read, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (true)
            {
                var result = await read(deadline.Token);
                if (!result.Pending)
                {
                    if (!string.IsNullOrWhiteSpace(result.Error))
                        throw new InvalidOperationException(result.Error);
                    if (result.Revision > patch.Revision) return;
                }
                await Task.Delay(350, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("网卡配置尚未确认生效，请检查注销状态和日志。");
        }
    }
}
