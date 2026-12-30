using System.Net.Http;
using System.Text;
using System.Text.Json;
using ESNetauthPro.Gui.Models;

namespace ESNetauthPro.Gui.Services;

public sealed class ApiException : Exception
{
    public int StatusCode { get; }
    public string? ErrorCode { get; }

    public ApiException(int statusCode, string message, string? errorCode = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}

public sealed class ApiClient : IDisposable
{
    public const int DefaultPort = 8888;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private int _port;
    public int CurrentPort => Volatile.Read(ref _port);
    public event Action<int>? PortChanged;

    public ApiClient()
    {
        var handler = new HttpClientHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false };
        _http = new HttpClient(new HostApiHandler(handler, () =>
        {
            if (!NativeHost.IsRunning) return (0, string.Empty);
            return (NativeHost.Port, NativeHost.Token);
        }, SetPort))
        {
            BaseAddress = new Uri("http://127.0.0.1/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    private void SetPort(int port)
    {
        var previous = Interlocked.Exchange(ref _port, port);
        if (previous != port)
            PortChanged?.Invoke(port);
    }

    public async Task<SysStatusDto> GetSysStatusAsync(TimeSpan? timeout = null, CancellationToken ct = default)
        => await GetJsonAsync<SysStatusDto>("/api/status/sys", timeout ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public Task<LinksSnapshot> GetLinksAsync(CancellationToken ct)
        => GetJsonAsync<LinksSnapshot>("/api/links", TimeSpan.FromSeconds(5), ct);

    public Task PatchLinksAsync(LinkPatch patch, CancellationToken ct)
        => PostJsonAsync("/api/links", patch, TimeSpan.FromSeconds(15), ct);

    public Task LinkCommandAsync(string id, string command, CancellationToken ct)
        => PostJsonAsync("/api/links/command", new { id, command }, TimeSpan.FromSeconds(10), ct);

    public async Task<ProxyStatusDto> GetProxyStatusAsync(CancellationToken ct = default)
        => await GetJsonAsync<ProxyStatusDto>("/api/proxy/status", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public Task<string> GetConnectionsAsync(CancellationToken ct)
        => GetTextAsync("/api/proxy/connections", TimeSpan.FromSeconds(10), ct);

    public async Task<ProxyNodesSnapshot> GetProxyNodesAsync(CancellationToken ct = default)
    {
        var raw = await GetTextAsync("/api/proxy/nodes", TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        return ProxyNodesParser.Parse(raw);
    }

    public async Task<ProxyStatusDto> UpdateProxySettingsAsync(
        bool? linkAggregation = null,
        bool? networkProxy = null,
        string? mode = null,
        IReadOnlyList<string>? bypassProcesses = null,
        CancellationToken ct = default,
        bool? pinProxy = null,
        bool? cnDomain = null,
        bool? cnIp = null,
        bool? cnAggregate = null, bool? windowsDirect = null, bool? windowsUpdateAggregate = null)
    {
        var payload = new Dictionary<string, object>();
        if (linkAggregation.HasValue) payload["link_aggregation"] = linkAggregation.Value;
        if (networkProxy.HasValue) payload["network_proxy"] = networkProxy.Value;
        if (pinProxy.HasValue) payload["pin_proxy"] = pinProxy.Value;
        if (cnDomain.HasValue) payload["cn_domain"] = cnDomain.Value;
        if (cnIp.HasValue) payload["cn_ip"] = cnIp.Value;
        if (cnAggregate.HasValue) payload["cn_aggregate"] = cnAggregate.Value;
        if (windowsDirect.HasValue) payload["windows_direct"] = windowsDirect.Value;
        if (windowsUpdateAggregate.HasValue) payload["windows_update_aggregate"] = windowsUpdateAggregate.Value;
        if (!string.IsNullOrWhiteSpace(mode)) payload["mode"] = mode;
        if (bypassProcesses is not null) payload["bypass_processes"] = bypassProcesses;

        var raw = await PostJsonAndReadAsync("/api/proxy/settings", payload, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ProxyStatusDto>(raw, JsonOptions)
               ?? throw new InvalidOperationException("更新代理设置返回空 JSON");
    }

    public async Task SetSystemProxyAsync(bool enabled, CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/system_proxy", new { enabled }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task SetTunAsync(bool enabled, CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/tun", new { enabled }, TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);

    internal async Task NotifyDriverRebindAsync(int generation, CancellationToken ct)
    {
        try
        {
            await PostJsonAsync("/api/proxy/tun", new { enabled = true, rebind = generation },
                TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            throw new InvalidOperationException("正在切换网络会话，请稍后重试。", ex);
        }
    }

    public async Task SubscribeProxyAsync(string url, CancellationToken ct = default)
        => await RunProxyJobAsync("/api/proxy/subscribe", new { url }, ct).ConfigureAwait(false);

    public async Task RefreshSubscriptionAsync(CancellationToken ct = default)
        => await RunProxyJobAsync("/api/proxy/refresh", new { }, ct).ConfigureAwait(false);

    private async Task<string> RunProxyJobAsync(string path, object args, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(path == "/api/proxy/delay" ? 200 : 60));
        long id = 0;
        try
        {
            var start = await PostJsonAndReadAsync(path, args, TimeSpan.FromSeconds(10), deadline.Token).ConfigureAwait(false);
            using var queued = JsonDocument.Parse(start);
            id = queued.RootElement.GetProperty("job_id").GetInt64();
            return await ProxyJobPoller.WaitAsync(id,
                token => GetTextAsync("/api/proxy/job", TimeSpan.FromSeconds(5), token),
                deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (id > 0)
            {
                try
                {
                    await PostJsonAsync("/api/proxy/job", new { job_id = id }, TimeSpan.FromSeconds(2), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { /* Service may already be shutting down or the job has completed. */ }
            }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("等待代理任务超时，请刷新状态。");
        }
    }

    public async Task ImportClashConfigAsync(string name, string text, CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/import", new { name, text }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

    public async Task SelectProxyNodeAsync(string group, string name, CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/select", new { group, name }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task<Dictionary<string, int>> TestProxyDelayAsync(string? group = null, CancellationToken ct = default)
    {
        object payload = string.IsNullOrWhiteSpace(group) ? new { } : new { group };
        var raw = await RunProxyJobAsync("/api/proxy/delay", payload, ct).ConfigureAwait(false);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.TryGetInt32(out var ms))
                    result[prop.Name] = ms;
            }
        }
        return result;
    }

    public async Task<ConfigV2ResponseDto> PatchAutoAuthAsync(int revision, string accountId, bool enabled, CancellationToken ct)
    {
        var payload = new { revision, account_id = accountId, set = new { auto_auth = enabled }, password_action = "keep" };
        var json = await PostJsonAndReadAsync("/api/v2/config", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ConfigV2ResponseDto>(json, JsonOptions)
               ?? throw new InvalidOperationException("更新自动认证返回空 JSON");
    }

    public async Task<ConfigV2ResponseDto> PatchWebPortAsync(int revision, string accountId, int port, CancellationToken ct)
    {
        var payload = new { revision, account_id = accountId, set = new { web_port = port }, password_action = "keep" };
        var json = await PostJsonAndReadAsync("/api/v2/config", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ConfigV2ResponseDto>(json, JsonOptions)
               ?? throw new InvalidOperationException("更新本地 API 端口返回空 JSON");
    }

    public async Task<ShutdownStatusDto> PostShutdownAsync(
        bool exit = false,
        bool cancel = false,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object>();
        if (exit) payload["exit"] = true;
        if (cancel) payload["cancel"] = true;
        var raw = await PostJsonAndReadAsync("/api/shutdown", payload, timeout ?? TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ShutdownStatusDto>(raw, JsonOptions)
               ?? new ShutdownStatusDto();
    }

    public async Task<ShutdownStatusDto> GetShutdownStatusAsync(TimeSpan? timeout = null, CancellationToken ct = default)
        => await GetJsonAsync<ShutdownStatusDto>("/api/shutdown/status", timeout ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<LogsListDto> GetLogsListAsync(CancellationToken ct = default)
        => await GetJsonAsync<LogsListDto>("/api/logs", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<string> GetLogContentAsync(string fileName, CancellationToken ct = default)
    {
        var encoded = Uri.EscapeDataString(fileName);
        return await GetTextAsync($"/api/logs?file={encoded}", TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
    }

    public async Task<(ConfigV2ResponseDto Parsed, string RawJson)> GetConfigV2Async(CancellationToken ct = default)
    {
        var raw = await GetTextAsync("/api/v2/config", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<ConfigV2ResponseDto>(raw, JsonOptions)
                     ?? throw new InvalidOperationException("配置接口返回空 JSON");
        return (parsed, raw);
    }

    public async Task<ConfigV2ResponseDto> SaveConfigV2Async(ConfigV2SaveRequestDto request, CancellationToken ct = default)
    {
        var raw = await PostJsonAndReadAsync("/api/v2/config", request, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ConfigV2ResponseDto>(raw, JsonOptions)
               ?? throw new InvalidOperationException("保存配置返回空 JSON");
    }

    public async Task<ConfigV2ResponseDto> PatchAccountPasswordAsync(
        int revision,
        string accountId,
        string password,
        CancellationToken ct = default)
    {
        var payload = new
        {
            revision,
            account_id = accountId,
            password_action = "set",
            password
        };
        var raw = await PostJsonAndReadAsync("/api/v2/config", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ConfigV2ResponseDto>(raw, JsonOptions)
               ?? throw new InvalidOperationException("更新账号密码返回空 JSON");
    }

    public async Task ApplyConfigsAsync(CancellationToken ct = default)
        => await PostJsonAsync("/api/applyConfigs", new { apply = true }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    private async Task<T> GetJsonAsync<T>(string path, TimeSpan timeout, CancellationToken ct)
    {
        var text = await GetTextAsync(path, timeout, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(text, JsonOptions)
               ?? throw new InvalidOperationException($"接口 {path} 返回空 JSON");
    }

    private async Task<string> GetTextAsync(string path, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var resp = await _http.GetAsync(path, cts.Token).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return body;
    }

    private async Task PostJsonAsync(string path, object payload, TimeSpan timeout, CancellationToken ct)
    {
        _ = await PostJsonAndReadAsync(path, payload, timeout, ct).ConfigureAwait(false);
    }

    private async Task<string> PostJsonAndReadAsync(string path, object payload, TimeSpan timeout, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return await PostRawJsonAsync(path, json, timeout, ct).ConfigureAwait(false);
    }

    private async Task<string> PostRawJsonAsync(string path, string json, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(path, content, cts.Token).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return body;
    }

    private static void EnsureSuccess(HttpResponseMessage resp, string body)
    {
        if (resp.IsSuccessStatusCode)
            return;

        string? message = null;
        string? errorCode = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var err = JsonSerializer.Deserialize<ApiErrorDto>(body, JsonOptions);
                message = string.IsNullOrWhiteSpace(err?.Detail) ? err?.Message : err.Detail;
                errorCode = err?.Error;
            }
            catch
            {
                // Ignore non-JSON error bodies
            }
        }

        var finalMsg = !string.IsNullOrWhiteSpace(message)
            ? message!
            : !string.IsNullOrWhiteSpace(errorCode)
                ? errorCode!
                : $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";

        throw new ApiException((int)resp.StatusCode, finalMsg, errorCode);
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
