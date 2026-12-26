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
    private int _port = DefaultPort;

    public int CurrentPort => Volatile.Read(ref _port);
    public string CurrentBaseUrl => BuildBaseUrl(CurrentPort);

    public event Action<int>? PortChanged;

    public ApiClient()
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public void SetPort(int port)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        var previous = Interlocked.Exchange(ref _port, port);
        if (previous != port)
            PortChanged?.Invoke(port);
    }

    public async Task<SysStatusDto> GetSysStatusAsync(TimeSpan? timeout = null, CancellationToken ct = default)
        => await GetJsonAsync<SysStatusDto>("/api/status/sys", timeout ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<AuthStatusDto> GetAuthStatusAsync(CancellationToken ct = default)
        => await GetJsonAsync<AuthStatusDto>("/api/status/auth", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<WifiStatusDto> GetWifiStatusAsync(CancellationToken ct = default)
        => await GetJsonAsync<WifiStatusDto>("/api/wifi/status", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<ProxyStatusDto> GetProxyStatusAsync(CancellationToken ct = default)
        => await GetJsonAsync<ProxyStatusDto>("/api/proxy/status", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<ProxyNodesSnapshot> GetProxyNodesAsync(CancellationToken ct = default)
    {
        var raw = await GetTextAsync("/api/proxy/nodes", TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        return ProxyNodesParser.Parse(raw);
    }

    public async Task PostConnectAsync(CancellationToken ct = default)
        => await PostJsonAsync("/api/connect", new { }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task PostDisconnectAsync(CancellationToken ct = default)
        => await PostJsonAsync("/api/disconnect", new { }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task PostRestartAuthAsync(CancellationToken ct = default)
        => await PostJsonAsync("/api/restartAuth", new { }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task PostForceLogoutAsync(CancellationToken ct = default)
        => await PostJsonAsync("/api/forceLogout", new { }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task SetWifiEnabledAsync(bool enabled, CancellationToken ct = default)
        => await PostJsonAsync("/api/wifi/enable", new { enabled }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task PostWifiCommandAsync(string command, CancellationToken ct = default)
        => await PostJsonAsync("/api/wifi/command", new { command }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task<ProxyStatusDto> UpdateProxySettingsAsync(
        bool? linkAggregation = null,
        bool? networkProxy = null,
        string? mode = null,
        IReadOnlyList<string>? bypassProcesses = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object>();
        if (linkAggregation.HasValue) payload["link_aggregation"] = linkAggregation.Value;
        if (networkProxy.HasValue) payload["network_proxy"] = networkProxy.Value;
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

    public async Task SubscribeProxyAsync(string url, CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/subscribe", new { url }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);

    public async Task RefreshSubscriptionAsync(CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/refresh", new { }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);

    public async Task ImportClashConfigAsync(string name, string text, CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/import", new { name, text }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

    public async Task SelectProxyNodeAsync(string group, string name, CancellationToken ct = default)
        => await PostJsonAsync("/api/proxy/select", new { group, name }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

    public async Task<Dictionary<string, int>> TestProxyDelayAsync(string? group = null, CancellationToken ct = default)
    {
        object payload = string.IsNullOrWhiteSpace(group) ? new { } : new { group };
        var raw = await PostJsonAndReadAsync("/api/proxy/delay", payload, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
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

    public async Task<SessionsConfigDto> GetSessionsConfigAsync(CancellationToken ct = default)
        => await GetJsonAsync<SessionsConfigDto>("/api/sessions/config", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<SessionsConfigDto> UpdateSessionsConfigAsync(
        string? mainNic = null,
        string? authEthernet = null,
        string? authWifi = null,
        string? changedNic = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(mainNic))
            payload["main_nic"] = mainNic;
        if (!string.IsNullOrWhiteSpace(changedNic))
            payload["changed_nic"] = changedNic;

        if (!string.IsNullOrWhiteSpace(authEthernet) || !string.IsNullOrWhiteSpace(authWifi))
        {
            var auth = new Dictionary<string, string>();
            if (!string.IsNullOrWhiteSpace(authEthernet)) auth["ethernet"] = authEthernet;
            if (!string.IsNullOrWhiteSpace(authWifi)) auth["wifi"] = authWifi;
            payload["auth"] = auth;
        }

        var raw = await PostJsonAndReadAsync("/api/sessions/config", payload, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SessionsConfigDto>(raw, JsonOptions)
               ?? throw new InvalidOperationException("更新会话分配返回空 JSON");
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
        => await ProbeConfigV2Async(CurrentPort, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

    public async Task<(ConfigV2ResponseDto Parsed, string RawJson)> ProbeConfigV2Async(
        int port,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var raw = await GetTextAtPortAsync(port, "/api/v2/config", timeout ?? TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<ConfigV2ResponseDto>(raw, JsonOptions)
                     ?? new ConfigV2ResponseDto();
        return (parsed, raw);
    }

    public async Task<SysStatusDto> ProbeSysStatusAsync(
        int port,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var raw = await GetTextAtPortAsync(port, "/api/status/sys", timeout ?? TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SysStatusDto>(raw, JsonOptions)
               ?? throw new InvalidOperationException("接口 /api/status/sys 返回空 JSON");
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

    private static string BuildBaseUrl(int port) => $"http://127.0.0.1:{port}";

    private string BuildUri(string path) => $"{BuildBaseUrl(CurrentPort)}{path}";

    private static string BuildUri(int port, string path) => $"{BuildBaseUrl(port)}{path}";

    private async Task<T> GetJsonAsync<T>(string path, TimeSpan timeout, CancellationToken ct)
    {
        var text = await GetTextAsync(path, timeout, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(text, JsonOptions)
               ?? throw new InvalidOperationException($"接口 {path} 返回空 JSON");
    }

    private Task<string> GetTextAsync(string path, TimeSpan timeout, CancellationToken ct)
        => GetTextAtPortAsync(CurrentPort, path, timeout, ct);

    private async Task<string> GetTextAtPortAsync(int port, string path, TimeSpan timeout, CancellationToken ct)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var resp = await _http.GetAsync(BuildUri(port, path), cts.Token).ConfigureAwait(false);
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
        using var resp = await _http.PostAsync(BuildUri(path), content, cts.Token).ConfigureAwait(false);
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
                message = err?.Message;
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
