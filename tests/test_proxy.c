/* White-box regression tests. No real registry, network, drivers or proxy
 * DLL. Files are confined to a unique directory beneath the test directory. */
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <windows.h>
#include <winhttp.h>
#include "test.h"
#include "adapter_win32.h"
#include "platform_if/platform.h"
#include "links.h"

static struct {
    bool has_enable;
    DWORD enabled;
    bool has_server;
    wchar_t server[4096];
    bool fail_write_enable;
    bool fail_restore;
    bool fail_read;
} registry;

static LONG mock_reg_read(const wchar_t* name, void* data, DWORD* bytes)
{
    if (registry.fail_read) return ERROR_ACCESS_DENIED;
    if (!wcscmp(name, L"ProxyEnable")) {
        if (!registry.has_enable) return ERROR_FILE_NOT_FOUND;
        memcpy(data, &registry.enabled, sizeof registry.enabled);
    } else {
        CHECK(!wcscmp(name, L"ProxyServer"));
        if (!registry.has_server) return ERROR_FILE_NOT_FOUND;
        CHECK(*bytes >= (wcslen(registry.server) + 1) * sizeof(wchar_t));
        wcscpy(data, registry.server);
    }
    return ERROR_SUCCESS;
}

static LONG mock_reg_write(const wchar_t* name, const void* data, DWORD size)
{
    if (!wcscmp(name, L"ProxyEnable")) {
        if (registry.fail_write_enable && data && *(const DWORD*)data == 1) return ERROR_ACCESS_DENIED;
        registry.has_enable = data != NULL;
        registry.enabled = data ? *(const DWORD*)data : 0;
    } else {
        CHECK(!wcscmp(name, L"ProxyServer"));
        if (registry.fail_restore) return ERROR_ACCESS_DENIED;
        CHECK(size <= sizeof registry.server);
        registry.has_server = data != NULL;
        if (data) memcpy(registry.server, data, size);
    }
    return ERROR_SUCCESS;
}

BOOL WINAPI mock_notify(HINTERNET session, DWORD option, LPVOID buf, DWORD len)
{
    (void)session; (void)option; (void)buf; (void)len;
    return TRUE;
}

static const char* fail_path;
static bool mock_private(const char* path, const void* data, size_t n)
{
    if (fail_path && !strcmp(fail_path, path)) return false;
    return na_pf_file_replace_private(path, data, n);
}

static bool mock_adapters(na_adapter_visitor visit, void* ctx)
{
    const na_adapter_t nic = {
        .name = "Ethernet", .type = NA_IF_TYPE_ETHERNET,
        .up = true, .hardware_interface = true, .connector_present = true,
        .link = {.ipv4 = "192.0.2.5", .mac = "001122334455", .interface_index = 7}
    };
    visit(ctx, &nic);
    return true;
}

static int running;
static unsigned starts, stops, provider_puts;
static uint64_t generation;
static bool links_busy;
static uint64_t mock_generation(const na_web_t* app) { (void)app; return generation; }
static size_t links_online;
static unsigned weights[3] = {30, 10, 20};
static const char* primary_name;
static unsigned primary_type;
static bool mock_primary(const na_web_t* app, char* name, size_t cap, unsigned* type)
{
    if (!app->links || !primary_name || strlen(primary_name) >= cap) return false;
    strcpy(name, primary_name);
    *type = primary_type;
    return true;
}
static bool mock_routes(const na_web_t* app, na_route_visit_fn visit, void* ctx)
{
    if (!app->links) return false;
    for (size_t i = 0; i < links_online; ++i) {
        char name[48], id[48];
        snprintf(name, sizeof name, "card-%zu", i);
        snprintf(id, sizeof id, "id-%zu", i);
        visit(ctx, id, i == 1 ? "无线 \"二\"\\B" : name,
              i < 3 ? weights[i] : 10,
              i == 1 ? NA_IF_TYPE_WIFI : (i == 2 ? 243 : NA_IF_TYPE_ETHERNET));
    }
    return true;
}
static void mock_portals(const na_web_t* app, na_portal_visit_fn visit, void* ctx)
{
    if (!app->links) return;
    visit(ctx, "second.example");
    visit(ctx, "192.0.2.99");
    visit(ctx, "fe80::1%4");
}
static HINTERNET mock_open(HINTERNET session, const wchar_t* method, const wchar_t* path)
{
    if (!wcscmp(path, L"/providers/proxies/na-links")) {
        CHECK(!wcscmp(method, L"PUT"));
        ++provider_puts;
    }
    return session;
}
static unsigned fail_starts;
static int start_error = 1;
static bool fail_stop;
static int mock_start(const char* home, const char* config)
{
    CHECK(home && config);
    ++starts;
    if (fail_starts) { --fail_starts; return start_error; }
    running = 1;
    return 0;
}
static int mock_stop(void) { ++stops; running = 0; return fail_stop ? 1 : 0; }
static int mock_running(void) { return running; }
static int mock_validate(const char* provider) { return strstr(provider, "badnode") != NULL; }

static const char old_sub[] = "proxies:\n- { name: old, type: direct }\nrules:\n- MATCH,DIRECT\n";
static const char new_sub[] = "proxies:\n- { name: new, type: direct }\nrules:\n- MATCH,DIRECT # keep\n";
static const char old_nodes[] = "proxies:\n- { name: old, type: direct }\n";

static unsigned reads;
static ULONGLONG tick_offset;
static bool slow_read;
static ULONGLONG mock_ticks(void) { return GetTickCount64() + tick_offset; }
static DWORD http_status = 200;
static HANDLE block_read;
static HANDLE read_entered;
static bool truncated, oversized;
static BOOL mock_header(DWORD key, void* value, DWORD* size)
{
    if (key == (WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER)) {
        CHECK(*size == sizeof(DWORD));
        memcpy(value, &http_status, sizeof http_status);
        return TRUE;
    }
    return FALSE;
}
static BOOL mock_read(char* out, DWORD cap, DWORD* n)
{
    if (slow_read) tick_offset += 2500;
    if (block_read) {
        CHECK(SetEvent(read_entered));
        CHECK(WaitForSingleObject(block_read, 3000) == WAIT_OBJECT_0);
    }
    if (oversized) {
        memset(out, 'A', cap);
        *n = cap;
        return TRUE;
    }
    if (reads++ != 0) { *n = 0; return !truncated; }
    CHECK(cap > strlen(new_sub));
    *n = (DWORD)strlen(new_sub);
    memcpy(out, new_sub, *n);
    return TRUE;
}

#define RegGetValueW(root, path, name, flags, type, data, bytes) mock_reg_read(name, data, bytes)
#define RegOpenKeyExW(root, path, options, access, key) ((void)(key), ERROR_SUCCESS)
#define RegSetValueExW(key, name, res, type, data, bytes) ((void)(type), mock_reg_write(name, data, bytes))
#define RegDeleteValueW(key, name) mock_reg_write(name, NULL, 0)
#define RegCloseKey(key) ((void)(key))
#define InternetSetOptionW mock_notify
#define na_pf_file_replace_private mock_private
#define na_win32_visit_adapters mock_adapters
#define na_links_routes mock_routes
#define na_links_primary mock_primary
#define na_links_generation mock_generation
#define na_links_busy(app) ((void)(app), links_busy)
#define na_links_portals mock_portals
#define WinHttpOpen(...) ((HINTERNET)(uintptr_t)1)
#define WinHttpSetTimeouts(s, a, b, c, d) ((void)(s), (void)(a), TRUE)
#define WinHttpConnect(s, h, p, x) ((void)(h), (void)(p), (s))
#define WinHttpOpenRequest(s, m, p, a, b, c, f) ((void)(f), mock_open(s, m, p))
#define WinHttpAddRequestHeaders(...) TRUE
#define WinHttpSendRequest(s, a, b, body, len, f, g) ((void)(body), (void)(len), TRUE)
#define WinHttpReceiveResponse(...) TRUE
#define WinHttpQueryHeaders(s, k, n, value, size, index) mock_header(k, value, size)
#define WinHttpReadData(s, out, cap, n) mock_read(out, cap, n)
#define WinHttpCloseHandle(s) ((void)(s))
#define GetTickCount64 mock_ticks
#define NA_TUN_PROBE_FAKE 1
#define OpenProcessToken(proc, access, token) ((*(token) = CreateEventW(NULL, FALSE, FALSE, NULL)) != NULL)
#define GetTokenInformation(token, type, data, size, n) ((void)(n), (data)->TokenIsElevated = 1, TRUE)
#include "../src/apps/websrv/proxy.c"
#include "tun_health_cases.h"

static enum na_tun_health probe_result;
static uint64_t probe_stamp;
static unsigned probe_calls;
static enum na_tun_health na_tun_probe(uint64_t* stamp)
{
    ++probe_calls;
    *stamp = probe_stamp;
    return probe_result;
}

static void verify_file(const char* path, const char* expected)
{
    char* raw = NULL;
    size_t len = 0;
    CHECK(na_pf_file_read(path, PROXY_SUB_LIMIT, &raw, &len));
    CHECK(strlen(expected) == len && !memcmp(expected, raw, len));
    free(raw);
}

static void check_rules(struct na_proxy* p)
{
    char err[256] = {0};
    strcpy(p->app->active.portal, "portal.example");
    char* yaml = na_proxy_build_config_for_test(p, false, true, false, "Ethernet", NULL,
        "rules:\n- DOMAIN,one.test,REJECT # local\n- 'DOMAIN,two.test,REJECT-DROP'  # skip\n"
        "- \"DOMAIN,three.test,PASS\" # keep\n- MATCH,DIRECT # local\n", err, sizeof err);
    CHECK(yaml && strstr(yaml, "DOMAIN,portal.example,DIRECT\n"));
    CHECK(strstr(yaml, "  - 'DOMAIN,one.test,REJECT'\n  - 'DOMAIN,two.test,REJECT-DROP'\n"
                       "  - 'DOMAIN,three.test,PASS'\n  - 'MATCH,DIRECT'\n"));
    free(yaml);
    strcpy(p->app->active.portal, "2001:db8::10");
    yaml = na_proxy_build_config_for_test(p, true, true, false, "Ethernet", "Wifi",
                                          "rules:\n  - MATCH,DIRECT # comment\n", err, sizeof err);
    CHECK(yaml && strstr(yaml, "IP-CIDR6,2001:db8::10/128,DIRECT,no-resolve\n"));
    CHECK(strstr(yaml, "  - 'MATCH,dual-direct'\n"));
    free(yaml);
    CHECK(!na_proxy_build_config_for_test(p, false, true, false, "Ethernet", NULL,
                                          "rules:\n  - 'MATCH,DIRECT\n", err, sizeof err));
}

static void check_registry(struct na_proxy* p)
{
    registry.fail_read = true;
    CHECK(!system_proxy_enable(p) && !registry.has_server);
    registry.fail_read = false;
    fail_path = p->settings_path;
    CHECK(!system_proxy_enable(p) && !registry.has_server && !p->prev_saved);
    fail_path = NULL;
    CHECK(system_proxy_enable(p));
    CHECK(registry.enabled == 1 && registry.has_server);
    CHECK(system_proxy_disable(p) && !registry.has_server && !registry.has_enable);
    registry.has_server = true;
    registry.server[0] = 0;
    registry.fail_write_enable = true;
    CHECK(!system_proxy_enable(p) && registry.has_server && !registry.server[0]);
    registry.fail_write_enable = false;
    wmemset(registry.server, L'x', 1200);
    registry.server[1200] = 0;
    CHECK(system_proxy_enable(p));
    registry.fail_restore = true;
    CHECK(!system_proxy_disable(p) && p->prev_saved);
    registry.fail_restore = false;
    CHECK(system_proxy_disable(p) && !p->prev_saved && wcslen(registry.server) == 1200);
    CHECK(system_proxy_enable(p));
    p->want_system_proxy = true;
    wcscpy(registry.server, L"user-choice");
    CHECK(system_proxy_disable(p) && !wcscmp(registry.server, L"user-choice") && !p->want_system_proxy);
    struct na_proxy* loaded = calloc(1, sizeof *loaded);
    CHECK(loaded);
    *loaded = *p;
    loaded->want_system_proxy = true;
    settings_load(loaded);
    CHECK(!loaded->want_system_proxy);
    free(loaded);
}

static void check_recovery(struct na_proxy* p)
{
    char err[320] = {0};
    strcpy(p->sub_url, "https://source.example/synthetic?token=hidden");
    strcpy(p->updated_at, "before");
    p->network_proxy = true;
    p->want_system_proxy = true;
    CHECK(system_proxy_enable(p));
    char* status = status_json(p);
    CHECK(status && strstr(status, "source.example") && !strstr(status, "hidden"));
    free(status);
    /* Simulate a crash: reload the persisted snapshot, retaining user intent. */
    na_web_t* other = calloc(1, sizeof *other);
    CHECK(other);
    other->config_path = p->app->config_path;
    CHECK(na_proxy_init(other) && !other->proxy->prev_saved && other->proxy->want_system_proxy);
    CHECK(!wcscmp(registry.server, L"user-choice"));
    na_proxy_shutdown(other->proxy);
    free(other);
    CHECK(system_proxy_disable(p));
    CHECK(system_proxy_enable(p));

    CHECK(mock_private(p->sub_path, old_sub, strlen(old_sub)));
    CHECK(mock_private(p->nodes_path, old_nodes, strlen(old_nodes)));
    p->running = p->api_ready = true;
    running = 1;
    const char* url = "https://other.example/path";
    g_mihomo.validate_provider = NULL;
    CHECK(!commit_provider(p, new_sub, url, NULL, NULL, err, sizeof err));
    g_mihomo.validate_provider = mock_validate;
    CHECK(!commit_provider(p, "proxies:\n- {name: new, type: direct}\nrules:\n- RULE-SET,deny,REJECT\n",
                           url, NULL, NULL, err, sizeof err));
    verify_file(p->sub_path, old_sub);
    verify_file(p->nodes_path, old_nodes);
    CHECK(!commit_provider(p, "proxies:\n- badnode\n", url, NULL, NULL, err, sizeof err));
    CHECK(p->running && p->api_ready);
    fail_path = p->nodes_path;
    CHECK(!commit_provider(p, new_sub, url, NULL, NULL, err, sizeof err));
    fail_path = NULL;
    verify_file(p->sub_path, old_sub);
    verify_file(p->nodes_path, old_nodes);
    CHECK(p->running && p->system_proxy_now);
    fail_starts = 1;
    CHECK(!commit_provider(p, new_sub, url, NULL, NULL, err, sizeof err));
    CHECK(p->running && p->system_proxy_now);
    fail_starts = 2;
    CHECK(!commit_provider(p, new_sub, url, NULL, NULL, err, sizeof err));
    CHECK(!p->running && !p->system_proxy_now && !p->prev_saved);
    CHECK(!wcscmp(registry.server, L"user-choice"));
    CHECK(!strcmp(p->updated_at, "before") && strstr(p->sub_url, "hidden"));
    verify_file(p->sub_path, old_sub);
    verify_file(p->nodes_path, old_nodes);
    CHECK(!file_exists(p->journal_path));

    /* Simulate an interrupted two-file transaction before and after the commit point. */
    struct proxy_backup sub = {.path = p->sub_path}, nodes = {.path = p->nodes_path};
    CHECK(backup_input(&sub) && backup_input(&nodes));
    CHECK(journal_begin(p, 1, &sub, &nodes));
    CHECK(mock_private(p->sub_path, new_sub, strlen(new_sub)));
    CHECK(recover_provider(p) && !file_exists(p->journal_path));
    verify_file(p->sub_path, old_sub);
    verify_file(p->nodes_path, old_nodes);
    CHECK(commit_provider(p, new_sub, url, NULL, NULL, err, sizeof err));
    verify_file(p->sub_path, new_sub);
    CHECK(!strcmp(p->sub_url, url));
    CHECK(journal_begin(p, p->provider_generation, &sub, &nodes));
    CHECK(recover_provider(p) && !file_exists(p->journal_path));
    verify_file(p->sub_path, new_sub);
    free(sub.data);
    free(nodes.data);

    start_error = 2;
    fail_starts = 1;
    CHECK(!proxy_start(p, err, sizeof err) && p->stop_unconfirmed);
    start_error = 1;
    p->network_proxy = false;
    fail_stop = true;
    const char* disable = "{\"network_proxy\":false,\"link_aggregation\":false}";
    na_http_request_in_t req = {.host = "localhost", .path = "/api/proxy/settings",
                                .content_type = "application/json", .body = disable, .body_len = strlen(disable)};
    na_http_reply_t res = {0};
    na_proxy_api_settings(&req, &res, p->app);
    CHECK(res.status == 500 && p->stop_unconfirmed);
    free(res.body);
    status = status_json(p);
    CHECK(status && strstr(status, "\"stop_unconfirmed\":true"));
    free(status);
    fail_stop = false;
    memset(&res, 0, sizeof res);
    na_proxy_api_settings(&req, &res, p->app);
    CHECK(res.status == 200 && !p->stop_unconfirmed);
    free(res.body);

    fail_path = p->settings_path;
    req.body = "{\"mode\":\"global\"}";
    req.body_len = strlen(req.body);
    memset(&res, 0, sizeof res);
    na_proxy_api_settings(&req, &res, p->app);
    CHECK(res.status == 500 && strstr(res.body, "未保存"));
    free(res.body);
    fail_path = NULL;
}

static int snapshot_calls;
static int mock_snapshot(char* out, int cap)
{
    const char* payload = "{\"connections\":[{\"metadata\":{\"process\":\"cloudmusic.exe\"}}]}";
    ++snapshot_calls;
    if (snapshot_calls == 1) return 1024*1024;
    CHECK(cap > 1024*1024);
    strcpy(out, payload);
    return (int)strlen(payload);
}

static void check_connections(struct na_proxy* p)
{
    na_web_t* app = p->app;
    const char* token = app->api_token;
    const bool ready = p->api_ready;
    na_http_request_in_t req = {.host="localhost", .path="/api/proxy/connections"};
    na_http_reply_t res = {0};
    app->api_token = "test-local-only";
    g_mihomo.connections = mock_snapshot;
    p->api_ready = true;
    na_proxy_api_connections(&req, &res, app);
    CHECK(res.status == 403 && !snapshot_calls);
    req.api_token = app->api_token;
    p->api_ready = false;
    na_proxy_api_connections(&req, &res, app);
    CHECK(res.status == 409 && !snapshot_calls);
    p->api_ready = true;
    na_proxy_api_connections(&req, &res, app);
    CHECK(res.status == 200 && snapshot_calls == 2 && strstr(res.body, "cloudmusic.exe"));
    g_mihomo.connections = NULL;
    na_proxy_api_connections(&req, &res, app);
    CHECK(res.status == 503); free(res.body);
    p->api_ready = ready;
    app->api_token = token;
}

static void check_jobs(struct na_proxy* p)
{
    struct proxy_job j = {.deadline = GetTickCount64() + 30000};
    strcpy(j.url, "https://source.example/virtual");
    char err[200];
    hresp r;
    truncated = true;
    CHECK(!winhttp_call(&j, L"fake", 80, false, L"GET", L"/", NULL, NULL, 0, &r, err, sizeof err));
    CHECK(r.body == NULL);
    truncated = false;
    oversized = true;
    CHECK(!winhttp_call(&j, L"fake", 80, false, L"GET", L"/", NULL, NULL, 0, &r, err, sizeof err));
    CHECK(r.body == NULL);
    oversized = false;
    reads = 0;
    slow_read = true;
    CHECK(!winhttp_call(NULL, L"fake", 80, false, L"GET", L"/", NULL, NULL, 0, &r, err, sizeof err));
    CHECK(!r.body && reads == 1);
    slow_read = false;
    http_status = 403;
    CHECK(!change_mode(p, "global"));
    CHECK(!change_mode(p, "direct"));
    http_status = 200;
    reads = 0;
    block_read = CreateEventW(NULL, TRUE, FALSE, NULL);
    read_entered = CreateEventW(NULL, TRUE, FALSE, NULL);
    CHECK(block_read && read_entered);
    na_http_reply_t res = {0};
    job_start(p, j.url, NULL, NULL, &res);
    CHECK(res.status == 202 && p->job);
    CHECK(WaitForSingleObject(read_entered, 3000) == WAIT_OBJECT_0);
    free(res.body);
    job_poll(p);
    CHECK(p->job);
    char* status = status_json(p);
    CHECK(status);
    free(status);
    HANDLE worker = NULL;
    CHECK(DuplicateHandle(GetCurrentProcess(), p->job->thread, GetCurrentProcess(), &worker, 0, FALSE,
                          DUPLICATE_SAME_ACCESS));
    job_detach(p, "cancelled");
    CHECK(!p->job && !strcmp(p->job_error, "cancelled"));
    memset(&res, 0, sizeof res);
    job_start(p, j.url, NULL, NULL, &res);
    CHECK(res.status == 409 && !p->job);
    free(res.body);
    CHECK(SetEvent(block_read));
    CHECK(WaitForSingleObject(worker, 4000) == WAIT_OBJECT_0);
    CloseHandle(worker);
    CloseHandle(block_read);
    CloseHandle(read_entered);
    block_read = NULL;
    CHECK(!strcmp(p->sub_url, "https://other.example/path"));
    reads = 0;
    memset(&res, 0, sizeof res);
    job_start(p, j.url, NULL, NULL, &res);
    CHECK(res.status == 202 && p->job);
    CHECK(WaitForSingleObject(p->job->thread, 4000) == WAIT_OBJECT_0);
    job_poll(p);
    CHECK(!p->job && !p->job_error[0] && !strcmp(p->sub_url, j.url));
    free(res.body);
}

static void check_input(struct na_proxy* p)
{
    const char* invalid[] = {"", "{}", "{", "{\"enabled\":null}", "{\"enabled\":\"true\"}"};
    for (size_t i = 0; i < sizeof invalid / sizeof *invalid; ++i) {
        na_http_request_in_t req = {.host = "localhost", .content_type = "application/json",
                                     .body = invalid[i], .body_len = strlen(invalid[i])};
        na_http_reply_t res = {0};
        bool enabled = true;
        CHECK(!read_enabled(&req, &res, &enabled, NULL));
        CHECK(res.status == 400 && enabled);
        free(res.body);
    }
    na_http_request_in_t req = {.host = "localhost", .content_type = "application/json",
                                 .body = "{\"enabled\":true}", .body_len = 16};
    na_http_reply_t res = {0};
    na_proxy_api_tun(&req, &res, p->app);
    CHECK(res.status == 409 && !p->want_tun);
    free(res.body);
}

static char* read_generated(const char* path)
{
    size_t n = 0;
    char* data = NULL;
    CHECK(na_pf_file_read(path, PROXY_SUB_LIMIT, &data, &n) && n > 0);
    return data;
}

static size_t count_substrings(const char* str, const char* word)
{
    size_t count = 0;
    for (; (str = strstr(str, word)) != NULL; str += strlen(word)) ++count;
    return count;
}

static void tick_after(na_web_t* app, unsigned ms)
{
    tick_offset += ms;
    na_proxy_tick(app);
}

static void check_aggregation(struct na_proxy* p)
{
    na_web_t* app = p->app;
    app->links = (struct na_links*)(uintptr_t)1;
    starts = stops = provider_puts = 0;
    const char* enable = "{\"link_aggregation\":true,\"network_proxy\":true,\"mode\":\"rule\"}";
    na_http_request_in_t req = {.host = "localhost", .path = "/api/proxy/settings",
        .content_type = "application/json", .body = enable, .body_len = strlen(enable)};
    na_http_reply_t res = {0};
    na_proxy_api_settings(&req, &res, app);
    CHECK(res.status == 200 && p->link_aggregation && !p->running && !starts);
    free(res.body);
    p->want_system_proxy = true;
    tick_after(app, 15000);
    CHECK(!starts && !p->system_proxy_now);

    links_online = 3;
    ++generation;
    tick_after(app, 1);
    tick_after(app, 1000);
    tick_after(app, 1);
    CHECK(starts == 1 && !stops && p->api_ready && p->system_proxy_now);
    CHECK(provider_puts == 1);
    provider_puts = 0;
    char err[256] = {0};
    CHECK(na_proxy_on_main_nic_changed(app, err, sizeof err) && !stops);
    char* cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "use: [na-links]") && strstr(cfg, "strategy: round-robin"));
    CHECK(strstr(cfg, "DOMAIN,www.msftconnecttest.com,na-windows-direct\n"));
    CHECK(strstr(cfg, "name: na-windows-direct\n") && !strstr(cfg, "name: na-primary-direct\n"));
    CHECK(strstr(cfg, "dialer-proxy: dual-direct") && strstr(cfg, "name: delay-eth") && strstr(cfg, "name: delay-wifi"));
    CHECK(strstr(cfg, "DOMAIN,second.example,DIRECT") && strstr(cfg, "IP-CIDR,192.0.2.99/32,DIRECT"));
    CHECK(strstr(cfg, "IP-CIDR6,fe80::1/128,DIRECT") && strstr(cfg, "MATCH,dual-direct"));
    CHECK(!strstr(cfg, "connect.rom.miui.com"));
    free(cfg);
    /* Generate TUN and process routing offline, without starting a TUN. */
    struct na_proxy* preview = malloc(sizeof *preview);
    CHECK(preview);
    *preview = *p;
    preview->want_tun = true;
    preview->bypass_path[0] = '\0';
    preview->bypass.count = 1;
    strcpy(preview->bypass.items[0], "mock?.exe");
    cfg = build_config(preview, true, new_sub, err, sizeof err);
    CHECK(cfg && strstr(cfg, "tun:\n  enable: true") && strstr(cfg, "PROCESS-NAME-WILDCARD,mock?.exe,DIRECT"));
    CHECK(strstr(cfg, "device: ESNetauth-TUN") && strstr(cfg, "strict-route: false"));
    CHECK(strstr(cfg, "allow-lan: false\nbind-address: 127.0.0.1\nmode: rule"));
    CHECK(strstr(cfg, "external-controller: 127.0.0.1:9099"));
    CHECK(strstr(cfg, "proxies: [PASS, DIRECT, na-global]"));
    CHECK(strstr(cfg, "type: rematch\n    target-sub-rule: na-global-only"));
    CHECK(strstr(cfg, "na-global-only:\n    - MATCH,proxy-select\n    - MATCH,REJECT\n"));
    CHECK(!strstr(cfg, "na-hotspot") && !strstr(cfg, "SRC-IP-CIDR,127.0.0.3/32,"));
    const char* mode_rule = strstr(cfg, "NETWORK,tcp,na-mode");
    CHECK(mode_rule);
    CHECK(mode_rule < strstr(cfg, "PROCESS-NAME-WILDCARD,"));
    CHECK(!strcmp(mode_target(preview, "global"), "na-global"));
    CHECK(!strcmp(mode_target(preview, "direct"), "DIRECT"));
    CHECK(!strcmp(mode_target(preview, "rule"), "PASS"));
    free(cfg);
    preview->network_proxy = false;
    CHECK(!strcmp(mode_target(preview, "global"), "dual-direct"));
    strcpy(preview->mode, "global");
    cfg = build_config(preview, true, NULL, err, sizeof err);
    CHECK(cfg && strstr(cfg, "MATCH,dual-direct") && !strstr(cfg, "proxy-select"));
    CHECK(strstr(cfg, "mode: rule") && strstr(cfg, "proxies: [dual-direct, PASS, DIRECT]"));
    free(cfg);
    strcpy(preview->mode, "direct");
    cfg = build_config(preview, true, NULL, err, sizeof err);
    CHECK(cfg && strstr(cfg, "mode: rule") && strstr(cfg, "proxies: [DIRECT, PASS, dual-direct]"));
    free(cfg);
    free(preview);
    char* provider = read_generated(p->routes_path);
    CHECK(count_substrings(provider, "type: direct") == 6);
    CHECK(count_substrings(provider, "\"card-0\"") == 3);
    CHECK(count_substrings(provider, "\"无线 \\\"二\\\"\\\\B\"") == 1);
    CHECK(count_substrings(provider, "\"card-2\"") == 2);
    /* Ranked midpoints interleave a 3:1:2 schedule, with distinct names
     * so the file provider's name deduplication preserves the exact ratio. */
    const char* order[] = {"na-e-0-0", "na-o-2-0", "na-e-0-1", "na-w-1-0", "na-o-2-1", "na-e-0-2"};
    const char* current = provider;
    for (size_t i = 0; i < sizeof order / sizeof *order; ++i) {
        current = strstr(current, order[i]);
        CHECK(current);
    }
    free(provider);

    /* Multiple speed samples and link arrivals are combined into one provider update. */
    weights[0] = 10;
    ++generation;
    tick_after(app, 1);
    links_online = 105;
    ++generation;
    tick_after(app, 1);
    CHECK(!provider_puts);
    tick_after(app, 1000);
    CHECK(starts == 1 && !stops && provider_puts == 1 && p->system_proxy_now);
    provider = read_generated(p->routes_path);
    CHECK(count_substrings(provider, "type: direct") == 106 && strstr(provider, "\"card-104\""));
    free(provider);
    ++generation;
    tick_after(app, 1);
    tick_after(app, 1000);
    CHECK(provider_puts == 1);
    links_online = 1;
    ++generation;
    tick_after(app, 1);
    CHECK(provider_puts == 2 && !stops && starts == 1);
    provider = read_generated(p->routes_path);
    CHECK(count_substrings(provider, "type: direct") == 1 && strstr(provider, "\"card-0\""));
    CHECK(!strstr(provider, "无线"));

    links_online = 0;
    ++generation;
    tick_after(app, 1);
    CHECK(!p->running && !p->system_proxy_now && !p->prev_saved && !wcscmp(registry.server, L"user-choice"));
    CHECK(p->want_system_proxy && p->link_aggregation && p->network_proxy && stops == 1);
    tick_after(app, 15000);
    CHECK(starts == 1);
    links_online = 1;
    ++generation;
    fail_starts = 1;
    tick_after(app, 1);
    tick_after(app, 1000);
    CHECK(starts == 2 && !p->running && !p->system_proxy_now && !wcscmp(registry.server, L"user-choice"));
    http_status = 503;
    tick_after(app, 11000);
    CHECK(starts == 3 && !p->running && !p->system_proxy_now && !wcscmp(registry.server, L"user-choice"));
    http_status = 200;
    tick_after(app, 11000);
    tick_after(app, 1);
    CHECK(starts == 4 && p->api_ready && p->system_proxy_now);

    links_online = 2;
    ++generation;
    http_status = 503;
    tick_after(app, 1);
    tick_after(app, 1000);
    CHECK(!p->running && !p->system_proxy_now && !wcscmp(registry.server, L"user-choice"));
    verify_file(p->routes_path, provider);
    free(provider);
    http_status = 200;
    tick_after(app, 11000);
    tick_after(app, 1);
    CHECK(p->running && p->api_ready && p->system_proxy_now);
    links_online = 1;
    ++generation;
    fail_path = p->routes_path;
    registry.fail_restore = true;
    tick_after(app, 1);
    CHECK(p->pause_pending && p->running && !p->api_ready && p->prev_saved);
    registry.fail_restore = false;
    tick_after(app, 3100);
    CHECK(!p->running && !p->system_proxy_now && !wcscmp(registry.server, L"user-choice"));
    fail_path = NULL;
    CHECK(na_pf_file_delete(p->routes_path));

    /* In network-proxy-only mode follow the chosen interface, even if it
     * appears after a legacy same-type adapter, or is not Ethernet/Wi-Fi. */
    p->link_aggregation = false;
    tick_after(app, 11000);
    tick_after(app, 1);
    CHECK(p->running && p->api_ready && p->system_proxy_now);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "interface-name: \"Ethernet\"") && !strstr(cfg, "na-links"));
    free(cfg);
    primary_type = NA_IF_TYPE_ETHERNET;
    primary_name = "Ethernet 3";
    tick_after(app, 1100);
    tick_after(app, 1);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "interface-name: \"Ethernet 3\"") && strstr(cfg, "dialer-proxy: eth-direct"));
    free(cfg);
    primary_name = "WWAN";
    primary_type = 243;
    CHECK(na_proxy_on_main_nic_changed(app, err, sizeof err));
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "interface-name: \"WWAN\"") && strstr(cfg, "dialer-proxy: main-direct"));
    CHECK(strstr(cfg, "DOMAIN,www.msftconnecttest.com,main-direct\n"));
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,windowsupdate.com,main-direct\n"));
    free(cfg);
    CHECK(system_proxy_disable(p) && proxy_terminate(p));
    app->links = NULL;
}

static void post_proxy(na_web_t* app, const char* path, const char* body, unsigned expected)
{
    na_http_request_in_t req = {.host = "localhost", .path = path,
        .content_type = "application/json", .body = body, .body_len = strlen(body)};
    na_http_reply_t res = {0};
    if (!strcmp(path, "/api/proxy/settings")) na_proxy_api_settings(&req, &res, app);
    else if (!strcmp(path, "/api/proxy/tun")) na_proxy_api_tun(&req, &res, app);
    else na_proxy_api_delay(&req, &res, app);
    CHECK(res.status == expected);
    free(res.body);
}

static void check_pin_status(struct na_proxy* p, bool pin, bool waiting)
{
    char* status = status_json(p);
    CHECK(status && strstr(status, pin ? "\"pin_proxy\":true" : "\"pin_proxy\":false"));
    CHECK(strstr(status, waiting ? "\"waiting_for_primary\":true" : "\"waiting_for_primary\":false"));
    free(status);
}

static void check_pin_proxy(struct na_proxy* p)
{
    const char* settings = "/api/proxy/settings";
    const char* delay = "/api/proxy/delay";
    na_web_t* app = p->app;
    post_proxy(app, settings, "{\"network_proxy\":false}", 200);
    check_pin_status(p, false, false);
    post_proxy(app, settings, "{\"pin_proxy\":1}", 400);
    post_proxy(app, settings, "{\"pin_proxy\":null}", 400);
    post_proxy(app, settings, "{\"pin_proxy\":true}", 200);
    CHECK(!p->running && !proxy_core_needed(p));
    settings_load(p);
    check_pin_status(p, true, false);
    fail_path = p->settings_path;
    post_proxy(app, settings, "{\"pin_proxy\":false}", 500);
    fail_path = NULL;
    check_pin_status(p, true, false);

    /* Legacy two-interface preview has no links manager. It still binds the
     * requested card, preserves TUN and does not create per-card node sets. */
    char err[256] = {0};
    app->main_nic = NA_NIC_WIFI;
    char* cfg = na_proxy_build_config_for_test(p, true, true, true, "LAN", "WLAN", new_sub, err, sizeof err);
    CHECK(cfg && strstr(cfg, "dialer-proxy: na-primary-direct\n      interface-name: \"WLAN\""));
    CHECK(strstr(cfg, "DOMAIN,www.msftconnecttest.com,wifi-direct\n"));
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,windowsupdate.com,dual-direct\n"));
    CHECK(strstr(cfg, "device: ESNetauth-TUN") && !strstr(cfg, "sub-delay-"));
    free(cfg);
    app->main_nic = NA_NIC_ETHERNET;
    app->links = (struct na_links*)(uintptr_t)1;
    links_online = 3;
    ++generation;
    primary_type = NA_IF_TYPE_WIFI;
    primary_name = "无线 \"二\"\\B";
    post_proxy(app, settings, "{\"network_proxy\":true,\"link_aggregation\":true}", 200);
    tick_after(app, 1);
    CHECK(p->running && p->api_ready);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "name: na-primary-direct\n    type: direct\n    interface-name: \"无线 \\\"二\\\"\\\\B\""));
    CHECK(strstr(cfg, "dialer-proxy: na-primary-direct\n      interface-name: \"无线 \\\"二\\\"\\\\B\""));
    CHECK(count_substrings(cfg, "dialer-proxy:") == 1 && !strstr(cfg, "sub-delay-"));
    CHECK(strstr(cfg, "exclude-type: 'rematch|dns'") && strstr(cfg, "use: [sub]\n    empty-fallback: REJECT"));
    CHECK(count_substrings(cfg, PROXY_HEALTH_URL) == 1 && !strstr(cfg, "name: delay-"));
    CHECK(strstr(cfg, "MATCH,dual-direct") && strstr(cfg, "strategy: round-robin"));
    free(cfg);
    post_proxy(app, delay, "{\"group\":\"delay-eth\"}", 400);
    post_proxy(app, delay, "{\"group\":\"delay-wifi\"}", 400);
    post_proxy(app, delay, "{\"group\":\"dual-direct\"}", 400);
    CHECK(!p->job);
    post_proxy(app, delay, "{}", 202);
    CHECK(p->job && !p->job->strip_prefix && wcsstr(p->job->path, L"/group/proxy-auto/delay?"));
    CHECK(WaitForSingleObject(p->job->thread, 4000) == WAIT_OBJECT_0);
    job_poll(p);

    /* Weight changes update only the provider. Same type does not mean same card. */
    unsigned before = starts;
    weights[0] = 30;
    ++generation;
    tick_after(app, 1);
    tick_after(app, 1000);
    CHECK(starts == before);
    char* routes = read_generated(p->routes_path);
    CHECK(count_substrings(routes, "\"card-0\"") == 3 && count_substrings(routes, "\"card-2\"") == 2);
    free(routes);
    primary_name = "Wi-Fi 7";
    CHECK(na_proxy_on_main_nic_changed(app, err, sizeof err));
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "interface-name: \"Wi-Fi 7\"") && !strstr(cfg, "dialer-proxy: dual-direct"));
    free(cfg);
    CHECK(commit_provider(p, new_sub, "https://other.example/path", NULL, NULL, err, sizeof err));
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "dialer-proxy: na-primary-direct") && !strstr(cfg, "sub-delay-"));
    free(cfg);

    /* A non-aggregating primary can go offline and return without changing generation. */
    primary_name = NULL;
    tick_after(app, 1100);
    tick_after(app, 1);
    CHECK(p->running && p->api_ready);
    check_pin_status(p, true, true);
    cfg = read_generated(p->yaml_path);
    CHECK(!strstr(cfg, PROXY_NODES_FILE) && !strstr(cfg, "dialer-proxy:"));
    CHECK(strstr(cfg, "name: proxy-select\n    type: select\n    proxies: [REJECT]"));
    CHECK(strstr(cfg, "name: proxy-auto\n    type: select\n    proxies: [REJECT]"));
    CHECK(strstr(cfg, "DOMAIN,www.msftconnecttest.com,na-windows-direct\n"));
    CHECK(!strstr(cfg, "na-primary-direct") && !strstr(cfg, "#proxy-select"));
    CHECK(strstr(cfg, "MATCH,dual-direct") && strstr(cfg, "use: [na-links]"));
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,cn,dual-direct") && !strstr(cfg, "#proxy-select"));
    CHECK(strstr(cfg, "  nameserver: ['https://223.5.5.5/dns-query#esn=cn'"));
    free(cfg);
    post_proxy(app, delay, "{}", 409);
    primary_name = "Mobile";
    primary_type = 243;
    tick_after(app, 1100);
    tick_after(app, 1);
    check_pin_status(p, true, false);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "interface-name: \"Mobile\"") && strstr(cfg, "dialer-proxy: na-primary-direct"));
    free(cfg);

    /* Failed saves and failed restarts must leave both disk and core pinned. */
    fail_path = p->settings_path;
    post_proxy(app, settings, "{\"pin_proxy\":false}", 500);
    fail_path = NULL;
    check_pin_status(p, true, false);
    CHECK(p->running);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "dialer-proxy: na-primary-direct"));
    free(cfg);
    fail_starts = 1;
    post_proxy(app, settings, "{\"pin_proxy\":false}", 400);
    check_pin_status(p, true, false);
    CHECK(p->running);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "dialer-proxy: na-primary-direct"));
    free(cfg);
    cfg = read_generated(p->settings_path);
    CHECK(strstr(cfg, "\"pin_proxy\":true"));
    free(cfg);
    post_proxy(app, settings, "{\"pin_proxy\":false}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "dialer-proxy: dual-direct") && strstr(cfg, "sub-delay-eth") && !strstr(cfg, "exclude-type:"));
    free(cfg);

    tick_after(app, 1100);
    post_proxy(app, delay, "{}", 202);
    CHECK(p->job && wcsstr(p->job->path, L"/group/proxy-auto/delay?") &&
          wcsstr(p->job->path, L"https%3A%2F%2Fwww.gstatic.com") &&
          wcsstr(p->job->path, L"&expected=204&timeout=180000") &&
          p->job->deadline > GetTickCount64() + 180000);
    CHECK(WaitForSingleObject(p->job->thread, 4000) == WAIT_OBJECT_0);
    job_poll(p);
    post_proxy(app, delay, "{\"group\":\"delay-eth\"}", 202);
    CHECK(p->job && wcsstr(p->job->path, L"/group/delay-eth/delay?") && p->job->strip_prefix);
    CHECK(WaitForSingleObject(p->job->thread, 4000) == WAIT_OBJECT_0);
    job_poll(p);

    /* Network-proxy-only must not start on the legacy Ethernet fallback. */
    primary_name = NULL;
    post_proxy(app, settings, "{\"pin_proxy\":true,\"link_aggregation\":false}", 200);
    check_pin_status(p, true, true);
    CHECK(!p->running);
    primary_name = "Ethernet 3";
    primary_type = NA_IF_TYPE_ETHERNET;
    tick_after(app, 1100);
    tick_after(app, 1);
    CHECK(p->running && p->api_ready);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "interface-name: \"Ethernet 3\"") && !strstr(cfg, "sub-delay-"));
    free(cfg);
    post_proxy(app, settings, "{\"network_proxy\":false}", 200);
    check_pin_status(p, true, false);
    CHECK(na_pf_file_delete(p->routes_path));
    app->links = NULL;
}

static void check_cn_status(struct na_proxy* p, bool domain, bool ip, bool aggregate)
{
    char* raw = status_json(p);
    na_json_t* status = na_json_parse(raw, NULL, 0);
    CHECK(status);
    CHECK(na_json_bool(na_json_get(status, "cn_domain"), !domain) == domain);
    CHECK(na_json_bool(na_json_get(status, "cn_ip"), !ip) == ip);
    CHECK(na_json_bool(na_json_get(status, "cn_aggregate"), !aggregate) == aggregate);
    na_json_free(status);
    free(raw);
}

static void check_windows_status(struct na_proxy* p, bool direct, bool aggregate)
{
    char* raw = status_json(p);
    na_json_t* status = na_json_parse(raw, NULL, 0);
    CHECK(status);
    CHECK(na_json_bool(na_json_get(status, "windows_direct"), !direct) == direct);
    CHECK(na_json_bool(na_json_get(status, "windows_update_aggregate"), !aggregate) == aggregate);
    na_json_free(status);
    free(raw);
}

static void check_cn_settings(struct na_proxy* p)
{
    const char* settings = "/api/proxy/settings";
    na_web_t* app = p->app;
    check_cn_status(p, true, true, true);
    const char legacy[] = "{\"enabled\":false}";
    CHECK(mock_private(p->settings_path, legacy, sizeof legacy - 1));
    settings_load(p);
    check_cn_status(p, true, true, true);
    check_windows_status(p, true, true);
    post_proxy(app, settings, "{\"windows_direct\":1}", 400);
    post_proxy(app, settings, "{\"windows_direct\":null}", 400);
    post_proxy(app, settings, "{\"windows_update_aggregate\":\"false\"}", 400);
    post_proxy(app, settings, "{\"windows_direct\":false,\"windows_update_aggregate\":false}", 200);
    settings_load(p);
    check_windows_status(p, false, false);
    post_proxy(app, settings, "{\"windows_direct\":true}", 200);
    check_windows_status(p, true, false);
    post_proxy(app, settings, "{\"windows_update_aggregate\":true}", 200);
    post_proxy(app, settings, "{\"cn_domain\":1}", 400);
    post_proxy(app, settings, "{\"cn_ip\":null}", 400);
    post_proxy(app, settings, "{\"cn_aggregate\":\"false\"}", 400);
    post_proxy(app, settings, "{\"cn_domain\":false,\"cn_ip\":false,\"cn_aggregate\":false}", 200);
    settings_load(p);
    check_cn_status(p, false, false, false);
    post_proxy(app, settings, "{\"cn_domain\":true}", 200);
    check_cn_status(p, true, false, false);
    post_proxy(app, settings, "{\"cn_ip\":true,\"cn_aggregate\":true}", 200);
    CHECK(!p->running && !starts);
}

static void check_cn_routing(struct na_proxy* p)
{
    const char* settings = "/api/proxy/settings";
    na_web_t* app = p->app;
    char site[1100], ip[1100], err[256];
    join_path(site, sizeof site, p->dir, "GeoSite.dat");
    join_path(ip, sizeof ip, p->dir, "geoip.metadb");
    CHECK(na_pf_file_create(site, "fixture", 7));
    CHECK(na_pf_file_create(ip, "fixture", 7));
    strcpy(app->active.portal, "login.test.cn");
    post_proxy(app, settings, "{\"pin_proxy\":true}", 200);
    CHECK(na_pf_file_create(p->bypass_path, "example.exe", strlen("example.exe")));
    const char* custom = "DOMAIN,forced.cn,proxy-select\nDOMAIN,override.music.163.com,proxy-select\nDOMAIN,blocked.cn,REJECT\n"
                         "DOMAIN,dropped.cn,REJECT-DROP\nMATCH,proxy-auto\nDOMAIN,late.cn,REJECT\n";
    CHECK(mock_private(p->rules_path, custom, strlen(custom)));
    const char* sub = "rules:\n- DOMAIN,sub.cn,PROXY\n- MATCH,DIRECT\n";
    char* cfg = na_proxy_build_config_for_test(p, true, true, true, "LAN", "WLAN", sub, err, sizeof err);
    CHECK(cfg && strstr(cfg, "dialer-proxy: na-primary-direct") && strstr(cfg, "enhanced-mode: fake-ip"));
    const char* cursor = strstr(cfg, "\nrules:\n");
    const char* sequence[] = {
        "NETWORK,tcp,na-mode", "NETWORK,udp,na-mode",
        "DOMAIN,login.test.cn,DIRECT", "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve",
        "DOMAIN,blocked.cn,REJECT", "DOMAIN,dropped.cn,REJECT-DROP", "PROCESS-NAME,example.exe,DIRECT",
        "DOMAIN,forced.cn,proxy-select", "DOMAIN,override.music.163.com,proxy-select",
        "DOMAIN,www.msftconnecttest.com,eth-direct", "DOMAIN-SUFFIX,windowsupdate.com,dual-direct",
        "PROCESS-NAME,cloudmusic.exe,dual-direct", "DOMAIN-SUFFIX,music.163.com,dual-direct",
        "DOMAIN-SUFFIX,music.126.net,dual-direct", "DOMAIN-SUFFIX,cn,dual-direct",
        "DOMAIN-SUFFIX,xn--fiqs8s,dual-direct",
        "DOMAIN-SUFFIX,xn--55qx5d,dual-direct", "DOMAIN-SUFFIX,xn--io0a7i,dual-direct",
        "GEOSITE,CN,dual-direct", "GEOIP,CN,dual-direct\n", "MATCH,proxy-auto"
    };
    for (size_t i = 0; i < sizeof sequence / sizeof *sequence; ++i) {
        cursor = cursor ? strstr(cursor, sequence[i]) : NULL;
        if (!cursor) fprintf(stderr, "Expected rule in order: %s\n", sequence[i]);
        CHECK(cursor);
        cursor += strlen(sequence[i]);
    }
    CHECK(!strstr(cfg, "late.cn") && !strstr(cfg, "sub.cn"));
    CHECK(strstr(cfg, "geodata-mode: false") && strstr(cfg, "geo-auto-update: false"));
    CHECK(strstr(cfg, "geox-url:") && strstr(cfg, "mmdb: ''") && strstr(cfg, "geosite: ''"));
    CHECK(strstr(cfg, "nameserver-policy:") && strstr(cfg, "geosite:cn") && strstr(cfg, "+.cn"));
    CHECK(strstr(cfg, "'www.msftconnecttest.com': ['https://223.5.5.5/dns-query#esn=cn'"));
    CHECK(strstr(cfg, "'+.windowsupdate.com': ['https://223.5.5.5/dns-query#esn=cn'"));
    CHECK(strstr(cfg, "'+.music.126.net': ['https://223.5.5.5/dns-query#esn=cn'"));
    CHECK(!strstr(cfg, "DOMAIN-SUFFIX,163.com,") && !strstr(cfg, "DOMAIN-SUFFIX,126.net,"));
    CHECK(!strstr(cfg, "PROCESS-NAME-WILDCARD,cloud"));
    CHECK(strstr(cfg, "DOMAIN,dns.msftncsi.com,eth-direct\n"));
    CHECK(strstr(cfg, "DOMAIN,time.windows.com,eth-direct\n"));
    CHECK(strstr(cfg, "IP-CIDR,224.0.0.0/24,DIRECT,no-resolve"));
    CHECK(strstr(cfg, "IP-CIDR,239.255.255.250/32,DIRECT,no-resolve"));
    CHECK(strstr(cfg, "IP-CIDR,255.255.255.255/32,DIRECT,no-resolve"));
    CHECK(strstr(cfg, "(NETWORK,udp),(DST-PORT,3544),(PROCESS-NAME,svchost.exe)),eth-direct"));
    CHECK(strstr(cfg, "(NETWORK,udp),(DST-PORT,3544),(DOMAIN,win1910.ipv6.microsoft.com)),eth-direct"));
    CHECK(strstr(cfg, "(NETWORK,udp),(DST-PORT,123),(PROCESS-NAME,svchost.exe)),eth-direct"));
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,delivery.mp.microsoft.com,dual-direct\n"));
    CHECK(strstr(cfg, "DOMAIN,definitionupdates.microsoft.com,dual-direct\n"));
    CHECK(!strstr(cfg, "DOMAIN-SUFFIX,microsoft.com,") && !strstr(cfg, "PROCESS-NAME,svchost.exe,"));
    CHECK(!strstr(cfg, "PROCESS-NAME,ESNetauth") && !strstr(cfg, "DST-PORT,3544,"));
    CHECK(strstr(cfg, "default-nameserver: ['https://223.6.6.6/dns-query#esn=cn', 'https://120.53.53.53/dns-query#esn=cn']"));
    CHECK(strstr(cfg, "proxy-server-nameserver: ['https://223.5.5.5/dns-query#esn=cn'"));
    CHECK(strstr(cfg, "direct-nameserver: ['https://223.5.5.5/dns-query#esn=cn', 'https://1.12.12.12/dns-query#esn=cn', 'https://dns.alidns.com/dns-query#esn=cn']"));
    CHECK(!strstr(cfg,"skip-cert-verify") && !strstr(cfg,"  fallback:") && !strstr(cfg,"default-nameserver: [223."));
    CHECK(strstr(cfg, "  nameserver: ['https://1.1.1.1/dns-query#proxy-select'"));
    CHECK(count_substrings(cfg, "#proxy-select") == 2);
    free(cfg);
    CHECK(na_pf_file_delete(p->bypass_path));
    CHECK(mock_private(p->rules_path, "", 0));

    cfg = na_proxy_build_config_for_test(p, false, true, false, "LAN", NULL, sub, err, sizeof err);
    CHECK(cfg && strstr(cfg, "dns:\n  enable: true") && !strstr(cfg, "fake-ip"));
    CHECK(strstr(cfg, "PROCESS-NAME,cloudmusic.exe,DIRECT\n") && strstr(cfg, "DOMAIN-SUFFIX,music.163.com,DIRECT\n"));
    CHECK(strstr(cfg, "GEOSITE,CN,DIRECT") && strstr(cfg, "GEOIP,CN,DIRECT\n"));
    CHECK(strstr(strstr(cfg, "GEOIP,CN,DIRECT\n"), "DOMAIN,sub.cn,proxy-select"));
    free(cfg);
    cfg = na_proxy_build_config_for_test(p, true, false, false, "LAN", "WLAN", sub, err, sizeof err);
    CHECK(cfg && !strstr(cfg, "proxy-select") && strstr(cfg, "GEOIP,CN,dual-direct\n"));
    CHECK(strstr(cfg, "  nameserver: ['https://223.5.5.5/dns-query#esn=cn'") && !strstr(cfg, "#proxy-select"));
    free(cfg);

    /* Only the proxy provider is pinned. Rule changes restart the fake core,
     * mode changes reuse its selector. Failed writes or starts restore all flags. */
    app->links = (struct na_links*)(uintptr_t)1;
    primary_name = "Ethernet 3";
    primary_type = NA_IF_TYPE_ETHERNET;
    links_online = 3;
    ++generation;
    post_proxy(app, settings, "{\"network_proxy\":true,\"link_aggregation\":true}", 200);
    tick_after(app, 1);
    CHECK(p->running && p->api_ready && p->pin_proxy);
    unsigned before = starts;
    post_proxy(app, settings, "{\"mode\":\"global\"}", 200);
    post_proxy(app, settings, "{\"mode\":\"direct\"}", 200);
    post_proxy(app, settings, "{\"mode\":\"rule\"}", 200);
    CHECK(starts == before && !strcmp(p->mode, "rule"));
    fail_path = p->settings_path;
    post_proxy(app, settings, "{\"windows_direct\":false}", 500);
    check_windows_status(p, true, true);
    post_proxy(app, settings, "{\"cn_domain\":false,\"cn_ip\":false,\"cn_aggregate\":false}", 500);
    fail_path = NULL;
    CHECK(starts == before);
    check_cn_status(p, true, true, true);
    fail_starts = 1;
    post_proxy(app, settings, "{\"windows_update_aggregate\":false}", 400);
    CHECK(p->running);
    check_windows_status(p, true, true);
    fail_starts = 1;
    post_proxy(app, settings, "{\"cn_domain\":false,\"cn_ip\":false,\"cn_aggregate\":false}", 400);
    CHECK(p->running);
    check_cn_status(p, true, true, true);
    cfg = read_generated(p->settings_path);
    CHECK(strstr(cfg, "\"cn_domain\":true") && strstr(cfg, "\"cn_ip\":true") && strstr(cfg, "\"cn_aggregate\":true"));
    CHECK(strstr(cfg, "\"windows_direct\":true") && strstr(cfg, "\"windows_update_aggregate\":true"));
    free(cfg);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "GEOSITE,CN,dual-direct") && strstr(cfg, "GEOIP,CN,dual-direct\n"));
    CHECK(strstr(cfg, "name: na-windows-direct\n    type: select\n    use: [na-links]\n"
                      "    filter: '^na-[ewo]-0-0$'\n    empty-fallback: REJECT"));
    CHECK(strstr(cfg, "DOMAIN,www.msftconnecttest.com,na-windows-direct\n"));
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,windowsupdate.com,dual-direct\n"));
    CHECK(strstr(cfg, "dialer-proxy: na-primary-direct"));
    free(cfg);
    post_proxy(app, settings, "{\"windows_update_aggregate\":false}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,windowsupdate.com,na-windows-direct\n"));
    CHECK(strstr(cfg, "GEOSITE,CN,dual-direct") && strstr(cfg, "dialer-proxy: na-primary-direct"));
    free(cfg);
    post_proxy(app, settings, "{\"cn_aggregate\":false}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "GEOSITE,CN,DIRECT") && strstr(cfg, "GEOIP,CN,DIRECT\n"));
    CHECK(strstr(cfg, "PROCESS-NAME,cloudmusic.exe,DIRECT\n") && strstr(cfg,"DOMAIN-SUFFIX,music.126.net,DIRECT\n"));
    CHECK(strstr(cfg, "use: [na-links]") && strstr(cfg, "MATCH,dual-direct"));
    free(cfg);
    post_proxy(app, settings, "{\"cn_domain\":false}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(!strstr(cfg, "GEOSITE,CN") && !strstr(cfg, "geosite:cn") && !strstr(cfg, "DOMAIN-SUFFIX,cn,"));
    CHECK(!strstr(cfg,"music.163.com") && !strstr(cfg,"music.126.net") && !strstr(cfg,"cloudmusic.exe"));
    CHECK(strstr(cfg, "GEOIP,CN,DIRECT\n"));
    free(cfg);
    post_proxy(app, settings, "{\"cn_domain\":true,\"cn_ip\":false}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(strstr(cfg, "GEOSITE,CN,DIRECT") && !strstr(cfg, "GEOIP,CN"));
    free(cfg);

    /* A missing or empty database must not trigger a download, including
     * via custom rules, nested rules or subscription rules. */
    CHECK(na_pf_file_delete(site));
    custom = "GEOSITE,cn,proxy-auto\nOR,((GEOSITE,cn),(DOMAIN,any.test)),DIRECT\n";
    CHECK(mock_private(p->rules_path, custom, strlen(custom)));
    post_proxy(app, settings, "{\"cn_ip\":true}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(!strstr(cfg, "GEOSITE,") && !strstr(cfg, "geosite:cn") && strstr(cfg, "DOMAIN-SUFFIX,cn,DIRECT"));
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,music.163.com,DIRECT\n") && strstr(cfg,"'+.music.126.net'"));
    CHECK(strstr(cfg, "GEOIP,CN,DIRECT\n") && strstr(p->rules_warning, "GeoSite.dat"));
    free(cfg);
    CHECK(mock_private(ip, "", 0));
    sub = "rules:\n- GEOIP,CN,PROXY\n- IP-ASN,123,PROXY\n- GEOIP,LAN,DIRECT,no-resolve\n- MATCH,DIRECT\n";
    CHECK(mock_private(p->sub_path, sub, strlen(sub)));
    post_proxy(app, settings, "{\"cn_aggregate\":true}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(!strstr(cfg, "GEOIP,CN") && !strstr(cfg, "IP-ASN,") && strstr(cfg, "GEOIP,LAN,dual-direct,no-resolve"));
    CHECK(strstr(cfg, "DOMAIN-SUFFIX,cn,dual-direct") && strstr(cfg, "MATCH,dual-direct"));
    free(cfg);
    cfg = status_json(p);
    CHECK(cfg && strstr(cfg, "GeoSite.dat") && strstr(cfg, "geoip.metadb") && strstr(cfg, "ASN.mmdb"));
    free(cfg);
    CHECK(na_pf_file_delete(ip));
    CHECK(mock_private(p->rules_path, "", 0));
    CHECK(mock_private(p->sub_path, new_sub, strlen(new_sub)));
    post_proxy(app, settings, "{\"cn_domain\":false,\"cn_ip\":false}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(!strstr(cfg, "DOMAIN-SUFFIX,cn,") && !strstr(cfg, "'+.cn'") && strstr(cfg, "'+.windowsupdate.com'"));
    free(cfg);
    post_proxy(app, settings, "{\"windows_direct\":false}", 200);
    cfg = read_generated(p->yaml_path);
    CHECK(!strstr(cfg, "na-windows-direct") && !strstr(cfg, "nameserver-policy:"));
    CHECK(!strstr(cfg, "msftconnecttest.com") && !strstr(cfg, "windowsupdate.com") && !strstr(cfg, "3544"));
    CHECK(strstr(cfg, "MATCH,dual-direct") && !p->rules_warning[0]);
    free(cfg);
    before = starts;
    post_proxy(app, settings, "{\"windows_update_aggregate\":true}", 200);
    check_windows_status(p, false, true);
    CHECK(starts == before);
    post_proxy(app, settings, "{\"network_proxy\":false,\"link_aggregation\":false}", 200);
    CHECK(na_pf_file_delete(p->routes_path));
    app->links = NULL;
}

/* All observations, including elevation, IP Helper and the DLL, are synthetic. */
static long check_tun_status(struct na_proxy* p, const char* expected)
{
    const unsigned before = probe_calls;
    char* status = status_json(p);
    na_json_t* j = na_json_parse(status, NULL, 0);
    const char* state = body_string(j, "tun_health");
    long epoch = -1;
    CHECK(state && !strcmp(state, expected));
    CHECK(na_json_int(na_json_get(j, "tun_generation"), &epoch));
    bool live = !strcmp(expected, "healthy");
    CHECK(na_json_bool(na_json_get(j, "tun_now"), !live) == live);
    CHECK(probe_calls == before); /* UI polling never drives recovery. */
    na_json_free(j);
    free(status);
    return epoch;
}

static void sample_tun(na_web_t* app, enum na_tun_health sample, unsigned count)
{
    probe_result = sample;
    while (count--) tick_after(app, 2100);
}

static void check_tun_watchdog(struct na_proxy* p)
{
    const char* tun = "/api/proxy/tun";
    const char* settings = "/api/proxy/settings";
    na_web_t* app = p->app;
    app->links = (struct na_links*)(uintptr_t)1;
    primary_name = "Ethernet 3";
    links_online = 2;
    ++generation;
    post_proxy(app, settings, "{\"network_proxy\":true,\"pin_proxy\":false,\"link_aggregation\":true}", 200);
    sample_tun(app, NA_TUN_MISSING, 3);
    CHECK(!probe_calls && p->api_ready && check_tun_status(p, "off") == 0);
    post_proxy(app, tun, "{\"enabled\":true}", 200);
    long epoch = check_tun_status(p, "checking");
    CHECK(epoch > 0);
    unsigned before = starts;
    probe_stamp = 41;
    sample_tun(app, NA_TUN_OK, 1);
    CHECK(check_tun_status(p, "healthy") == epoch && probe_calls == 1);
    tick_after(app, 50);
    CHECK(probe_calls == 1);

    sample_tun(app, NA_TUN_MISSING, 2);
    check_tun_status(p, "degraded");
    sample_tun(app, NA_TUN_UNKNOWN, 5);
    check_tun_status(p, "unknown");
    sample_tun(app, NA_TUN_OFFLINE, 5);
    check_tun_status(p, "offline");
    sample_tun(app, NA_TUN_OK, 2);
    check_tun_status(p, "healthy");
    CHECK(starts == before);

    /* Driver reinstall may keep the same LUID and restore all route rows. */
    char notify[100];
    snprintf(notify, sizeof notify, "{\"enabled\":true,\"rebind\":%ld}", epoch);
    post_proxy(app, tun, "{\"enabled\":true,\"rebind\":true}", 400);
    post_proxy(app, tun, "{\"enabled\":false,\"rebind\":1}", 400);
    post_proxy(app, tun, notify, 200);
    check_tun_status(p, "degraded");
    sample_tun(app, NA_TUN_OFFLINE, 3);
    sample_tun(app, NA_TUN_OK, 2);
    post_proxy(app, tun, notify, 200);
    CHECK(starts == before);
    sample_tun(app, NA_TUN_OK, 1);
    ++before;
    CHECK(starts == before && p->want_tun && p->network_proxy && p->link_aggregation && !p->pin_proxy);
    check_tun_status(p, "recovering");
    sample_tun(app, NA_TUN_OK, 1);
    CHECK(check_tun_status(p, "healthy") != epoch);
    post_proxy(app, tun, notify, 200);
    sample_tun(app, NA_TUN_OK, 3);
    CHECK(starts == before);

    /* A stable new TUN identity also invalidates the old core's binding. */
    ++probe_stamp;
    sample_tun(app, NA_TUN_OK, 3);
    check_tun_status(p, "degraded");
    CHECK(starts == before); /* still cooling down */
    sample_tun(app, NA_TUN_OK, 4);
    ++before;
    CHECK(starts == before);
    sample_tun(app, NA_TUN_MISSING, 15);
    CHECK(starts == before);
    check_tun_status(p, "failed");
    sample_tun(app, NA_TUN_OK, 32); /* sustained recovery re-arms the budget */
    check_tun_status(p, "healthy");

    app->session_reinit_pending = true;
    sample_tun(app, NA_TUN_MISSING, 4);
    app->session_reinit_pending = false;
    app->shutdown_state = NA_SHUTDOWN_RUNNING;
    sample_tun(app, NA_TUN_MISSING, 4);
    app->shutdown_state = NA_SHUTDOWN_NONE;
    g_worker_busy = 1;
    sample_tun(app, NA_TUN_MISSING, 4);
    g_worker_busy = 0;
    links_busy = true;
    sample_tun(app, NA_TUN_MISSING, 4);
    links_busy = false;
    sample_tun(app, NA_TUN_MISSING, 2);
    CHECK(starts == before);
    char* saved = read_generated(p->settings_path);
    fail_starts = 1;
    sample_tun(app, NA_TUN_MISSING, 1);
    ++before;
    CHECK(starts == before && !p->running && p->want_tun && p->network_proxy && p->link_aggregation);
    check_tun_status(p, "failed");
    verify_file(p->settings_path, saved);
    free(saved);
    sample_tun(app, NA_TUN_OFFLINE, 15);
    links_online = 0;
    ++generation;
    sample_tun(app, NA_TUN_MISSING, 4);
    check_tun_status(p, "offline");
    CHECK(starts == before);
    links_online = 2;
    ++generation;
    sample_tun(app, NA_TUN_MISSING, 3);
    ++before;
    CHECK(starts == before);
    sample_tun(app, NA_TUN_OK, 32);
    check_tun_status(p, "healthy");

    /* A DLL exit during hotplug must not erase settings, bypass the budget
     * or start another instance while an apparently live TUN is present. */
    running = 0;
    sample_tun(app, NA_TUN_OK, 5);
    CHECK(!p->running && starts == before && p->network_proxy && p->want_tun);
    check_tun_status(p, "unknown");
    sample_tun(app, NA_TUN_MISSING, 3);
    ++before;
    CHECK(starts == before);
    sample_tun(app, NA_TUN_OK, 2);
    check_tun_status(p, "healthy");

    post_proxy(app, tun, "{\"enabled\":false}", 200);
    post_proxy(app, tun, notify, 200);
    before = starts;
    sample_tun(app, NA_TUN_MISSING, 10);
    CHECK(!p->want_tun && starts == before && check_tun_status(p, "off") == 0);
    post_proxy(app, settings, "{\"network_proxy\":false,\"link_aggregation\":false}", 200);
    CHECK(na_pf_file_delete(p->routes_path));
    app->links = NULL;
}

int main(void)
{
    test_tun_health_cases();
    char dir[128], path[160];
    snprintf(dir, sizeof dir, "proxy-regression-%lu-%llu", (unsigned long)GetCurrentProcessId(),
             (unsigned long long)GetTickCount64());
    CHECK(CreateDirectoryA(dir, NULL));
    snprintf(path, sizeof path, "%s\\config.json", dir);
    na_web_t* app = calloc(1, sizeof *app);
    CHECK(app);
    app->config_path = path;
    CHECK(na_proxy_init(app));
    struct na_proxy* p = app->proxy;
    CHECK(na_pf_file_create(p->rules_path, "", 0));
    /* Sentinel avoids loading any executable code, even if an actual DLL exists. */
    g_mihomo.mod = (HMODULE)(uintptr_t)1;
    g_mihomo.start = mock_start;
    g_mihomo.stop = mock_stop;
    g_mihomo.is_running = mock_running;
    g_mihomo.validate_provider = mock_validate;
    strcpy(p->mihomo_path, p->rules_path);
    check_input(p);
    check_cn_settings(p);
    check_rules(p);
    check_registry(p);
    check_recovery(p);
    check_connections(p);
    check_jobs(p);
    check_aggregation(p);
    check_pin_proxy(p);
    check_cn_routing(p);
    check_tun_watchdog(p);
    CHECK(na_pf_file_delete(p->sub_path));
    CHECK(na_pf_file_delete(p->nodes_path));
    CHECK(na_pf_file_delete(p->yaml_path));
    CHECK(na_pf_file_delete(p->settings_path));
    CHECK(na_pf_file_delete(p->rules_path));
    na_proxy_shutdown(p);
    free(app);
    CHECK(RemoveDirectoryA(dir));
    return 0;
}
