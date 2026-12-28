namespace ESNetauthPro.Gui.Services;

// Use the in-process host's current binding for every request. Never probe a port
// supplied by config.json or a pending save with a credential-bearing request.
internal sealed class HostApiHandler(
    HttpMessageHandler inner,
    Func<(int Port, string Token)> getBinding,
    Action<int> portChanged) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var (port, token) = getBinding();
        if (port is < 1 or > 65535 || string.IsNullOrEmpty(token))
            throw new InvalidOperationException("本进程的核心服务尚未就绪，无法执行此操作。");

        var uri = request.RequestUri!;
        if (!uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            throw new InvalidOperationException("无效的本机 API 路径");
        request.RequestUri = new Uri($"http://127.0.0.1:{port}{uri.PathAndQuery}");
        request.Headers.Add("X-ESNetauth-Token", token);
        portChanged(port);
        return base.SendAsync(request, ct);
    }
}
