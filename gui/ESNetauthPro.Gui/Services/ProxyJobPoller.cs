using System.Text.Json;

namespace ESNetauthPro.Gui.Services;

internal static class ProxyJobPoller
{
    public static async Task<string> WaitAsync(
        long jobId, Func<CancellationToken, Task<string>> readStatus, CancellationToken deadline)
    {
        while (true)
        {
            await Task.Delay(300, deadline).ConfigureAwait(false);
            string raw;
            try
            {
                raw = await readStatus(deadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
            {
                // Restarting the proxy core may outlast a single GET. Only the
                // status read is retryable, within the original job deadline.
                continue;
            }
            using var json = JsonDocument.Parse(raw);
            var job = json.RootElement;
            if (job.GetProperty("job_id").GetInt64() != jobId)
                throw new InvalidOperationException("代理任务已过期，请刷新状态后重试。");
            if (job.GetProperty("pending").GetBoolean()) continue;
            var error = job.GetProperty("error").GetString();
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            return job.GetProperty("result").GetRawText();
        }
    }
}
