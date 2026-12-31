#include "p3_http_client.h"
#include "crypto/crypto.h"
#include "platform_if/platform.h"
#include "session/persist.h"
#include "stub_server.h"
#include "test.h"
#include "websrv.h"
#include "proxy.h"
#include "wifi.h"
#include "win32_internal.h"

#define LOCAL "127.0.0.1"
#define GET(path) "GET " path " HTTP/1.1\r\nHost: localhost\r\n\r\n"
#define FORCE_LOGOUT "/api/forceLogout"
#define TICKET "00112233445566778899AABBCCDDEEFF"
/* An enabled client with credentials; the boot connection is cleared per test. */
#define ONLINE_FIXTURE "{\"log_lv\":0,\"enabled\":true,\"username\":\"fixture-user\",\"password\":\"fixture-pass\"}"
#define TWO_ACCOUNTS \
    "{\"revision\":4,\"selected_account_id\":\"a\",\"extras\":{\"enabled\":null},\"accounts\":[" \
    "{\"id\":\"a\",\"username\":\"first\",\"password\":\"secret-a\"}," \
    "{\"id\":\"b\",\"username\":\"second\",\"password\":\"secret-b\",\"channel\":\"ios\"," \
    "\"province\":\"hunan\",\"time_windows\":[{\"start\":\"00:00\"}]}]}"

struct fake {
    na_http_server_t* cancel_during_term;
    uint64_t now;
    long code;
    unsigned rn;
    unsigned probes;
    unsigned bound_probes;
    unsigned terms;
    unsigned resolved_index;
    unsigned expected_term_index;
    long term_status;
    bool probe_timeout;
};

struct fixture {
    struct fake fake;
    na_transport_t transport;
    na_http_server_t* server;
    na_web_t* app;
    char config[128];
    uint16_t rn_port;
};

static uint64_t clock_ms(void* ctx)
{
    return ((struct fake*)ctx)->now;
}

static na_http_io_t fake_get(void* ctx, const na_url_t* url, uint32_t timeout, na_http_get_response_t* r)
{
    CHECK(strcmp(url->host, LOCAL) == 0 && timeout > 0);
    struct fake* f = ctx;
    ++f->probes;
    if (f->probe_timeout) return NA_HTTP_TIMEOUT;
    r->status = f->code;
    return r->status == 0 ? NA_HTTP_FAILED : NA_HTTP_RECEIVED;
}

static na_http_io_t fake_get_bound(void* ctx, const na_url_t* url, const char* source,
                                   unsigned index, uint32_t timeout, na_http_get_response_t* r)
{
    CHECK(source != NULL && strcmp(source, LOCAL) == 0 && index == 77);
    ++((struct fake*)ctx)->bound_probes;
    return fake_get(ctx, url, timeout, r);
}

static bool capture_rn(void* ctx, const char* host, uint16_t port, const char* source,
                       unsigned index, const void* data, size_t len, uint32_t timeout)
{
    CHECK(strcmp(host, LOCAL) == 0 && strcmp(source, LOCAL) == 0 && index == 77 && port == 9000 && timeout > 0);
    const unsigned char rn[] = {
        0x10,0,1,1,0,0x11,0x22,0x33,0x44,0x55,0x66,0x77,0x88,0x99,0xaa,0xbb,0xcc,0xdd,0xee,0xff
    };
    CHECK(len == sizeof(rn) && memcmp(data, rn, len) == 0);
    ++((struct fake*)ctx)->rn;
    return true;
}

static unsigned resolve_interface(void* ctx, const char* mac, const char* ipv4)
{
    CHECK(strcmp(mac, "aabbccddeeff") == 0 && strcmp(ipv4, "192.0.2.42") == 0);
    return ((struct fake*)ctx)->resolved_index;
}

static void start(struct fixture* f, const char* name, uint16_t upstream, const char* cfg)
{
    snprintf(f->config, sizeof(f->config), "p3-api-%s.json", name);
    if (cfg != NULL) CHECK(na_pf_file_replace(f->config, cfg, strlen(cfg)));
    f->server = na_http_server_open(0);
    CHECK(f->server != NULL);
    f->transport = na_default_transport;
    f->transport.ctx = &f->fake;
    if (upstream == 0) {
        f->transport.get = fake_get;
        f->transport.get_bound = fake_get_bound;
        f->transport.udp = capture_rn;
    }
    static const na_link_t links[] = {
        {.ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 77},
        {.ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3"}
    };
    const na_flow_t flow = {
        .transport = &f->transport, .clock = clock_ms, .clock_ctx = &f->fake,
        .link = &links[upstream != 0], .link_ctx = &f->fake, .resolve_interface = resolve_interface,
        .rn_host = LOCAL, .rn_port = f->rn_port ? f->rn_port : 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = upstream ? upstream : 80};
    f->app = calloc(1, sizeof(*f->app));
    CHECK(f->app != NULL && na_web_init(f->app, f->server, f->config, &flow, &probe));
}

static void close_fixture(struct fixture* f)
{
    na_http_server_close(f->server);
    free(f->app->saved_text);
    if (f->app->session_owner != NULL) CloseHandle(f->app->session_owner);
    free(f->app->session_path);
    free(f->app);
}

static void finish(struct fixture* f)
{
    close_fixture(f);
    remove(f->config);
}

static na_json_t* json(struct response* r)
{
    CHECK(strstr(r->wire, "\r\nContent-Type: application/json; charset=utf-8"));
    na_json_t* root = na_json_parse(r->body, NULL, 0);
    CHECK(root != NULL && na_json_is_object(root));
    return root;
}

static const char* string(const na_json_t* object, const char* key)
{
    const char* value = na_json_str(na_json_get(object, key));
    CHECK(value != NULL);
    return value;
}

static bool flag(const na_json_t* object, const char* key)
{
    const na_json_t* v = na_json_get(object, key);
    CHECK(na_json_is_bool(v));
    return na_json_bool(v, false);
}

static long number(const na_json_t* object, const char* key)
{
    long value;
    CHECK(na_json_int(na_json_get(object, key), &value));
    return value;
}

static void projection(struct response* r, long revision, bool first_password_set, const char* selected)
{
    CHECK(r->status == 200);
    na_json_t* root = json(r);
    CHECK(number(root, "api_version") == 2 && number(root, "revision") == revision);
    CHECK(strcmp(string(root, "selected_account_id"), selected) == 0);
    const na_json_t* cfg = na_json_get(root, "config");
    CHECK(!flag(cfg, "enabled") && flag(cfg, "auto_auth") && !flag(cfg, "web_external_acc"));
    CHECK(number(cfg, "log_lv") == 4 && number(cfg, "conn_timeout") == 7);
    CHECK(number(cfg, "op_timeout") == 10 && number(cfg, "web_port") == 8888);
    CHECK(strcmp(string(cfg, "log_dir"), "./") == 0);
    const na_json_t* list = na_json_get(cfg, "accounts");
    CHECK(na_json_is_array(list) && na_json_at(list, 2) == NULL);
    for (size_t i = 0; i < 2; ++i) {
        const na_json_t* a = na_json_at(list, i);
        CHECK(strcmp(string(a, "id"), i ? "b" : "a") == 0);
        CHECK(na_json_get(a, "channel") == NULL);
        CHECK(strcmp(string(a, "province"), "hunan") == 0);
        CHECK(strlen(string(a, "username")) > 0 && strlen(string(a, "portal")) > 0);
        CHECK(number(a, "portal_port") == 10001 && strcmp(string(a, "mscgip"), "") == 0);
        CHECK(na_json_get(a, "password") == NULL && flag(a, "password_set") == (i || first_password_set));
    }
    CHECK(strstr(r->body, "secret-a") == NULL && strstr(r->body, "secret-b") == NULL);
    na_json_free(root);
}

static void config_post(struct fixture* f, struct response* r)
{
    const char patch[] =
        "{\"revision\":4,\"account_id\":\"a\",\"set\":{\"enabled\":false},"
        "\"account_set\":{\"username\":\"updated\",\"channel\":\"DOS\"},"
        "\"password_action\":\"set\",\"password\":\"keep\"}";
    p3_post(f->server, "/api/v2/config", patch, r);
    projection(r, 5, true, "a");
    p3_post(f->server, "/api/v2/config", patch, r);
    CHECK(r->status == 409);
    const char invalid[] = "{\"revision\":5,\"account_id\":\"a\",\"account_set\":{\"province\":\"beijing\"},\"password_action\":\"keep\"}";
    p3_post(f->server, "/api/v2/config", invalid, r);
    CHECK(r->status == 422);
    const char invalid_gd[] = "{\"revision\":5,\"account_id\":\"a\",\"account_set\":{\"province\":\"guangdong\"},\"password_action\":\"keep\"}";
    p3_post(f->server, "/api/v2/config", invalid_gd, r);
    CHECK(r->status == 422);
    const char invalid_aa[] = "{\"revision\":5,\"account_id\":\"a\",\"set\":{\"auto_auth\":\"no\"},\"password_action\":\"keep\"}";
    p3_post(f->server, "/api/v2/config", invalid_aa, r);
    CHECK(r->status == 422);

    const char complete[] =
        "{\"api_version\":2,\"revision\":5,\"selected_account_id\":\"b\",\"config\":{"
        "\"enabled\":false,\"auto_auth\":true,\"web_external_acc\":false,\"log_dir\":\"./\",\"log_lv\":4,"
        "\"conn_timeout\":7,\"op_timeout\":10,\"web_port\":8888,\"accounts\":["
        "{\"id\":\"a\",\"username\":\"updated\",\"province\":\"hunan\",\"password\":\"keep\"},"
        "{\"id\":\"b\",\"username\":\"second\",\"channel\":{\"old\":true},\"province\":\"hunan\",\"password_set\":false}]}}";
    p3_post(f->server, "/api/v2/config", complete, r);
    projection(r, 6, true, "b");
    struct na_config disk;
    CHECK(na_config_load(f->config, &disk, NULL, 0) && disk.revision == 6 && disk.auto_auth);
    CHECK(strcmp(disk.accounts[0].password, "keep") == 0 && strcmp(disk.password, "secret-b") == 0);
    char* raw;
    size_t len;
    CHECK(na_pf_file_read(f->config, 4096, &raw, &len));
    na_json_t* persisted = na_json_parse(raw, NULL, 0);
    free(raw);
    CHECK(na_json_is_object(na_json_get(persisted, "extras")));
    CHECK(na_json_get(persisted, "channel") == NULL);
    CHECK(flag(persisted, "auto_auth"));
    const na_json_t* b = na_json_at(na_json_get(persisted, "accounts"), 1);
    CHECK(na_json_is_array(na_json_get(b, "time_windows")) && na_json_get(b, "channel") == NULL);
    na_json_free(persisted);
    p3_post(f->server, "/api/v2/config",
        "{\"revision\":6,\"account_id\":\"a\",\"set\":{},\"account_set\":{},\"password_action\":\"clear\"}", r);
    projection(r, 7, false, "b");
    CHECK(na_config_load(f->config, &disk, NULL, 0) && disk.accounts[0].password[0] == '\0');
    p3_post(f->server, "/api/v2/config",
        "{\"revision\":7,\"account_id\":\"a\",\"set\":{\"auto_auth\":false},\"account_set\":{},\"password_action\":\"keep\"}", r);
    CHECK(r->status == 200);
    na_json_t* aa_off = json(r);
    CHECK(!flag(na_json_get(aa_off, "config"), "auto_auth"));
    na_json_free(aa_off);
    CHECK(na_config_load(f->config, &disk, NULL, 0) && disk.revision == 8 && !disk.auto_auth);

    /* Full config POST omitting auto_auth (legacy client compatibility) preserves current auto_auth. */
    const char complete_omit_aa[] =
        "{\"api_version\":2,\"revision\":8,\"selected_account_id\":\"b\",\"config\":{"
        "\"enabled\":false,\"web_external_acc\":false,\"log_dir\":\"./\",\"log_lv\":4,"
        "\"conn_timeout\":7,\"op_timeout\":10,\"web_port\":8888,\"accounts\":["
        "{\"id\":\"a\",\"username\":\"updated\",\"province\":\"hunan\",\"password\":\"keep\"},"
        "{\"id\":\"b\",\"username\":\"second\",\"province\":\"hunan\"}]}}";
    p3_post(f->server, "/api/v2/config", complete_omit_aa, r);
    CHECK(r->status == 200);
    na_json_t* omit_res = json(r);
    CHECK(number(omit_res, "revision") == 9 && !flag(na_json_get(omit_res, "config"), "auto_auth"));
    na_json_free(omit_res);

    /* Full config POST with non-boolean auto_auth -> 422. */
    const char complete_bad_aa[] =
        "{\"api_version\":2,\"revision\":9,\"selected_account_id\":\"b\",\"config\":{"
        "\"enabled\":false,\"auto_auth\":\"false\",\"accounts\":["
        "{\"id\":\"a\",\"username\":\"updated\",\"province\":\"hunan\"},"
        "{\"id\":\"b\",\"username\":\"second\",\"province\":\"hunan\"}]}}";
    p3_post(f->server, "/api/v2/config", complete_bad_aa, r);
    CHECK(r->status == 422);

    /* Full config POST with unsupported province 'guangdong' -> 422. */
    const char complete_bad_prov[] =
        "{\"api_version\":2,\"revision\":9,\"selected_account_id\":\"b\",\"config\":{"
        "\"enabled\":false,\"auto_auth\":true,\"accounts\":["
        "{\"id\":\"a\",\"username\":\"updated\",\"province\":\"guangdong\"},"
        "{\"id\":\"b\",\"username\":\"second\",\"province\":\"hunan\"}]}}";
    p3_post(f->server, "/api/v2/config", complete_bad_prov, r);
    CHECK(r->status == 422);
}

static void config_corrupt(struct fixture* f, struct response* r)
{
    p3_exchange(f->server, GET("/api/v2/config"), r);
    CHECK(r->status == 422);
    p3_post(f->server, "/api/v2/config", "{}", r);
    CHECK(r->status == 422);
    p3_exchange(f->server, GET("/api/status/sys"), r);
    na_json_t* body = json(r);
    CHECK(flag(body, "config_corrupt"));
    na_json_free(body);
    char* untouched;
    size_t len;
    CHECK(na_pf_file_read(f->config, 128, &untouched, &len));
    CHECK(len == 1 && strcmp(untouched, "{") == 0);
    free(untouched);
    CHECK(na_pf_file_replace(f->config, TWO_ACCOUNTS, strlen(TWO_ACCOUNTS)));
    p3_exchange(f->server, GET("/api/v2/config"), r);
    projection(r, 4, true, "a");

    /* Corrupt disk config with unsupported province 'guangdong' records field error in config_error & log. */
    CreateDirectoryA("p3-corrupt-prov-log", NULL);
    remove("p3-corrupt-prov-log\\netauth.log");
    strcpy(f->app->active.log_dir, "p3-corrupt-prov-log");
    f->app->active.log_lv = NA_LOG_INFO;
    f->app->initial_config_reported = true;
    const char gd_cfg[] = "{\"province\":\"guangdong\",\"username\":\"u\",\"password\":\"p\"}";
    CHECK(na_pf_file_replace(f->config, gd_cfg, sizeof(gd_cfg) - 1));
    p3_exchange(f->server, GET("/api/v2/config"), r);
    CHECK(r->status == 422 && f->app->config_corrupt);
    CHECK(strstr(f->app->config_error, "province") != NULL);
    char* log_raw = NULL;
    size_t log_len = 0;
    CHECK(na_pf_file_read("p3-corrupt-prov-log\\netauth.log", 32768, &log_raw, &log_len));
    CHECK(strstr(log_raw, "配置无效，无法读取配置文件") != NULL && strstr(log_raw, "province") != NULL);
    free(log_raw);
    remove("p3-corrupt-prov-log\\netauth.log");
    RemoveDirectoryA("p3-corrupt-prov-log");
}

static void auth(struct fixture* f, struct response* r, bool online, const char* internet)
{
    p3_exchange(f->server, GET("/api/status/auth"), r);
    CHECK(r->status == 200);
    na_json_t* body = json(r);
    CHECK(flag(body, "status") == online && flag(body, "reachable") && !flag(body, "offline"));
    CHECK(!flag(body, "logout_attempted") && !flag(body, "logout_confirmed") && !flag(body, "logout_pending"));
    const na_json_t* network = na_json_get(body, "network");
    CHECK(flag(network, "configured") && flag(network, "service_reachable"));
    CHECK(flag(network, "stale") == !online && strcmp(string(network, "internet"), internet) == 0);
    na_json_free(body);
}

static void sys(struct fixture* f, struct response* r)
{
    p3_exchange(f->server, GET("/api/status/sys"), r);
    CHECK(r->status == 200);
    na_json_t* body = json(r);
    CHECK(strlen(string(body, "version")) != 0 && number(body, "uptime_ms") == 99);
    CHECK(number(body, "log_level") == 4 && strcmp(string(body, "log_dir"), "./") == 0);
    CHECK(strcmp(string(body, "config_file"), f->config) == 0);
    CHECK(!flag(body, "program_enabled") && flag(body, "configured") && !flag(body, "config_corrupt"));
    CHECK(!flag(body, "restart_pending") && number(body, "account_count") == 2 && number(body, "thread_count") == 1);
    CHECK(strcmp(string(body, "portal_live"), "175.12.104.1") == 0 && number(body, "portal_live_port") == 10001);
    CHECK(strcmp(string(body, "portal_source"), "config") == 0);
    CHECK(!flag(body, "force_auth_pending") && !flag(body, "force_auth_flag") && !flag(body, "manual_offline"));
    na_json_free(body);
}

static void logs(struct fixture* f, struct response* r)
{
    const char line[] = "p3 log fixture\n";
    CHECK(na_pf_log_append("p3-logs", "", 0, 0));
    CHECK(na_pf_file_replace("p3-logs/netauth.log", line, sizeof(line) - 1));
    CHECK(na_pf_file_replace("p3-logs/netauth.log.1", "archive", 7));
    p3_exchange(f->server, GET("/api/logs"), r);
    CHECK(r->status == 200);
    na_json_t* body = json(r);
    CHECK(strcmp(string(body, "dir"), "p3-logs") == 0 && strcmp(string(body, "current"), "netauth.log") == 0);
    const na_json_t* files = na_json_get(body, "files");
    CHECK(na_json_is_array(files) && na_json_at(files, 2) == NULL);
    for (size_t i = 0; i < 2; ++i) {
        const na_json_t* file = na_json_at(files, i);
        CHECK(strcmp(string(file, "name"), i ? "netauth.log.1" : "netauth.log") == 0);
        CHECK(number(file, "size") == (i ? 7 : (long)sizeof(line) - 1));
        CHECK(number(file, "mtime") > 0 && flag(file, "current") == (i == 0));
    }
    na_json_free(body);
    p3_exchange(f->server, GET("/api/logs?file=netauth%2elog"), r);
    CHECK(r->status == 200 && r->body_len == sizeof(line) - 1 && strcmp(r->body, line) == 0);
    p3_exchange(f->server, GET("/api/logs?file=%2e%2e%2fp3-api-logs.json"), r);
    CHECK(r->status == 404);
    remove("p3-logs/netauth.log");
    remove("p3-logs/netauth.log.1");
}

static void post_empty(struct fixture* f, const char* path, const char* body, struct response* r)
{
    p3_post(f->server, path, body, r);
    CHECK(r->status == 204 && r->body_len == 0);
}

static na_http_io_t fake_ticket_failure(void* ctx, const na_http_request_t* q, na_http_response_t* r)
{
    (void)ctx;
    (void)r;
    CHECK(strncmp(q->target, "/ticket.cgi?", sizeof("/ticket.cgi?") - 1) == 0);
    CHECK(q->source_ipv4 != NULL && strcmp(q->source_ipv4, LOCAL) == 0 && q->interface_index == 77);
    return NA_HTTP_FAILED;
}

static void online(struct fixture* f, struct response* r)
{
    f->transport.post = fake_ticket_failure;
    /* Drop the connection queued at startup so the API command is the one tested. */
    f->app->engine.pending = NA_COMMAND_NONE;
    const int cases[] = {204, 302, 503};
    for (size_t i = 0; i < sizeof(cases) / sizeof(*cases); ++i) {
        f->fake.code = cases[i] == 503 ? 0 : cases[i];
        post_empty(f, "/api/connect", "{}", r);
        na_web_tick(f->app);
        p3_exchange(f->server, GET("/api/status/online"), r);
        CHECK(r->status == cases[i] && r->body_len == 0);
        CHECK(strstr(r->wire, "\r\nLocation:") == NULL);
    }
    CHECK(f->fake.bound_probes == 3);

    na_engine_t* e = &f->app->engine;
    e->status = NA_ENGINE_ONLINE;
    e->keep_due_ms = 2u * NA_STATE_INTERVAL_MS;
    e->state_due_ms = UINT64_MAX;
    f->fake.code = 204;
    na_web_tick(f->app);
    f->fake.now = NA_STATE_INTERVAL_MS;
    na_web_tick(f->app);
    CHECK(f->fake.bound_probes == 4);
    p3_exchange(f->server, GET("/api/status/online"), r);
    CHECK(r->status == 204 && r->body_len == 0);
}

static void commands(struct fixture* f, struct response* r)
{
    f->app->engine.pending = NA_COMMAND_NONE;
    f->fake.code = 204;
    post_empty(f, "/api/connect", "{}", r);
    CHECK(f->app->engine.pending == NA_COMMAND_CONNECT);
    na_web_tick(f->app);
    CHECK(f->app->engine.status == NA_ENGINE_OPEN);
    post_empty(f, "/api/restartAuth", "{}", r);
    CHECK(f->app->engine.pending == NA_COMMAND_REAUTH);
    na_web_tick(f->app);
    post_empty(f, "/api/disconnect", "{}", r);
    CHECK(f->app->engine.pending == NA_COMMAND_DISCONNECT);
    na_web_tick(f->app);
    p3_exchange(f->server, GET("/api/status/auth"), r);
    na_json_t* body = json(r);
    CHECK(flag(body, "offline") && !flag(body, "status"));
    na_json_free(body);
}

static na_http_io_t fake_term(void* ctx, const na_http_request_t* q, na_http_response_t* r)
{
    struct fake* f = ctx;
    CHECK(strcmp(q->host, LOCAL) == 0 && q->port == 1234 && strcmp(q->target, "/term") == 0);
    CHECK(q->source_ipv4 != NULL && strcmp(q->source_ipv4, "192.0.2.42") == 0);
    CHECK(q->interface_index == (f->expected_term_index ? f->expected_term_index : 42));
    char* xml = na_hunan_decrypt_hex(q->body, NULL);
    CHECK(xml != NULL && strstr(xml, TICKET) != NULL);
    free(xml);
    ++f->terms;
    if (f->cancel_during_term) {
        struct response cancel;
        p3_post(f->cancel_during_term, "/api/shutdown", "{\"cancel\":true}", &cancel);
        CHECK(cancel.status == 202);
        f->cancel_during_term = NULL;
    }
    r->status = f->term_status;
    r->error_code_valid = r->status == 200;
    r->error_code = 0;
    return NA_HTTP_RECEIVED;
}

static void force_logout(void)
{
    struct fixture f = {0};
    struct response r;
    const char* store = "p3-api-force_logout/session.json";
    const char* cfg = "{\"revision\":4,\"log_lv\":0,\"username\":\"private-user\",\"password\":\"private-pass\","
                      "\"portal\":\"" LOCAL "\",\"portal_port\":1234}";
    CHECK(CreateDirectoryW(L"p3-api-force_logout", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store));
    start(&f, "force_logout/config", 0, cfg);
    CHECK(f.app->session_owner != NULL);
    wchar_t* wide_config = na_win32_wide(f.config);
    CHECK(wide_config != NULL);
    char* second_path;
    CHECK(na_win32_open_session_store(wide_config, &second_path) == NULL && second_path == NULL);
    free(wide_config);
    f.transport.post = fake_term;
    f.fake.term_status = 400;
    const na_session_t session = {
        .ticket = TICKET, .link = {.ipv4 = "192.0.2.42", .mac = "aabbccddeeff", .interface_index = 42},
        .portal_base = {.host = LOCAL, .port = 1234, .target = "/"},
        .term = {.host = LOCAL, .port = 1234, .target = "/term"},
        .state = {.host = LOCAL, .port = 1234, .target = "/state"},
        .keep = {.host = LOCAL, .port = 1234, .target = "/keep"}
    };
    f.app->engine.session = session;
    CHECK(na_session_store_write(store, &session, &f.app->active));
    post_empty(&f, "/api/disconnect", "{}", &r);
    na_web_tick(f.app);
    CHECK(f.fake.terms == 2);
    char* raw;
    size_t len;
    CHECK(na_pf_file_read(store, 32768, &raw, &len));
    CHECK(strstr(raw, TICKET) != NULL && strstr(raw, "private-user") == NULL &&
          strstr(raw, "private-pass") == NULL);
    free(raw);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202 && f.fake.terms == 2);
    na_json_t* body = json(&r);
    CHECK(flag(body, "queued"));
    na_json_free(body);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 409 && f.fake.terms == 2);
    na_web_tick(f.app);
    CHECK(f.fake.terms == 3);
    ++f.fake.now;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 3);
    f.fake.now = 1000;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 4);
    f.fake.now = 3000;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 5);
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    body = json(&r);
    CHECK(!flag(body, "force_logout_pending") && !flag(body, "force_logout_ok") &&
          flag(body, "logout_pending"));
    na_json_free(body);

    close_fixture(&f);
    f.fake.now = 0;
    f.fake.resolved_index = 84;
    f.fake.expected_term_index = 84;
    start(&f, "force_logout/config", 0, NULL);
    f.transport.post = fake_term;
    CHECK(f.fake.terms == 5);
    na_web_tick(f.app);
    CHECK(f.fake.terms == 6);
    f.fake.now = 999;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 6);
    f.fake.term_status = 200;
    f.fake.now = 1000;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 7 && !na_pf_file_read(store, 32768, &raw, &len));

    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 409 && f.fake.terms == 7);
    body = json(&r);
    CHECK(strcmp(string(body, "error"), "request_refused") == 0);
    CHECK(strcmp(string(body, "message"), "没有可注销的会话") == 0);
    na_json_free(body);
    f.app->engine.session = session;
    f.app->engine.status = NA_ENGINE_ONLINE;
    p3_exchange(f.server, "POST " FORCE_LOGOUT " HTTP/1.1\r\nHost: localhost\r\n"
                         "Origin: http://evil.example\r\nContent-Type: application/json\r\n"
                         "Content-Length: 2\r\n\r\n{}", &r);
    CHECK(r.status == 403 && f.fake.terms == 7);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202 && f.fake.terms == 7);
    f.fake.expected_term_index = 42;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 8);
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    body = json(&r);
    CHECK(flag(body, "force_logout_ok") && !flag(body, "force_logout_pending"));
    na_json_free(body);
    CHECK(f.app->manual_offline && f.app->engine.status == NA_ENGINE_IDLE &&
          f.app->engine.session.ticket[0] == '\0');

    /* Exhausting startup retries (at most 2 attempts) keeps the ticket available without forcing MANUAL. */
    f.app->engine.session = session;
    CHECK(na_session_store_write(store, &session, &f.app->active));
    f.fake.term_status = 400;
    post_empty(&f, "/api/disconnect", "{}", &r);
    na_web_tick(f.app);
    CHECK(f.fake.terms == 10);
    close_fixture(&f);
    f.fake.now = 0;
    f.fake.expected_term_index = 84;
    start(&f, "force_logout/config", 0, NULL);
    f.transport.post = fake_term;
    na_web_tick(f.app);
    f.fake.now += 1000;
    na_web_tick(f.app);
    f.fake.now += 2000;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 12 && !f.app->cleanup_pending && f.app->engine.session.ticket[0] == '\0');
    CHECK(f.app->engine.status == NA_ENGINE_IDLE);
    CHECK(na_pf_file_read(store, 32768, &raw, &len));
    free(raw);
    f.fake.term_status = 200;
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202 && f.fake.terms == 12);
    na_web_tick(f.app);
    CHECK(f.fake.terms == 13 && !na_pf_file_read(store, 32768, &raw, &len));
    finish(&f);
    CHECK(RemoveDirectoryW(L"p3-api-force_logout"));
}

static void stale_session(void)
{
    struct fixture f = {0};
    struct response r;
    const char* store = "p3-api-stale_session/session.json";
    CHECK(CreateDirectoryW(L"p3-api-stale_session", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store));
    start(&f, "stale_session/config", 0,
          "{\"log_lv\":0,\"portal\":\"" LOCAL "\",\"portal_port\":1234,\"username\":\"fixture\"}");
    const na_session_t session = {
        .ticket = TICKET, .link = {.ipv4 = "192.0.2.42", .mac = "aabbccddeeff", .interface_index = 42},
        .portal_base = {.host = LOCAL, .port = 1234, .target = "/"},
        .term = {.host = LOCAL, .port = 1234, .target = "/term"},
        .state = {.host = LOCAL, .port = 1234, .target = "/state"}
    };
    CHECK(na_session_store_write(f.app->session_path, &session, &f.app->active));
    f.app->cleanup_pending = true;
    f.transport.post = fake_term;
    f.fake.term_status = 200;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 0 && !f.app->cleanup_pending && f.app->engine.restore_skip_reported);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 409 && f.fake.terms == 0 && !f.app->force_logout_pending && !f.app->force_logout_ok);
    char* raw;
    size_t len;
    CHECK(na_pf_file_read(f.app->session_path, 32768, &raw, &len));
    free(raw);

    /* A record at least 30 minutes old is discarded locally by cleanup without any portal request. */
    CHECK(na_session_store_write(f.app->session_path, &session, &f.app->active));
    CHECK(na_pf_file_read(f.app->session_path, 32768, &raw, &len));
    char* saved_at = strstr(raw, "\"saved_at\":");
    CHECK(saved_at != NULL);
    saved_at += strlen("\"saved_at\":");
    strcpy(saved_at, "1}\n");
    CHECK(na_pf_file_replace_private(f.app->session_path, raw, strlen(raw)));
    free(raw);
    f.fake.resolved_index = f.fake.expected_term_index = 84;
    f.app->cleanup_pending = true;
    na_web_tick(f.app);
    CHECK(f.fake.terms == 0 && !f.app->cleanup_pending &&
          !na_pf_file_read(f.app->session_path, 32768, &raw, &len));

    /* A restorable record whose file delete is blocked still reports force_logout_store_delete_failed. */
    CHECK(na_session_store_write(f.app->session_path, &session, &f.app->active));
    const wchar_t* stored_path = L"p3-api-stale_session/session.json";
    HANDLE block_delete = CreateFileW(stored_path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    CHECK(block_delete != INVALID_HANDLE_VALUE);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202);
    na_web_tick(f.app);
    CHECK(f.fake.terms == 1);
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    na_json_t* body = json(&r);
    CHECK(flag(body, "logout_confirmed") && flag(body, "force_logout_store_delete_failed") &&
          !flag(body, "force_logout_pending") && !flag(body, "force_logout_ok"));
    na_json_free(body);
    CHECK(CloseHandle(block_delete));
    CHECK(na_pf_file_delete(f.app->session_path));
    finish(&f);
    CHECK(RemoveDirectoryW(L"p3-api-stale_session"));
}

#ifdef NA_TEST_FILE_READ_WRAP
static const char* edit_during_read;
static const char edit_text[] =
    "{\"revision\":5,\"client_id\":\"fixture-client\",\"username\":\"edited-outside-web\",\"log_lv\":0}";

bool __real_na_pf_file_read(const char* path, size_t limit, char** out, size_t* out_len);

bool __wrap_na_pf_file_read(const char* path, size_t limit, char** out, size_t* out_len)
{
    const bool ok = __real_na_pf_file_read(path, limit, out, out_len);
    if (ok && edit_during_read != NULL && strcmp(path, edit_during_read) == 0) {
        edit_during_read = NULL;
        CHECK(na_pf_file_replace(path, edit_text, sizeof(edit_text) - 1));
    }
    return ok;
}
#endif

static void config_snapshot(struct fixture* f, struct response* r)
{
    /* The same load that supplies the save base must persist the missing client ID. */
    CHECK(na_pf_file_replace(f->config, TWO_ACCOUNTS, strlen(TWO_ACCOUNTS)));
    p3_post(f->server, "/api/v2/config",
            "{\"revision\":4,\"account_id\":\"a\",\"password_action\":\"keep\"}", r);
    CHECK(r->status == 200);
    projection(r, 5, true, "a");
#ifdef NA_TEST_FILE_READ_WRAP
    edit_during_read = f->config;
    p3_post(f->server, "/api/v2/config",
            "{\"revision\":5,\"account_id\":\"a\",\"password_action\":\"keep\",\"set\":{\"log_lv\":1}}", r);
    CHECK(r->status == 409 && edit_during_read == NULL);
    char* disk;
    size_t len;
    CHECK(na_pf_file_read(f->config, 32768, &disk, &len));
    CHECK(len == sizeof(edit_text) - 1 && memcmp(disk, edit_text, len) == 0);
    free(disk);
#endif
}

/* Cross-site requests must not reach the local API. */
static void origin_guard(struct fixture* f, struct response* r)
{
    p3_exchange(f->server, "GET /api/status/sys HTTP/1.1\r\nHost: evil.example\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "GET /api/status/sys HTTP/1.1\r\nHost: localhost\r\n"
                           "Origin: http://evil.example\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "POST /api/connect HTTP/1.1\r\nHost: localhost\r\n"
                           "Origin: http://evil.example\r\nContent-Type: application/json\r\n"
                           "Content-Length: 2\r\n\r\n{}", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "POST /api/connect HTTP/1.1\r\nHost: localhost\r\n"
                           "Content-Type: text/plain\r\nContent-Length: 2\r\n\r\n{}", r);
    CHECK(r->status == 403);
    /* The page served from the request authority stays allowed. */
    p3_exchange(f->server, "POST /api/connect HTTP/1.1\r\nHost: localhost\r\n"
                           "Origin: http://localhost\r\nContent-Type: application/json\r\n"
                           "Content-Length: 2\r\n\r\n{}", r);
    CHECK(r->status == 204 || r->status == 409);
    /* A malformed header value is rejected by the parser. */
    p3_exchange(f->server, "GET /api/status/sys HTTP/1.1\r\nHost: localhost\r\nX-Junk: a\nb\r\n\r\n", r);
    CHECK(r->status == 400);
}


static void header_policy(struct fixture* f, struct response* r)
{
    const char* const bad[] = {
        "GET /api/status/sys HTTP/1.1\r\n\r\n",
        "GET /api/status/sys HTTP/1.1\r\nHost: localhost\r\nHOST: localhost\r\n\r\n",
        "GET /api/status/sys HTTP/1.1\r\nHost: localhost\r\nOrigin: http://localhost\r\norigin: http://localhost\r\n\r\n",
        "GET /api/status/sys HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\ncontent-type: application/json\r\n\r\n"
    };
    for (size_t i = 0; i < sizeof(bad) / sizeof(*bad); ++i) {
        p3_exchange(f->server, bad[i], r);
        CHECK(r->status == 400);
    }
}

static void request_policy(struct fixture* f, struct response* r)
{
    p3_exchange(f->server, "GET /api/status/sys HTTP/1.1\r\nHost: localhost \t \t\r\n"
                           "Origin: http://localhost \t \t\r\n\r\n", r);
    CHECK(r->status == 200);
    p3_exchange(f->server, "GET /api/status/sys HTTP/1.1\r\nHost: localhost:8888\r\n"
                           "Origin: http://localhost:8889\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "POST /api/applyConfigs HTTP/1.1\r\nHost: localhost\r\n"
                           "Content-Type: APPLICATION/JSON; charset=\"utf-8\" \t \r\n"
                           "Content-Length: 2\r\n\r\n{}", r);
    CHECK(r->status == 400);
    p3_exchange(f->server, "POST /api/applyConfigs HTTP/1.1\r\nHost: localhost\r\n"
                           "Content-Type: application/jsonx\r\nContent-Length: 2\r\n\r\n{}", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "POST /api/applyConfigs HTTP/1.1\r\nHost: localhost\r\n"
                           "Content-Type: application/json;\r\nContent-Length: 2\r\n\r\n{}", r);
    CHECK(r->status == 403);
    p3_post(f->server, "/api/v2/config", "", r);
    CHECK(r->status == 400);
    const na_http_request_in_t empty[] = {{0}, {.body = ""}, {.body_len = 1}};
    for (size_t i = 0; i < sizeof(empty) / sizeof(*empty); ++i) CHECK(na_web_parse_body(&empty[i]) == NULL);
}

static void external_guard(struct fixture* f, struct response* r)
{
    f->app->active.web_external_acc = true;
    p3_exchange(f->server, "GET /api/status/sys HTTP/1.1\r\nHost: external.example\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "GET /api/status/sys HTTP/1.1\r\nHost: localhost\r\n"
                           "Origin: http://external.example\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "GET / HTTP/1.1\r\nHost: external.example\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "GET / HTTP/1.1\r\nHost: localhost\r\n"
                           "Origin: http://external.example\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, "GET /api/unknown HTTP/1.1\r\nHost: external.example\r\n\r\n", r);
    CHECK(r->status == 403);
    p3_exchange(f->server, GET("/api/status/sys"), r);
    CHECK(r->status == 200);
    p3_exchange(f->server, GET("/"), r);
    CHECK(r->status == 404);
    p3_exchange(f->server, GET("/api/unknown"), r);
    CHECK(r->status == 404);
    na_json_t* err = json(r);
    CHECK(strcmp(string(err, "error"), "not_found") == 0);
    na_json_free(err);
}

/* A disabled client must refuse manual authentication instead of starting a session. */
static void disabled_command(struct fixture* f, struct response* r)
{
    p3_post(f->server, "/api/connect", "{}", r);
    CHECK(r->status == 409);
    CHECK(strstr(r->body, "认证已停用") != NULL && strstr(r->body, "request_refused") != NULL);
    CHECK(f->app->engine.pending == NA_COMMAND_NONE);
    p3_post(f->server, "/api/restartAuth", "{}", r);
    CHECK(r->status == 409 && f->app->engine.pending == NA_COMMAND_NONE);
    post_empty(f, "/api/disconnect", "{}", r);
}

static void note_port(void* ctx, uint16_t port)
{
    *(uint16_t*)ctx = port;
}

static void port_only(struct fixture* f, struct response* r)
{
    na_http_server_t* spare = na_http_server_open(0);
    CHECK(spare != NULL);
    const uint16_t port = na_http_server_port(spare);
    const uint16_t old_port = na_http_server_port(f->server);
    uint16_t notified = 0;
    na_http_server_on_port_changed(f->server, note_port, &notified);
    f->app->engine.pending = NA_COMMAND_NONE;
    f->app->engine.status = NA_ENGINE_ONLINE;
    f->app->engine.keep_due_ms = 100000;
    f->app->engine.state_due_ms = 100000;
    strcpy(f->app->engine.session.ticket, TICKET);
    f->transport.post = fake_term;
    char patch[256];
    snprintf(patch, sizeof(patch),
             "{\"revision\":4,\"account_id\":\"a\",\"set\":{\"web_port\":%u},"
             "\"account_set\":{},\"password_action\":\"keep\"}", (unsigned)port);
    p3_post(f->server, "/api/v2/config", patch, r);
    CHECK(r->status == 200 && f->app->saved.web_port == port);
    na_http_server_close(spare);
    post_empty(f, "/api/applyConfigs", "{\"apply\":true}", r);
    CHECK(!notified && na_http_server_port(f->server) == old_port);
    na_web_tick(f->app);
    CHECK(notified == port && na_http_server_port(f->server) == port);
    CHECK(f->app->active.web_port == port && f->app->active.revision == 5);
    CHECK(!f->app->apply_pending && f->app->engine.status == NA_ENGINE_ONLINE);
    CHECK(!strcmp(f->app->engine.session.ticket, TICKET) && f->fake.terms == 0 && !f->fake.probes);
    p3_exchange(f->server, GET("/api/status/sys"), r);
    na_json_t* status = json(r);
    CHECK(number(status, "listening_web_port") == port && number(status, "preferred_web_port") == port);
    na_json_free(status);
    na_http_server_on_port_changed(f->server, NULL, NULL);
}

static void apply(struct fixture* f, struct response* r)
{
    na_http_server_t* spare = na_http_server_open(0);
    CHECK(spare != NULL);
    const uint16_t port = na_http_server_port(spare);
    char patch[256];
    snprintf(patch, sizeof(patch), "{\"revision\":4,\"account_id\":\"a\",\"set\":{\"enabled\":true,\"web_port\":%u},"
             "\"account_set\":{},\"password_action\":\"keep\"}", (unsigned)port);
    p3_post(f->server, "/api/v2/config", patch, r);
    CHECK(r->status == 200 && !f->app->active.enabled);
    p3_exchange(f->server, GET("/api/status/sys"), r);
    na_json_t* pending = json(r);
    CHECK(flag(pending, "restart_pending"));
    na_json_free(pending);
    const uint16_t old_port = na_http_server_port(f->server);
    post_empty(f, "/api/applyConfigs", "{\"apply\":true}", r);
    CHECK(f->app->apply_pending && na_http_server_port(f->server) == old_port);
    f->fake.code = 204;
    na_web_tick(f->app);
    CHECK(f->app->active.enabled && f->app->engine.status == NA_ENGINE_OPEN);
    const uint16_t actual = na_http_server_port(f->server);
    CHECK(actual && actual != old_port && actual != port && !na_http_server_external(f->server));
    CHECK(na_http_server_using_fallback(f->server) && f->app->active.web_port == port);
    p3_exchange(f->server, GET("/api/status/sys"), r);
    pending = json(r);
    CHECK(number(pending, "preferred_web_port") == port && number(pending, "listening_web_port") == actual);
    CHECK(!flag(pending, "restart_pending"));
    na_json_free(pending);
    /* Retrying a busy preference keeps working connections on a stable endpoint. */
    post_empty(f, "/api/applyConfigs", "{\"apply\":true}", r);
    na_web_tick(f->app);
    CHECK(na_http_server_port(f->server) == actual);
    na_http_server_close(spare);
    post_empty(f, "/api/applyConfigs", "{\"apply\":true}", r);
    na_web_tick(f->app);
    CHECK(na_http_server_port(f->server) == port && !na_http_server_using_fallback(f->server));
    p3_exchange(f->server, GET("/api/status/sys"), r);
    pending = json(r);
    CHECK(!flag(pending, "restart_pending"));
    na_json_free(pending);
    p3_exchange(f->server, GET("/api/status/online"), r);
    CHECK(r->status == 204);
}

static void campus_reply(char* out, size_t cap, const char* xml)
{
    char* encoded = na_hunan_encrypt_hex(xml, strlen(xml));
    CHECK(encoded != NULL);
    const int n = snprintf(out, cap, "HTTP/1.1 200 OK\r\nError-Code: 0\r\nContent-Length: %zu\r\n\r\n%s",
                           strlen(encoded), encoded);
    free(encoded);
    CHECK(n > 0 && (size_t)n < cap);
}

static SOCKET bind_rn(uint16_t* port)
{
    WSADATA wsa;
    CHECK(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    SOCKET receiver = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    CHECK(receiver != INVALID_SOCKET);
    const int timeout = 1000;
    CHECK(setsockopt(receiver, SOL_SOCKET, SO_RCVTIMEO, (const char*)&timeout, sizeof(timeout)) == 0);
    struct sockaddr_in address = {.sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    int length = sizeof(address);
    CHECK(bind(receiver, (const struct sockaddr*)&address, length) == 0);
    CHECK(getsockname(receiver, (struct sockaddr*)&address, &length) == 0);
    *port = ntohs(address.sin_port);
    return receiver;
}

static void check_rn(SOCKET receiver)
{
    const unsigned char expected[] = {
        0x10,0,1,1,0,0x11,0x22,0x33,0x44,0x55,0x66,0x77,0x88,0x99,0xaa,0xbb,0xcc,0xdd,0xee,0xff
    };
    unsigned char buffer[64];
    struct sockaddr_in source;
    int length = sizeof(source);
    const int n = recvfrom(receiver, (char*)buffer, sizeof(buffer), 0, (struct sockaddr*)&source, &length);
    CHECK(n == (int)sizeof(expected) && memcmp(buffer, expected, sizeof(expected)) == 0);
    CHECK(source.sin_addr.s_addr == htonl(INADDR_LOOPBACK));
    closesocket(receiver);
    WSACleanup();
}

static void poll_waiting_http(void* ctx)
{
    na_http_server_poll(ctx);
}

static void wait_pump(void)
{
    const struct stub_reply delayed = {
        .method_target = "GET /generate_204 ", .response = "HTTP/1.1 204 No Content\r\n\r\n",
        .split_at = 1, .delay_ms = 250
    };
    uint16_t port;
    struct stub_server* upstream = stub_start(&delayed, 1, &port);
    struct fixture f = {0};
    struct response r;
    start(&f, "wait_pump", port,
          "{\"enabled\":true,\"auto_auth\":false,\"username\":\"u\",\"password\":\"p\",\"log_lv\":0,\"conn_timeout\":1}");
    na_engine_command(&f.app->engine, NA_COMMAND_CONNECT);

    SOCKET client = p3_client(f.server);
    p3_send(client, GET("/api/status/auth"));
    na_win32_set_wait_pump(poll_waiting_http, f.server, 50);
    na_web_tick(f.app);
    na_win32_set_wait_pump(NULL, NULL, 0);
    p3_read(client, &r);
    CHECK(r.status == 200);
    na_json_t* response = json(&r);
    CHECK(flag(na_json_get(response, "network"), "stale"));
    na_json_free(response);
    p3_exchange(f.server, GET("/api/status/online"), &r);
    CHECK(r.status == 204);
    stub_finish(upstream);
    finish(&f);
}

static void force_logout_wait(void)
{
    const struct stub_reply delayed = {
        .method_target = "POST /term ", .response = "HTTP/1.1 200 OK\r\nError-Code: 0\r\n\r\n",
        .split_at = 1, .delay_ms = 300
    };
    uint16_t port;
    struct stub_server* upstream = stub_start(&delayed, 1, &port);
    struct fixture f = {0};
    struct response r;
    start(&f, "force_logout_wait", port, "{\"log_lv\":0,\"op_timeout\":1}");
    f.app->engine.session = (na_session_t){
        .ticket = TICKET, .link = {.ipv4 = LOCAL}, .term = {.host = LOCAL, .port = port, .target = "/term"}
    };
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202 && f.app->force_logout_pending);
    SOCKET client = p3_client(f.server);
    p3_send(client, GET("/api/status/auth"));
    na_win32_set_wait_pump(poll_waiting_http, f.server, 20);
    na_web_tick(f.app);
    na_win32_set_wait_pump(NULL, NULL, 0);
    p3_read(client, &r);
    CHECK(r.status == 200);
    na_json_t* body = json(&r);
    CHECK(flag(body, "force_logout_pending") && !flag(body, "force_logout_ok"));
    na_json_free(body);
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    body = json(&r);
    CHECK(!flag(body, "force_logout_pending") && flag(body, "force_logout_ok"));
    na_json_free(body);
    stub_finish(upstream);
    finish(&f);
}

static void end_to_end(void)
{
    char ticket[1024], auth_reply[1024];
    campus_reply(ticket, sizeof(ticket),
        "<response><ticket>00112233445566778899aabbccddeeff</ticket><expire>3600</expire></response>");
    campus_reply(auth_reply, sizeof(auth_reply),
        "<response><keep-url>/keep.cgi</keep-url><term-url>/term.cgi</term-url></response>");
    const struct stub_reply script[] = {
        {.method_target = "GET /generate_204 ", .response = "HTTP/1.1 302 Found\r\nLocation: /login\r\n\r\n"},
        {.method_target = "POST /ticket.cgi?wlanuserip=" LOCAL "&mscgip=" LOCAL "&wlanusermac=aabbccddeeff ",
         .response = ticket},
        {.method_target = "POST /auth.cgi ", .response = auth_reply},
        {.method_target = "POST /state.cgi ", .response = "HTTP/1.1 200 OK\r\nError-Code: 0\r\n\r\n"},
        {.method_target = "GET /generate_204 ", .response = "HTTP/1.1 204 No Content\r\n\r\n"},
        {.method_target = "POST /term.cgi ", .response = "HTTP/1.1 200 OK\r\nError-Code: 0\r\n\r\n"}
    };
    uint16_t port;
    struct stub_server* campus = stub_start(script, sizeof(script) / sizeof(*script), &port);
    char cfg[256];
    snprintf(cfg, sizeof(cfg), "{\"enabled\":true,\"username\":\"loopback\",\"password\":\"fixture\",\"portal\":\"" LOCAL "\","
             "\"portal_port\":%u,\"mscgip\":\"" LOCAL "\",\"log_lv\":0,\"conn_timeout\":1,\"op_timeout\":1}", (unsigned)port);
    struct fixture f = {0};
    struct response r;
    SOCKET receiver = bind_rn(&f.rn_port);
    start(&f, "e2e", port, cfg);
    na_engine_command(&f.app->engine, NA_COMMAND_CONNECT);
    na_web_tick(f.app);
    check_rn(receiver);
    auth(&f, &r, true, "up");
    f.fake.now = NA_STATE_INTERVAL_MS;
    na_web_tick(f.app);
    auth(&f, &r, true, "up");
    post_empty(&f, "/api/disconnect", "{}", &r);
    na_web_tick(f.app);
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    na_json_t* body = json(&r);
    CHECK(flag(body, "offline") && flag(body, "logout_attempted") && flag(body, "logout_confirmed"));
    CHECK(!flag(body, "status") && !flag(body, "logout_pending"));
    na_json_free(body);
    stub_finish(campus);
    finish(&f);
}

static void empty_credentials(void)
{
    struct fixture f = {.fake.code = 302};
    struct response r;
    const char* log_file = "p4-empty-logs/netauth.log";
    remove(log_file);
    start(&f, "empty_credentials", 0,
          "{\"enabled\":true,\"username\":\"fixture-user\",\"log_dir\":\"p4-empty-logs\"}");
    na_web_tick(f.app);
    p3_exchange(f.server, GET("/api/status/sys"), &r);
    na_json_t* body = json(&r);
    CHECK(flag(body, "program_enabled") && !flag(body, "configured"));
    na_json_free(body);

    p3_exchange(f.server, "POST /api/connect HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 0\r\n\r\n", &r);
    CHECK(r.status == 204);
    na_web_tick(f.app);
    const char staged[] = "{\"enabled\":true,\"password\":\"fixture-pass\",\"log_dir\":\"p4-empty-logs\"}";
    CHECK(na_pf_file_replace(f.config, staged, sizeof(staged) - 1));
    p3_exchange(f.server, "POST /api/applyConfigs HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 14\r\n\r\n{\"apply\":true}", &r);
    CHECK(r.status == 204);
    na_web_tick(f.app);
    f.fake.now = 60000;
    na_web_tick(f.app);
    CHECK(f.app->engine.status == NA_ENGINE_IDLE && f.fake.probes == 0 && f.fake.rn == 0);
    p3_exchange(f.server, GET("/api/status/sys"), &r);
    body = json(&r);
    CHECK(flag(body, "program_enabled") && !flag(body, "configured"));
    na_json_free(body);

    p3_exchange(f.server, GET("/api/logs?file=netauth.log"), &r);
    CHECK(r.status == 200);
    const char* const warning = "尚未填写账号或密码";
    const char* first = strstr(r.body, warning);
    CHECK(first != NULL && strstr(first + strlen(warning), warning) == NULL);
    CHECK(strstr(r.body, "运行状态 | 认证：等待配置 | 联网：待确认") != NULL);
    CHECK(strstr(r.body, "fixture-pass") == NULL);
    finish(&f);
    remove(log_file);
}

static void apply_delete_fail(void)
{
    struct fixture f = {0};
    struct response r;
    const char* store = "p3-api-apply_delete_fail/session.json";
    const char* log_file = "p3-api-apply_delete_fail/netauth.log";
    const char* cfg = "{\"revision\":4,\"log_lv\":4,\"log_dir\":\"p3-api-apply_delete_fail\","
                      "\"enabled\":true,\"username\":\"fixture\",\"password\":\"fixture-pass\","
                      "\"portal\":\"" LOCAL "\",\"portal_port\":1234}";
    CHECK(CreateDirectoryW(L"p3-api-apply_delete_fail", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store));
    remove(log_file);
    start(&f, "apply_delete_fail/config", 0, cfg);
    f.app->engine.pending = NA_COMMAND_NONE;
    f.transport.post = fake_term;
    f.fake.term_status = 200;
    f.fake.resolved_index = f.fake.expected_term_index = 42;
    const na_session_t session = {
        .ticket = TICKET, .link = {.ipv4 = "192.0.2.42", .mac = "aabbccddeeff", .interface_index = 42},
        .portal_base = {.host = LOCAL, .port = 1234, .target = "/"},
        .term = {.host = LOCAL, .port = 1234, .target = "/term"},
        .state = {.host = LOCAL, .port = 1234, .target = "/state"},
        .keep = {.host = LOCAL, .port = 1234, .target = "/keep"}
    };
    f.app->engine.session = session;
    f.app->engine.status = NA_ENGINE_ONLINE;
    f.app->engine.keep_due_ms = 100000;
    f.app->engine.state_due_ms = 10000;
    CHECK(na_session_store_write(f.app->session_path, &session, &f.app->active));

    /* Hold session.json without FILE_SHARE_DELETE so logout is confirmed but store deletion fails. */
    HANDLE block_delete = CreateFileW(L"p3-api-apply_delete_fail/session.json", GENERIC_READ,
                                      FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    CHECK(block_delete != INVALID_HANDLE_VALUE);

    char patch[256];
    snprintf(patch, sizeof(patch),
             "{\"revision\":4,\"account_id\":\"%s\",\"set\":{\"conn_timeout\":9},"
             "\"account_set\":{},\"password_action\":\"keep\"}", f.app->saved.selected_account_id);
    p3_post(f.server, "/api/v2/config", patch, &r);
    CHECK(r.status == 200);
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    CHECK(f.app->apply_pending);
    na_web_tick(f.app);

    CHECK(f.fake.terms == 1 && !f.app->apply_pending);
    CHECK(f.app->engine.term_status == NA_TERM_CONFIRMED && f.app->engine.logout_store_delete_failed);
    CHECK(f.app->engine.session.ticket[0] == '\0' && f.app->engine.status == NA_ENGINE_MANUAL);
    CHECK(f.app->active.revision == 4 && f.app->active.conn_timeout != 9);
    na_session_record_t disk;
    CHECK(na_session_store_read(f.app->session_path, &f.app->active, &disk));
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    na_json_t* body = json(&r);
    CHECK(!flag(body, "status") && flag(body, "logout_confirmed") && flag(body, "logout_pending"));
    na_json_free(body);
    p3_exchange(f.server, GET("/api/logs?file=netauth.log"), &r);
    CHECK(r.status == 200 && strstr(r.body, "配置应用失败") != NULL && strstr(r.body, "session.json") != NULL);

    /* Once the lock releases, 强制注销 can retry deletion using the retained store. */
    CHECK(CloseHandle(block_delete));
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202);
    na_web_tick(f.app);
    CHECK(f.fake.terms == 2 && !na_session_store_read(f.app->session_path, &f.app->active, &disk));
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    body = json(&r);
    CHECK(flag(body, "force_logout_ok") && !flag(body, "logout_pending"));
    na_json_free(body);
    finish(&f);
    remove(log_file);
    CHECK(RemoveDirectoryW(L"p3-api-apply_delete_fail"));
}

static void check_auth_probe(struct fixture* f, struct response* r, bool expected_status,
                             const char* expected_internet, const char* expected_probe,
                             bool expected_stale, int expected_online_http)
{
    p3_exchange(f->server, GET("/api/status/auth"), r);
    CHECK(r->status == 200);
    na_json_t* body = json(r);
    CHECK(flag(body, "status") == expected_status);
    CHECK(strcmp(string(body, "probe"), expected_probe) == 0);
    const na_json_t* network = na_json_get(body, "network");
    CHECK(strcmp(string(network, "internet"), expected_internet) == 0);
    CHECK(strcmp(string(network, "probe"), expected_probe) == 0);
    CHECK(flag(network, "stale") == expected_stale);
    na_json_free(body);
    p3_exchange(f->server, GET("/api/status/online"), r);
    CHECK(r->status == expected_online_http && r->body_len == 0);
}

static void probe_classification(struct fixture* f, struct response* r)
{
    na_engine_t* e = &f->app->engine;
    e->pending = NA_COMMAND_NONE;

    /* 1. Initial unseen probe stays stale/down. */
    check_auth_probe(f, r, false, "down", "stale", true, 503);

    /* 2. ONLINE + fresh keep ok + probe timeout => internet 'up', probe 'timeout'. */
    f->fake.now = 10000;
    e->status = NA_ENGINE_ONLINE;
    e->generation = 1;
    e->keep_due_ms = f->fake.now + NA_KEEP_INTERVAL_MS;
    e->state_due_ms = UINT64_MAX;
    e->last_keep_ok_ms = f->fake.now;
    e->keep_ok_seen = true;
    f->app->online_generation = 1;
    f->app->online_probe_seen = true;
    f->app->online_probe = NA_PORTAL_TIMEOUT;
    f->app->online_probe_at = f->fake.now;
    check_auth_probe(f, r, true, "up", "timeout", false, 204);

    /* 3. ONLINE + fresh keep ok + probe failed => internet 'up', probe 'failed'. */
    f->app->online_probe = NA_PORTAL_FAILED;
    check_auth_probe(f, r, true, "up", "failed", false, 204);

    /* 4. ONLINE + live session + probe AUTH => internet 'up', probe 'ok' (session wins). */
    f->app->online_probe = NA_PORTAL_AUTH;
    check_auth_probe(f, r, true, "up", "ok", false, 204);

    /* 5. ONLINE na_web_tick timeout schedules 2 s retry and keeps ONLINE + internet 'up'. */
    f->fake.probe_timeout = true;
    f->app->online_probe_due = f->fake.now;
    na_web_tick(f->app);
    CHECK(e->status == NA_ENGINE_ONLINE && f->app->online_probe == NA_PORTAL_TIMEOUT);
    CHECK(f->app->online_probe_due == f->fake.now + NA_PROBE_TIMEOUT_RETRY_MS);
    check_auth_probe(f, r, true, "up", "timeout", false, 204);
    f->fake.probe_timeout = false;

    /* 6. Stale probe while ONLINE stays stale/down (stale case unchanged). */
    f->fake.now += 2u * NA_STATE_INTERVAL_MS;
    check_auth_probe(f, r, true, "down", "stale", true, 503);

    /* 7. Offline + probe timeout => internet 'down', probe 'timeout'. */
    e->status = NA_ENGINE_PROBING;
    f->app->online_probe_seen = false;
    e->probe_seen = true;
    e->last_probe = NA_PORTAL_TIMEOUT;
    e->probe_at_ms = f->fake.now;
    check_auth_probe(f, r, false, "down", "timeout", false, 503);

    /* 8. Offline + probe AUTH => internet 'captive', probe 'ok'. */
    e->last_probe = NA_PORTAL_AUTH;
    check_auth_probe(f, r, false, "captive", "ok", false, 302);

    /* 9. Offline + expired probe => stale/down. */
    f->fake.now += 2u * NA_STATE_INTERVAL_MS;
    check_auth_probe(f, r, false, "down", "stale", true, 503);
}

struct api_fb_mock {
    na_http_io_t primary_io;
    na_http_io_t fallback_io;
    long fallback_status;
    const char* fallback_location;
    unsigned fallback_calls;
    uint64_t* now;
    bool exhaust;
};

static uint64_t api_fb_clock(void* ctx)
{
    return *(((struct api_fb_mock*)ctx)->now);
}

static na_http_io_t api_fb_get_bound(void* ctx, const na_url_t* url, const char* source,
                                     unsigned index, uint32_t timeout, na_http_get_response_t* r)
{
    CHECK(source != NULL && strcmp(source, LOCAL) == 0 && index == 77 && timeout > 0);
    struct api_fb_mock* m = ctx;
    if (strcmp(url->host, "connect.rom.miui.com") == 0) {
        if (m->exhaust) *m->now += timeout;
        return m->primary_io;
    }
    ++m->fallback_calls;
    if (m->fallback_io == NA_HTTP_RECEIVED) {
        r->status = m->fallback_status;
        if (m->fallback_location != NULL) strcpy(r->location, m->fallback_location);
    }
    return m->fallback_io;
}

static void probe_fallback(struct fixture* f, struct response* r)
{
    na_engine_t* e = &f->app->engine;
    e->pending = NA_COMMAND_NONE;
    CHECK(na_url_parse(NA_DEFAULT_PROBE_URL, NULL, &e->probe));

    struct api_fb_mock m = {.primary_io = NA_HTTP_TIMEOUT, .fallback_io = NA_HTTP_RECEIVED, .fallback_status = 200};
    na_transport_t fb_transport = f->transport;
    m.now = &f->fake.now;
    fb_transport.clock = api_fb_clock;
    fb_transport.ctx = &m;
    fb_transport.get = NULL;
    fb_transport.get_bound = api_fb_get_bound;
    fb_transport.post = fake_ticket_failure;
    e->flow.transport = &fb_transport;

    /* 1. Offline + primary timeout + fallback 200 => probe 'ok', internet 'up'. */
    f->fake.now = 1000;
    post_empty(f, "/api/connect", "{}", r);
    na_web_tick(f->app);
    CHECK(m.fallback_calls == 1 && e->status == NA_ENGINE_OPEN && e->probe_timeout_streak == 0);
    check_auth_probe(f, r, false, "up", "ok", false, 204);

    /* 2. Offline + primary timeout + fallback 302 to configured portal => probe 'ok', internet 'captive'. */
    m.fallback_status = 302;
    m.fallback_location = "http://175.12.104.1:10001/index.cgi?wlanuserip=127.0.0.1";
    f->fake.now += NA_STATE_INTERVAL_MS;
    na_web_tick(f->app);
    CHECK(e->last_probe == NA_PORTAL_AUTH);
    check_auth_probe(f, r, false, "captive", "ok", false, 302);

    /* 3. Online + live session + primary timeout + fallback 301 => probe 'ok', internet 'up'. */
    e->status = NA_ENGINE_ONLINE;
    e->generation = 1;
    e->keep_due_ms = f->fake.now + NA_KEEP_INTERVAL_MS;
    e->state_due_ms = UINT64_MAX;
    e->last_keep_ok_ms = f->fake.now;
    e->keep_ok_seen = true;
    f->app->online_generation = 1;
    f->app->online_probe_due = f->fake.now;
    m.fallback_status = 301;
    m.fallback_location = "https://223.5.5.5/";
    na_web_tick(f->app);
    CHECK(f->app->online_probe == NA_PORTAL_OPEN && e->probe_timeout_streak == 0);
    check_auth_probe(f, r, true, "up", "ok", false, 204);

    /* 4. Online + live session + all fallbacks timeout => probe 'timeout', internet 'up'. */
    m.fallback_io = NA_HTTP_TIMEOUT;
    f->fake.now += NA_STATE_INTERVAL_MS;
    na_web_tick(f->app);
    CHECK(f->app->online_probe == NA_PORTAL_TIMEOUT && e->probe_timeout_streak == 1);
    check_auth_probe(f, r, true, "up", "timeout", false, 204);

    /* 5. Online + live session + primary FAILED + all fallbacks fail => probe 'failed', internet 'up'. */
    m.primary_io = NA_HTTP_FAILED;
    m.fallback_io = NA_HTTP_FAILED;
    f->fake.now += NA_PROBE_TIMEOUT_RETRY_MS;
    na_web_tick(f->app);
    CHECK(f->app->online_probe == NA_PORTAL_FAILED);
    check_auth_probe(f, r, true, "up", "failed", false, 204);

    /* 6. Stale after 2 * NA_STATE_INTERVAL_MS => probe 'stale'. */
    f->fake.now += 2u * NA_STATE_INTERVAL_MS;
    check_auth_probe(f, r, true, "down", "stale", true, 503);

    /* 7. Primary consumes the full remainder before KEEP. No extra call is allowed. */
    const unsigned calls = m.fallback_calls;
    m.exhaust = true;
    m.primary_io = NA_HTTP_TIMEOUT;
    e->keep_due_ms = f->fake.now + 2000;
    f->app->online_probe_due = f->fake.now;
    na_web_tick(f->app);
    CHECK(f->fake.now == e->keep_due_ms && m.fallback_calls == calls);
}

struct cleanup_fake {
    na_http_io_t term_io;
    long term_status;
    int term_code;
    bool term_code_valid;
    unsigned term_calls;
    unsigned unbound_term_calls;
    uint32_t last_term_timeout;
    unsigned ticket_calls;
    unsigned auth_calls;
    unsigned rn_calls;
    unsigned probe_calls;
};

static na_http_io_t cleanup_fake_get_bound(void* ctx, const na_url_t* url, const char* source,
                                           unsigned index, uint32_t timeout, na_http_get_response_t* r)
{
    CHECK(url != NULL && source != NULL && index == 77 && timeout > 0);
    struct cleanup_fake* m = ctx;
    ++m->probe_calls;
    r->status = 302;
    strcpy(r->location, "http://" LOCAL ":1234/login");
    return NA_HTTP_RECEIVED;
}

static bool cleanup_fake_udp(void* ctx, const char* host, uint16_t port, const char* source,
                             unsigned index, const void* data, size_t len, uint32_t timeout)
{
    CHECK(host != NULL && port == 9000 && source != NULL && index == 77 && data != NULL && len == 20 && timeout > 0);
    ++((struct cleanup_fake*)ctx)->rn_calls;
    return true;
}

static na_http_io_t cleanup_fake_post(void* ctx, const na_http_request_t* q, na_http_response_t* r)
{
    struct cleanup_fake* m = ctx;
    if (strncmp(q->target, "/ticket.cgi?", 12) == 0) {
        ++m->ticket_calls;
        static const char xml[] =
            "<response><ticket>00112233445566778899aabbccddeeff</ticket><expire>3600</expire></response>";
        r->body = na_hunan_encrypt_hex(xml, sizeof(xml) - 1);
        CHECK(r->body != NULL);
        r->body_len = strlen(r->body);
        r->status = 200;
        r->error_code_valid = true;
        r->error_code = 0;
        return NA_HTTP_RECEIVED;
    }
    if (strcmp(q->target, "/auth.cgi") == 0) {
        ++m->auth_calls;
        static const char xml[] =
            "<response><keep-url>/keep.cgi</keep-url><term-url>/term.cgi</term-url></response>";
        r->body = na_hunan_encrypt_hex(xml, sizeof(xml) - 1);
        CHECK(r->body != NULL);
        r->body_len = strlen(r->body);
        r->status = 200;
        r->error_code_valid = true;
        r->error_code = 0;
        return NA_HTTP_RECEIVED;
    }
    CHECK(strcmp(q->target, "/term") == 0 || strcmp(q->target, "/term.cgi") == 0);
    ++m->term_calls;
    if (q->source_ipv4 == NULL && q->interface_index == 0) ++m->unbound_term_calls;
    m->last_term_timeout = q->timeout_ms;
    if (m->term_io == NA_HTTP_RECEIVED) {
        r->status = m->term_status;
        r->error_code_valid = m->term_code_valid;
        r->error_code = m->term_code;
    }
    return m->term_io;
}

static na_session_t leftover_session(void)
{
    return (na_session_t){
        .ticket = "11223344556677889900aabbccddeeff",
        .link = {.ipv4 = "192.0.2.42", .mac = "aabbccddeeff", .interface_index = 42},
        .portal_base = {.host = LOCAL, .port = 1234, .target = "/"},
        .term = {.host = LOCAL, .port = 1234, .target = "/term"},
        .state = {.host = LOCAL, .port = 1234, .target = "/state"},
        .keep = {.host = LOCAL, .port = 1234, .target = "/keep"}
    };
}

static void write_leftover_record(const char* config_path, const char* cfg_json,
                                  const char* store_path, bool expired)
{
    CHECK(na_pf_file_replace(config_path, cfg_json, strlen(cfg_json)));
    struct na_config loaded = {0};
    CHECK(na_config_load(config_path, &loaded, NULL, 0));
    const na_session_t session = leftover_session();
    CHECK(na_session_store_write(store_path, &session, &loaded));
    if (expired) {
        char* raw;
        size_t len;
        CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
        char* saved_at = strstr(raw, "\"saved_at\":");
        CHECK(saved_at != NULL);
        saved_at += strlen("\"saved_at\":");
        time_t now;
        CHECK(na_pf_wall_time(&now) && now > 1800);
        sprintf(saved_at, "%lld}\n", (long long)now - 1800);
        CHECK(na_pf_file_replace_private(store_path, raw, strlen(raw)));
        free(raw);
    }
}

static void bind_cleanup_mock(struct fixture* f, struct cleanup_fake* m, na_transport_t* out)
{
    *out = f->transport;
    out->ctx = m;
    out->get = NULL;
    out->get_bound = cleanup_fake_get_bound;
    out->post = cleanup_fake_post;
    out->udp = cleanup_fake_udp;
    f->app->engine.flow.transport = out;
}

/* 1. Startup cleanup pending + CONNECT => engine step still runs and login flow records AUTH. */
static void cleanup_connect_unblocked(void)
{
    const char* dir = "p3-api-cleanup_connect_unblocked";
    const char* cfg_path = "p3-api-cleanup_connect_unblocked/config.json";
    const char* store_path = "p3-api-cleanup_connect_unblocked/session.json";
    CHECK(CreateDirectoryW(L"p3-api-cleanup_connect_unblocked", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store_path));
    const char* cfg_json =
        "{\"revision\":1,\"client_id\":\"cid-connect\",\"enabled\":true,\"log_lv\":0,"
        "\"username\":\"fixture-user\",\"password\":\"fixture-pass\","
        "\"portal\":\"" LOCAL "\",\"portal_port\":1234,\"op_timeout\":20}";
    write_leftover_record(cfg_path, cfg_json, store_path, false);

    struct fixture f = {.fake.resolved_index = 84};
    start(&f, "cleanup_connect_unblocked/config", 0, NULL);
    CHECK(f.app->cleanup_pending && f.app->engine.pending == NA_COMMAND_CONNECT);
    struct cleanup_fake m = {.term_io = NA_HTTP_TIMEOUT};
    na_transport_t tr;
    bind_cleanup_mock(&f, &m, &tr);

    na_web_tick(f.app);
    CHECK(!f.app->cleanup_pending && m.term_calls == 0 && m.auth_calls == 1);
    CHECK(f.app->engine.status == NA_ENGINE_ONLINE);
    char* raw;
    size_t len;
    CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
    CHECK(strstr(raw, "00112233445566778899aabbccddeeff") != NULL);
    free(raw);

    /* Also verify POST /api/connect abandons an in-backoff cleanup_pending immediately. */
    struct response r;
    f.app->engine.status = NA_ENGINE_IDLE;
    f.app->engine.session = (na_session_t){0};
    f.app->cleanup_pending = true;
    f.app->cleanup_due_ms = 5000;
    post_empty(&f, "/api/connect", "{}", &r);
    CHECK(!f.app->cleanup_pending && f.app->engine.pending == NA_COMMAND_CONNECT);
    na_web_tick(f.app);
    CHECK(m.auth_calls == 2 && m.term_calls == 0 && f.app->engine.status == NA_ENGINE_ONLINE);

    CHECK(na_pf_file_delete(store_path));
    finish(&f);
    CHECK(RemoveDirectoryW(L"p3-api-cleanup_connect_unblocked"));
    (void)dir;
}

/* 2. Record at least 30 minutes old => deleted at startup with no transport call and expected log. */
static void cleanup_expired_30m(void)
{
    const char* cfg_path = "p3-api-cleanup_expired_30m/config.json";
    const char* store_path = "p3-api-cleanup_expired_30m/session.json";
    const char* log_path = "p3-api-cleanup_expired_30m/netauth.log";
    CHECK(CreateDirectoryW(L"p3-api-cleanup_expired_30m", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store_path));
    remove(log_path);
    const char* cfg_json =
        "{\"revision\":1,\"client_id\":\"cid-expired\",\"enabled\":false,\"log_lv\":4,"
        "\"log_dir\":\"p3-api-cleanup_expired_30m\",\"username\":\"fixture-user\","
        "\"password\":\"fixture-pass\",\"portal\":\"" LOCAL "\",\"portal_port\":1234}";
    write_leftover_record(cfg_path, cfg_json, store_path, true);

    struct fixture f = {.fake.resolved_index = 84};
    start(&f, "cleanup_expired_30m/config", 0, NULL);
    struct cleanup_fake m = {.term_io = NA_HTTP_RECEIVED, .term_status = 200, .term_code_valid = true, .term_code = 0};
    na_transport_t tr;
    bind_cleanup_mock(&f, &m, &tr);
    CHECK(!f.app->cleanup_pending);
    char* raw;
    size_t len;
    CHECK(!na_pf_file_read(store_path, 32768, &raw, &len));
    na_web_tick(f.app);
    CHECK(f.fake.probes == 0 && f.fake.terms == 0 && m.term_calls == 0 && m.probe_calls == 0);

    CHECK(na_pf_file_read(log_path, 32768, &raw, &len));
    CHECK(strstr(raw, "已清理过期的本地记录，门户状态未知") != NULL);
    struct response r;
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    na_json_t* status = json(&r);
    CHECK(!strcmp(string(status, "logout_result"), "local_expired") && !flag(status, "logout_confirmed"));
    na_json_free(status);
    free(raw);
    finish(&f);
    remove(log_path);
    CHECK(RemoveDirectoryW(L"p3-api-cleanup_expired_30m"));
}

/* 3. Cleanup TERM returns Error-Code 14 => file deleted, engine not forced to MANUAL. */
static void cleanup_term_14(void)
{
    const char* cfg_path = "p3-api-cleanup_term_14/config.json";
    const char* store_path = "p3-api-cleanup_term_14/session.json";
    CHECK(CreateDirectoryW(L"p3-api-cleanup_term_14", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store_path));
    const char* cfg_json =
        "{\"revision\":1,\"client_id\":\"cid-term14\",\"enabled\":false,\"log_lv\":0,"
        "\"username\":\"fixture-user\",\"password\":\"fixture-pass\","
        "\"portal\":\"" LOCAL "\",\"portal_port\":1234,\"op_timeout\":20}";
    write_leftover_record(cfg_path, cfg_json, store_path, false);

    struct fixture f = {.fake.resolved_index = 84};
    start(&f, "cleanup_term_14/config", 0, NULL);
    struct cleanup_fake m = {
        .term_io = NA_HTTP_RECEIVED, .term_status = 200, .term_code_valid = true, .term_code = 14
    };
    na_transport_t tr;
    bind_cleanup_mock(&f, &m, &tr);

    na_web_tick(f.app);
    CHECK(m.term_calls == 1 && m.last_term_timeout == 5000u && !f.app->cleanup_pending);
    CHECK(f.app->engine.term_status == NA_TERM_CONFIRMED && f.app->engine.status == NA_ENGINE_IDLE);
    char* raw;
    size_t len;
    CHECK(!na_pf_file_read(store_path, 32768, &raw, &len));
    finish(&f);
    CHECK(RemoveDirectoryW(L"p3-api-cleanup_term_14"));
}

/* 4. Cleanup TERM fails (timeout) => at most 2 attempts, file kept, engine still accepts and executes CONNECT. */
static void cleanup_term_timeout(void)
{
    const char* cfg_path = "p3-api-cleanup_term_timeout/config.json";
    const char* store_path = "p3-api-cleanup_term_timeout/session.json";
    CHECK(CreateDirectoryW(L"p3-api-cleanup_term_timeout", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store_path));
    const char* cfg_json =
        "{\"revision\":1,\"client_id\":\"cid-timeout\",\"enabled\":true,\"log_lv\":0,"
        "\"username\":\"fixture-user\",\"password\":\"fixture-pass\","
        "\"portal\":\"" LOCAL "\",\"portal_port\":1234,\"op_timeout\":20}";
    write_leftover_record(cfg_path, cfg_json, store_path, false);

    struct fixture f = {.fake.resolved_index = 84};
    start(&f, "cleanup_term_timeout/config", 0, NULL);
    /* Clear auto-CONNECT so startup cleanup runs first. */
    f.app->engine.pending = NA_COMMAND_NONE;
    struct cleanup_fake m = {.term_io = NA_HTTP_TIMEOUT};
    na_transport_t tr;
    bind_cleanup_mock(&f, &m, &tr);

    na_web_tick(f.app);
    CHECK(m.term_calls == 1 && m.last_term_timeout == 5000u && f.app->cleanup_pending);
    f.fake.now = 1000;
    na_web_tick(f.app);
    CHECK(m.term_calls == 2 && !f.app->cleanup_pending);
    f.fake.now = 5000;
    na_web_tick(f.app);
    CHECK(m.term_calls == 2);
    CHECK(f.app->engine.status == NA_ENGINE_IDLE && f.app->engine.term_status == NA_TERM_UNCONFIRMED);
    char* raw;
    size_t len;
    CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
    free(raw);

    struct response r;
    post_empty(&f, "/api/connect", "{}", &r);
    na_web_tick(f.app);
    CHECK(m.auth_calls == 1 && f.app->engine.status == NA_ENGINE_ONLINE);
    CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
    CHECK(strstr(raw, "00112233445566778899aabbccddeeff") != NULL);
    free(raw);

    CHECK(na_pf_file_delete(store_path));
    finish(&f);
    CHECK(RemoveDirectoryW(L"p3-api-cleanup_term_timeout"));
}

/* Never release or report an unverified session. */
static void force_logout_unvalidatable(void)
{
    const char* cfg_path = "p3-api-force_logout_unvalidatable/config.json";
    const char* store_path = "p3-api-force_logout_unvalidatable/session.json";
    const char* log_path = "p3-api-force_logout_unvalidatable/netauth.log";
    CHECK(CreateDirectoryW(L"p3-api-force_logout_unvalidatable", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store_path));
    remove(log_path);
    const char* cfg_json =
        "{\"revision\":1,\"client_id\":\"cid-unval\",\"enabled\":true,\"log_lv\":4,"
        "\"log_dir\":\"p3-api-force_logout_unvalidatable\",\"username\":\"fixture-user\","
        "\"password\":\"fixture-pass\",\"portal\":\"" LOCAL "\",\"portal_port\":1234,\"op_timeout\":20}";
    write_leftover_record(cfg_path, cfg_json, store_path, false);

    struct fixture f = {.fake.resolved_index = 0};
    start(&f, "force_logout_unvalidatable/config", 0, NULL);
    f.app->engine.pending = NA_COMMAND_NONE;
    struct cleanup_fake m = {.term_io = NA_HTTP_TIMEOUT};
    na_transport_t tr;
    bind_cleanup_mock(&f, &m, &tr);

    struct response r;
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 409 && m.term_calls == 0 && !f.app->force_logout_ok);
    p3_exchange(f.server, GET("/api/status/auth"), &r);
    na_json_t* result = json(&r);
    CHECK(!strcmp(string(result, "logout_result"), "unverified"));
    CHECK(!flag(result, "logout_attempted") && !flag(result, "logout_confirmed") && flag(result, "logout_pending"));
    na_json_free(result);
    CHECK(f.app->engine.term_status != NA_TERM_CONFIRMED);
    char* raw;
    size_t len;
    CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
    free(raw);
    p3_post(f.server, "/api/shutdown", "{}", &r);
    na_web_tick(f.app);
    CHECK(!f.app->shutdown_main_logout_ok && !f.app->shutdown_ok && m.term_calls == 0);
    p3_post(f.server, "/api/shutdown", "{\"cancel\":true}", &r);

    /* Expired records are handled locally, even with the old adapter present. */
    f.fake.resolved_index = 84;
    write_leftover_record(cfg_path, cfg_json, store_path, true);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202 && f.app->force_logout_pending);
    na_web_tick(f.app);
    CHECK(!m.term_calls && !f.app->force_logout_ok && !f.app->force_logout_pending);
    CHECK(f.app->engine.term_status == NA_TERM_LOCAL_EXPIRED);
    CHECK(!na_pf_file_read(store_path, 32768, &raw, &len));

    /* A non-expired ticket still needs the original adapter and a confirmed TERM. */
    write_leftover_record(cfg_path, cfg_json, store_path, false);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202 && f.app->force_logout_pending);
    na_web_tick(f.app);
    CHECK(m.term_calls == 1 && m.unbound_term_calls == 0 && !f.app->force_logout_ok);
    CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
    free(raw);
    m.term_io = NA_HTTP_RECEIVED;
    m.term_status = 200;
    m.term_code_valid = true;
    m.term_code = 0;
    f.fake.now += 2000;
    na_web_tick(f.app);
    CHECK(f.app->force_logout_ok && m.term_calls == 2 && m.unbound_term_calls == 0);
    CHECK(!na_pf_file_read(store_path, 32768, &raw, &len));

    /* Subsequent CONNECT is accepted and proceeds cleanly. */
    post_empty(&f, "/api/connect", "{}", &r);
    na_web_tick(f.app);
    CHECK(m.auth_calls == 1 && f.app->engine.status == NA_ENGINE_ONLINE);

    CHECK(na_pf_file_delete(store_path));
    finish(&f);
    remove(log_path);
    CHECK(RemoveDirectoryW(L"p3-api-force_logout_unvalidatable"));
}

/* 6. Force logout where TERM is refused => file kept (409 while in flight), following CONNECT still proceeds. */
static void force_logout_refused_connect(void)
{
    const char* cfg_path = "p3-api-force_logout_refused_connect/config.json";
    const char* store_path = "p3-api-force_logout_refused_connect/session.json";
    CHECK(CreateDirectoryW(L"p3-api-force_logout_refused_connect", NULL) || GetLastError() == ERROR_ALREADY_EXISTS);
    CHECK(na_pf_file_delete(store_path));
    const char* cfg_json =
        "{\"revision\":1,\"client_id\":\"cid-refused\",\"enabled\":true,\"log_lv\":0,"
        "\"username\":\"fixture-user\",\"password\":\"fixture-pass\","
        "\"portal\":\"" LOCAL "\",\"portal_port\":1234,\"op_timeout\":5}";
    write_leftover_record(cfg_path, cfg_json, store_path, false);

    struct fixture f = {.fake.resolved_index = 84};
    start(&f, "force_logout_refused_connect/config", 0, NULL);
    f.app->engine.pending = NA_COMMAND_NONE;
    f.app->cleanup_pending = false;
    struct cleanup_fake m = {
        .term_io = NA_HTTP_RECEIVED, .term_status = 400, .term_code_valid = false, .term_code = NA_CODE_MISSING
    };
    na_transport_t tr;
    bind_cleanup_mock(&f, &m, &tr);

    struct response r;
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 202 && f.app->force_logout_pending);
    p3_post(f.server, FORCE_LOGOUT, "{}", &r);
    CHECK(r.status == 409);

    na_web_tick(f.app);
    CHECK(m.term_calls == 1 && f.app->force_logout_pending);
    f.fake.now = 1000;
    na_web_tick(f.app);
    CHECK(m.term_calls == 2 && f.app->force_logout_pending);
    f.fake.now = 3000;
    na_web_tick(f.app);
    CHECK(m.term_calls == 3 && !f.app->force_logout_pending && !f.app->force_logout_ok);
    CHECK(f.app->engine.pending == NA_COMMAND_NONE);

    char* raw;
    size_t len;
    CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
    free(raw);

    /* Following CONNECT must NOT be blocked by the kept session.json or failed force logout. */
    post_empty(&f, "/api/connect", "{}", &r);
    na_web_tick(f.app);
    CHECK(m.auth_calls == 1 && f.app->engine.status == NA_ENGINE_ONLINE);
    CHECK(na_pf_file_read(store_path, 32768, &raw, &len));
    CHECK(strstr(raw, "00112233445566778899aabbccddeeff") != NULL);
    free(raw);

    CHECK(na_pf_file_delete(store_path));
    finish(&f);
    CHECK(RemoveDirectoryW(L"p3-api-force_logout_refused_connect"));
}

static void sessions_config(void)
{
    CreateDirectoryA("p3-sessions-dir", NULL);
    remove("p3-sessions-dir\\sessions.json");
    remove("p3-sessions-dir\\config.json");

    struct fixture f = {0};
    struct response r;
    snprintf(f.config, sizeof(f.config), "p3-sessions-dir\\config.json");
    CHECK(na_pf_file_replace(f.config, "{\"log_lv\":0}", 12));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.transport = na_default_transport;
    f.transport.ctx = &f.fake;
    f.transport.get = fake_get;
    f.transport.get_bound = fake_get_bound;
    f.transport.udp = capture_rn;
    static const na_link_t link = {
        .ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 77
    };
    const na_flow_t flow = {
        .transport = &f.transport, .clock = clock_ms, .clock_ctx = &f.fake,
        .link = &link, .link_ctx = &f.fake, .resolve_interface = resolve_interface,
        .rn_host = LOCAL, .rn_port = 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = 80};
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    /* Defaults: main_nic=ethernet, ethernet=windows, wifi=mobile. */
    p3_exchange(f.server, GET("/api/sessions/config"), &r);
    CHECK(r.status == 200);
    na_json_t* root = json(&r);
    CHECK(strcmp(string(root, "main_nic"), "ethernet") == 0);
    CHECK(strcmp(string(root, "secondary_nic"), "wifi") == 0);
    CHECK(strcmp(string(root, "main_auth"), "windows") == 0);
    CHECK(strcmp(string(root, "secondary_auth"), "mobile") == 0);
    CHECK(strcmp(string(na_json_get(root, "auth"), "ethernet"), "windows") == 0);
    CHECK(strcmp(string(na_json_get(root, "auth"), "wifi"), "mobile") == 0);
    CHECK(!flag(root, "reinit_pending"));
    CHECK(f.app->engine.flow.platform_uses_dynamic != NULL && !f.app->engine.flow.platform_uses_dynamic());
    na_json_free(root);

    /* No-op POST does not write sessions.json. */
    p3_post(f.server, "/api/sessions/config", "{\"main_nic\":\"ethernet\"}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(!flag(root, "changed") && !flag(root, "reinit_pending"));
    na_json_free(root);
    uint64_t fsz = 0, fmtime = 0;
    CHECK(!na_pf_file_info("p3-sessions-dir\\sessions.json", &fsz, &fmtime));

    /* Invalid values rejected with 400. */
    p3_post(f.server, "/api/sessions/config", "{\"main_nic\":\"bluetooth\"}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/sessions/config", "{\"auth\":{\"wifi\":\"linux\"}}", &r);
    CHECK(r.status == 400);

    /* Foolproof swap: set wifi=windows when ethernet=windows -> ethernet auto-flips to mobile. */
    p3_post(f.server, "/api/sessions/config", "{\"auth\":{\"wifi\":\"windows\"}}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(flag(root, "changed") && flag(root, "swapped") && flag(root, "reinit_pending"));
    CHECK(strlen(string(root, "swap_message")) > 0);
    CHECK(strcmp(string(na_json_get(root, "auth"), "ethernet"), "mobile") == 0);
    CHECK(strcmp(string(na_json_get(root, "auth"), "wifi"), "windows") == 0);
    CHECK(strcmp(string(root, "main_auth"), "mobile") == 0);
    na_json_free(root);

    /* While reinit_pending is true, mutation endpoints return 409. */
    p3_post(f.server, "/api/connect", "{}", &r);
    CHECK(r.status == 409);
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":true}", &r);
    CHECK(r.status == 409);
    p3_post(f.server, "/api/proxy/settings", "{\"mode\":\"global\"}", &r);
    CHECK(r.status == 409);

    /* Tick applies reinit: main engine (ethernet) now uses mobile dynamic channel. */
    na_web_tick(f.app);
    CHECK(!f.app->session_reinit_pending);
    CHECK(f.app->engine.flow.platform_uses_dynamic != NULL && f.app->engine.flow.platform_uses_dynamic());

    /* Switch main_nic to wifi: main_auth becomes windows (static) and wifi/status reflects nic=ethernet, auth=mobile. */
    p3_post(f.server, "/api/sessions/config", "{\"main_nic\":\"wifi\"}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(flag(root, "changed") && !flag(root, "swapped") && flag(root, "reinit_pending"));
    CHECK(strcmp(string(root, "main_nic"), "wifi") == 0);
    CHECK(strcmp(string(root, "secondary_nic"), "ethernet") == 0);
    CHECK(strcmp(string(root, "main_auth"), "windows") == 0);
    na_json_free(root);

    na_web_tick(f.app);
    CHECK(!f.app->session_reinit_pending);
    CHECK(f.app->engine.flow.platform_uses_dynamic != NULL && !f.app->engine.flow.platform_uses_dynamic());
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(strcmp(string(root, "nic"), "ethernet") == 0);
    CHECK(strcmp(string(root, "auth"), "mobile") == 0);
    na_json_free(root);

    /* Verify persistence across reload. */
    close_fixture(&f);
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/sessions/config"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(strcmp(string(root, "main_nic"), "wifi") == 0);
    CHECK(strcmp(string(na_json_get(root, "auth"), "ethernet"), "mobile") == 0);
    CHECK(strcmp(string(na_json_get(root, "auth"), "wifi"), "windows") == 0);
    na_json_free(root);

    close_fixture(&f);
    remove("p3-sessions-dir\\sessions.json");
    remove("p3-sessions-dir\\config.json");
    RemoveDirectoryA("p3-sessions-dir");
}

static unsigned resolve_interface_42(void* ctx, const char* mac, const char* ipv4)
{
    (void)ctx;
    CHECK(strcmp(mac, "aabbccddeeff") == 0 && strcmp(ipv4, "192.0.2.42") == 0);
    return 42;
}

static void shutdown_protection(void)
{
    CreateDirectoryA("p3-shutdown-dir", NULL);
    remove("p3-shutdown-dir\\session.json");
    remove("p3-shutdown-dir\\session-wifi.json");
    remove("p3-shutdown-dir\\config.json");

    struct fixture f = {0};
    struct response r;
    const char* cfg = "{\"log_lv\":0,\"username\":\"u\",\"password\":\"p\",\"portal\":\"" LOCAL "\",\"portal_port\":1234}";
    snprintf(f.config, sizeof(f.config), "p3-shutdown-dir\\config.json");
    CHECK(na_pf_file_replace(f.config, cfg, strlen(cfg)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.transport = na_default_transport;
    f.transport.ctx = &f.fake;
    f.transport.get = fake_get;
    f.transport.get_bound = fake_get_bound;
    f.transport.post = fake_term;
    f.transport.udp = capture_rn;
    static const na_link_t link = {
        .ipv4 = "192.0.2.42", .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 42
    };
    const na_flow_t flow = {
        .transport = &f.transport, .clock = clock_ms, .clock_ctx = &f.fake,
        .link = &link, .link_ctx = &f.fake, .resolve_interface = resolve_interface_42,
        .rn_host = LOCAL, .rn_port = 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = 80};
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    /* Invalid JSON body rejected with 400. */
    p3_post(f.server, "/api/shutdown", "{invalid", &r);
    CHECK(r.status == 400);

    p3_exchange(f.server, GET("/api/shutdown/status"), &r);
    CHECK(r.status == 200);
    na_json_t* root = json(&r);
    CHECK(strcmp(string(root, "state"), "idle") == 0);
    CHECK(!flag(root, "exit_requested"));
    CHECK(number(root, "pid") > 0);
    na_json_free(root);

    /* Prepare both an active main session AND a residual secondary session file (session-wifi.json). */
    na_session_t sess = {0};
    snprintf(sess.ticket, sizeof(sess.ticket), "%s", TICKET);
    sess.portal_base = (na_url_t){.host = LOCAL, .port = 1234, .target = "/portal"};
    sess.term = (na_url_t){.host = LOCAL, .port = 1234, .target = "/term"};
    sess.keep = (na_url_t){.host = LOCAL, .port = 1234, .target = "/keep"};
    sess.state = (na_url_t){.host = LOCAL, .port = 1234, .target = "/state"};
    sess.link = link;
    f.app->engine.session = sess;
    f.app->engine.status = NA_ENGINE_ONLINE;

    char sec_path[1100];
    snprintf(sec_path, sizeof(sec_path), "%s", f.app->session_path);
    char* slash = strrchr(sec_path, '\\');
    CHECK(slash != NULL);
    snprintf(slash + 1, sizeof(sec_path) - (size_t)(slash + 1 - sec_path), "session-wifi.json");
    CHECK(na_session_store_write(sec_path, &sess, &f.app->active));

    f.fake.term_status = 500;

    p3_post(f.server, "/api/shutdown", "{}", &r);
    CHECK(r.status == 202);
    root = json(&r);
    CHECK(strcmp(string(root, "state"), "running") == 0);
    na_json_free(root);

    /* Mutation endpoints rejected with 409 during shutdown. */
    p3_post(f.server, "/api/connect", "{}", &r);
    CHECK(r.status == 409);
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":true}", &r);
    CHECK(r.status == 409);
    p3_post(f.server, "/api/proxy/settings", "{\"mode\":\"global\"}", &r);
    CHECK(r.status == 409);
    p3_post(f.server, "/api/v2/config", "{}", &r);
    CHECK(r.status == 409);

    /* 1st shutdown attempt: both main and secondary logout fail -> ok == false. */
    na_web_tick(f.app);
    p3_exchange(f.server, GET("/api/shutdown/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(strcmp(string(root, "state"), "done") == 0);
    CHECK(!flag(root, "ok"));
    CHECK(!flag(root, "main_logout_ok"));
    CHECK(!flag(root, "secondary_logout_ok"));
    CHECK(f.fake.terms >= 2);
    na_json_free(root);

    /* 2nd shutdown attempt while portal still refuses TERM: secondary must NOT fake-succeed (#2). */
    const unsigned terms_after_first = f.fake.terms;
    p3_post(f.server, "/api/shutdown", "{}", &r);
    CHECK(r.status == 202);
    na_web_tick(f.app);
    p3_exchange(f.server, GET("/api/shutdown/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(strcmp(string(root, "state"), "done") == 0);
    CHECK(!flag(root, "ok"));
    CHECK(!flag(root, "main_logout_ok"));
    CHECK(!flag(root, "secondary_logout_ok"));
    CHECK(f.fake.terms > terms_after_first);
    na_json_free(root);

    /* 3rd shutdown attempt with portal now confirming TERM -> both main & secondary succeed. */
    const unsigned terms_after_second = f.fake.terms;
    f.fake.term_status = 200;
    p3_post(f.server, "/api/shutdown", "{}", &r);
    CHECK(r.status == 202);
    na_web_tick(f.app);
    p3_exchange(f.server, GET("/api/shutdown/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(strcmp(string(root, "state"), "done") == 0);
    CHECK(flag(root, "ok"));
    CHECK(flag(root, "system_proxy_closed"));
    CHECK(flag(root, "tun_closed"));
    CHECK(flag(root, "mihomo_stopped"));
    CHECK(flag(root, "main_logout_ok"));
    CHECK(flag(root, "secondary_logout_ok"));
    CHECK(!flag(root, "exit_requested"));
    CHECK(f.fake.terms > terms_after_second);
    na_json_free(root);

    /* Cancel resets shutdown state when exit has not been confirmed. */
    p3_post(f.server, "/api/shutdown", "{\"cancel\":true}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(strcmp(string(root, "state"), "idle") == 0);
    na_json_free(root);

    /* Simulate HTTP pumping by the transport during a slow TERM. */
    f.app->active.enabled = true;
    f.app->engine.session = sess;
    f.fake.cancel_during_term = f.server;
    p3_post(f.server, "/api/shutdown", "{\"exit\":true}", &r);
    CHECK(r.status == 202);
    na_web_tick(f.app);
    CHECK(!f.fake.cancel_during_term && f.app->shutdown_state == NA_SHUTDOWN_NONE && !f.app->exit_requested);

    /* Cancellation while the cleanup is queued must win over the original exit. */
    p3_post(f.server, "/api/shutdown", "{\"exit\":true}", &r);
    CHECK(r.status == 202);
    p3_post(f.server, "/api/shutdown", "{\"cancel\":true}", &r);
    CHECK(r.status == 200 || r.status == 202);
    na_web_tick(f.app);
    CHECK(f.app->shutdown_state == NA_SHUTDOWN_NONE && !f.app->exit_requested);
    p3_post(f.server, "/api/connect", "{}", &r);
    CHECK(r.status == 204);

    /* Full shutdown + exit confirmation sets exit_requested. */
    p3_post(f.server, "/api/shutdown", "{\"exit\":false}", &r);
    CHECK(r.status == 202);
    na_web_tick(f.app);
    p3_post(f.server, "/api/shutdown", "{\"exit\":true}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(flag(root, "exit_requested"));
    na_json_free(root);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);
    remove(sec_path);
    remove("p3-shutdown-dir\\session.json");
    remove("p3-shutdown-dir\\session-wifi.json");
    remove("p3-shutdown-dir\\config.json");
    RemoveDirectoryA("p3-shutdown-dir");
}

static void proxy_remap_delay(void)
{
    /* Build a >512 node delay payload (700 nodes) including escaped quotes and mixed prefixes. */
    const size_t cap = 64u * 1024u;
    char* big = malloc(cap);
    CHECK(big != NULL);
    size_t pos = 0;
    big[pos++] = '{';
    for (int i = 0; i < 700; ++i) {
        if (i > 0) big[pos++] = ',';
        int n;
        if (i == 0) {
            n = snprintf(big + pos, cap - pos, "\"[E] HK \\\"Node\\\" %d\":%d", i, 42);
        } else if (i == 699) {
            n = snprintf(big + pos, cap - pos, "\"Plain-%d\":%d", i, 88);
        } else {
            n = snprintf(big + pos, cap - pos, "\"[E] Node-%d\":%d", i, i + 10);
        }
        CHECK(n > 0 && pos + (size_t)n < cap - 2);
        pos += (size_t)n;
    }
    big[pos++] = '}';
    big[pos] = '\0';

    char* out = na_proxy_remap_delay_keys(big, "[E] ");
    CHECK(out != NULL);
    CHECK(strstr(out, "\"HK \\\"Node\\\" 0\":42") != NULL);
    CHECK(strstr(out, "\"Node-600\":610") != NULL);
    CHECK(strstr(out, "\"Plain-699\":88") != NULL);
    CHECK(strstr(out, "\"[E] ") == NULL);
    free(out);
    free(big);

    /* Empty object and malformed JSON edge cases. */
    out = na_proxy_remap_delay_keys(" { } ", "[W] ");
    CHECK(out != NULL && strcmp(out, "{}") == 0);
    free(out);
    CHECK(na_proxy_remap_delay_keys("{bad", "[E] ") == NULL);
    CHECK(na_proxy_remap_delay_keys("[]", "[E] ") == NULL);
}

static void auto_auth_api(void)
{
    CreateDirectoryA("p3-auto-auth-dir", NULL);
    remove("p3-auto-auth-dir\\sessions.json");
    remove("p3-auto-auth-dir\\session.json");
    remove("p3-auto-auth-dir\\config.json");

    struct fixture f = {0};
    struct response r;
    const char* cfg =
        "{\"revision\":1,\"log_lv\":0,\"enabled\":true,\"auto_auth\":false,"
        "\"portal\":\"" LOCAL "\",\"portal_port\":1234,"
        "\"selected_account_id\":\"a\",\"accounts\":[{\"id\":\"a\",\"username\":\"u\",\"password\":\"p\"}]}";
    snprintf(f.config, sizeof(f.config), "p3-auto-auth-dir\\config.json");
    CHECK(na_pf_file_replace(f.config, cfg, strlen(cfg)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.transport = na_default_transport;
    f.transport.ctx = &f.fake;
    f.transport.get = fake_get;
    f.transport.get_bound = fake_get_bound;
    f.transport.udp = capture_rn;
    f.fake.code = 204;
    static const na_link_t link = {
        .ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 77
    };
    const na_flow_t flow = {
        .transport = &f.transport, .clock = clock_ms, .clock_ctx = &f.fake,
        .link = &link, .link_ctx = &f.fake, .resolve_interface = resolve_interface,
        .rn_host = LOCAL, .rn_port = 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = 80};
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    /* 1) Startup with enabled=true, auto_auth=false does NOT auto-connect. */
    CHECK(f.app->active.enabled && !f.app->active.auto_auth);
    CHECK(f.app->engine.pending == NA_COMMAND_NONE);
    na_web_tick(f.app);
    CHECK(f.app->engine.status == NA_ENGINE_IDLE && f.fake.probes == 0);

    /* 2) Manual /api/connect IS allowed when enabled=true, auto_auth=false (OPEN path). */
    post_empty(&f, "/api/connect", "{}", &r);
    na_web_tick(f.app);
    CHECK(f.app->engine.status == NA_ENGINE_OPEN && f.fake.probes == 1);
    f.fake.now += 60000;
    na_web_tick(f.app);
    CHECK(f.app->engine.status == NA_ENGINE_OPEN && f.fake.probes == 1);

    /* 2b) Manual /api/connect full auth -> ONLINE, and manual /api/restartAuth -> ONLINE (gen 2). */
    struct cleanup_fake auth_mock = {
        .term_io = NA_HTTP_RECEIVED, .term_status = 200, .term_code_valid = true, .term_code = 0
    };
    na_transport_t auth_tr;
    bind_cleanup_mock(&f, &auth_mock, &auth_tr);
    post_empty(&f, "/api/connect", "{}", &r);
    na_web_tick(f.app);
    CHECK(f.app->engine.status == NA_ENGINE_ONLINE && f.app->engine.generation == 1 && auth_mock.auth_calls == 1);

    post_empty(&f, "/api/restartAuth", "{}", &r);
    na_web_tick(f.app);
    CHECK(f.app->engine.status == NA_ENGINE_ONLINE && f.app->engine.generation == 2 &&
          auth_mock.term_calls == 1 && auth_mock.auth_calls == 2);

    /* 3) Apply config with auto_auth=false disconnects and does NOT auto-connect. */
    p3_post(f.server, "/api/v2/config",
            "{\"revision\":1,\"account_id\":\"a\",\"set\":{\"enabled\":true,\"auto_auth\":false},"
            "\"account_set\":{},\"password_action\":\"keep\"}", &r);
    CHECK(r.status == 200);
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    na_web_tick(f.app);
    CHECK(f.app->engine.status == NA_ENGINE_IDLE && auth_mock.term_calls == 2 && auth_mock.auth_calls == 2);

    /* 4) Session reinit with auto_auth=false does NOT auto-connect. */
    p3_post(f.server, "/api/sessions/config", "{\"main_nic\":\"wifi\"}", &r);
    CHECK(r.status == 200);
    na_web_tick(f.app);
    CHECK(!f.app->session_reinit_pending && f.app->engine.status == NA_ENGINE_IDLE && auth_mock.auth_calls == 2);

    /* 5) Disabling enabled (even with auto_auth=true) still blocks manual /api/connect and /api/restartAuth with 409. */
    p3_post(f.server, "/api/v2/config",
            "{\"revision\":2,\"account_id\":\"a\",\"set\":{\"enabled\":false,\"auto_auth\":true},"
            "\"account_set\":{},\"password_action\":\"keep\"}", &r);
    CHECK(r.status == 200);
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    na_web_tick(f.app);
    CHECK(!f.app->active.enabled && f.app->active.auto_auth && f.app->engine.status == NA_ENGINE_IDLE);
    p3_post(f.server, "/api/connect", "{}", &r);
    CHECK(r.status == 409 && strstr(r.body, "认证已停用") != NULL);
    p3_post(f.server, "/api/restartAuth", "{}", &r);
    CHECK(r.status == 409 && strstr(r.body, "认证已停用") != NULL);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);
    remove("p3-auto-auth-dir\\sessions.json");
    remove("p3-auto-auth-dir\\session.json");
    remove("p3-auto-auth-dir\\config.json");
    RemoveDirectoryA("p3-auto-auth-dir");
}

static bool mock_wifi_select_link(void* ctx, const char* advertised_ipv4, na_link_t* out)
{
    (void)advertised_ipv4;
    const bool* up = (const bool*)ctx;
    if (up != NULL && !*up) return false;
    *out = (na_link_t){
        .ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3-wifi", .interface_index = 77
    };
    return true;
}

static void wifi_gates(void)
{
    CreateDirectoryA("p3-wifi-gates-dir", NULL);
    remove("p3-wifi-gates-dir\\sessions.json");
    remove("p3-wifi-gates-dir\\wifi.json");
    remove("p3-wifi-gates-dir\\session.json");
    remove("p3-wifi-gates-dir\\session-wifi.json");
    remove("p3-wifi-gates-dir\\config.json");

    /* Pre-seed sessions.json so secondary (wifi) uses Windows static AES compatible with cleanup_fake. */
    const char* sess_cfg = "{\"main_nic\":\"ethernet\",\"auth\":{\"ethernet\":\"mobile\",\"wifi\":\"windows\"}}\n";
    CHECK(na_pf_file_replace("p3-wifi-gates-dir\\sessions.json", sess_cfg, strlen(sess_cfg)));
    /* Pre-seed wifi.json enabled=true. */
    const char* wifi_cfg = "{\"enabled\":true,\"client_id\":\"wifi-cid-test\"}\n";
    CHECK(na_pf_file_replace("p3-wifi-gates-dir\\wifi.json", wifi_cfg, strlen(wifi_cfg)));

    struct fixture f = {0};
    struct response r;
    const char* cfg =
        "{\"revision\":1,\"log_lv\":0,\"enabled\":false,\"auto_auth\":true,"
        "\"selected_account_id\":\"a\",\"accounts\":[{\"id\":\"a\",\"username\":\"u\",\"password\":\"p\","
        "\"portal\":\"" LOCAL "\",\"portal_port\":1234}]}";
    snprintf(f.config, sizeof(f.config), "p3-wifi-gates-dir\\config.json");
    CHECK(na_pf_file_replace(f.config, cfg, strlen(cfg)));

    struct cleanup_fake mock = {
        .term_io = NA_HTTP_RECEIVED, .term_status = 200, .term_code_valid = true, .term_code = 0
    };
    bool wifi_link_up = true;
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.transport = na_default_transport;
    f.transport.ctx = &mock;
    f.transport.get = NULL;
    f.transport.get_bound = cleanup_fake_get_bound;
    f.transport.post = cleanup_fake_post;
    f.transport.udp = cleanup_fake_udp;
    static const na_link_t link = {
        .ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 77
    };
    const na_flow_t flow = {
        .transport = &f.transport, .clock = clock_ms, .clock_ctx = &f.fake,
        .link = &link, .link_ctx = &f.fake, .resolve_interface = resolve_interface_42,
        .rn_host = LOCAL, .rn_port = 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = 80};
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL);
    f.app->wifi_select_link = mock_wifi_select_link;
    f.app->wifi_link_ctx = &wifi_link_up;
    CHECK(na_web_init(f.app, f.server, f.config, &flow, &probe));

    /* 1) Global enabled=false: wifi init stays uninited, and /api/wifi/command connect/reauth -> 409. */
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    CHECK(r.status == 200);
    na_json_t* root = json(&r);
    CHECK(flag(root, "enabled") && flag(root, "link_up") && !flag(root, "inited"));
    na_json_free(root);

    p3_post(f.server, "/api/wifi/command", "{\"command\":\"connect\"}", &r);
    CHECK(r.status == 409 && strstr(r.body, "认证已停用") != NULL);
    p3_post(f.server, "/api/wifi/command", "{\"command\":\"reauth\"}", &r);
    CHECK(r.status == 409 && strstr(r.body, "认证已停用") != NULL);
    CHECK(mock.probe_calls == 0 && mock.auth_calls == 0);

    const char* invalid_switches[] = {"", "{}", "[]", "{", "{\"enabled\":\"false\"}", "{\"enabled\":0}"};
    for (size_t i = 0; i < sizeof invalid_switches / sizeof *invalid_switches; ++i) {
        p3_post(f.server, "/api/wifi/enable", invalid_switches[i], &r);
        CHECK(r.status == 400);
    }
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(flag(root, "enabled"));
    na_json_free(root);

    /* 2) Toggling /api/wifi/enable on while global enabled=false does NOT call wifi_begin. */
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":false}", &r);
    CHECK(r.status == 200);
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":true}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(flag(root, "enabled") && !flag(root, "inited"));
    na_json_free(root);
    na_web_tick(f.app);
    CHECK(mock.probe_calls == 0 && mock.auth_calls == 0);

    /* 3) Apply enabled=true, auto_auth=false: secondary does NOT auto-start, nor on enable toggle. */
    p3_post(f.server, "/api/v2/config",
            "{\"revision\":1,\"account_id\":\"a\",\"set\":{\"enabled\":true,\"auto_auth\":false},"
            "\"account_set\":{},\"password_action\":\"keep\"}", &r);
    CHECK(r.status == 200);
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    na_web_tick(f.app);
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(flag(root, "enabled") && !flag(root, "inited"));
    na_json_free(root);

    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":false}", &r);
    CHECK(r.status == 200);
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":true}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(flag(root, "enabled") && !flag(root, "inited"));
    na_json_free(root);
    na_web_tick(f.app);
    CHECK(mock.probe_calls == 0 && mock.auth_calls == 0);

    /* 4) Manual /api/wifi/command connect/reauth works when enabled=true, auto_auth=false. */
    p3_post(f.server, "/api/wifi/command", "{\"command\":\"connect\"}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(flag(root, "enabled") && flag(root, "inited"));
    na_json_free(root);
    na_web_tick(f.app);
    CHECK(mock.auth_calls == 1);
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(flag(root, "online"));
    na_json_free(root);

    p3_post(f.server, "/api/wifi/command", "{\"command\":\"reauth\"}", &r);
    CHECK(r.status == 200);
    na_web_tick(f.app);
    CHECK(mock.term_calls == 1 && mock.auth_calls == 2);

    /* 5) Apply enabled=false, auto_auth=true stops & logs out running secondary session! */
    p3_post(f.server, "/api/v2/config",
            "{\"revision\":2,\"account_id\":\"a\",\"set\":{\"enabled\":false,\"auto_auth\":true},"
            "\"account_set\":{},\"password_action\":\"keep\"}", &r);
    CHECK(r.status == 200);
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    na_web_tick(f.app);
    CHECK(mock.term_calls == 2);
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(flag(root, "enabled") && !flag(root, "inited") && !flag(root, "online"));
    na_json_free(root);
    /* Further ticks do not probe or auth; command connect returns 409. */
    f.fake.now += 60000;
    na_web_tick(f.app);
    CHECK(mock.auth_calls == 2);
    p3_post(f.server, "/api/wifi/command", "{\"command\":\"connect\"}", &r);
    CHECK(r.status == 409);

    /* 6) Apply enabled=true, auto_auth=true automatically brings up secondary session when link_up & !inited. */
    p3_post(f.server, "/api/v2/config",
            "{\"revision\":3,\"account_id\":\"a\",\"set\":{\"enabled\":true,\"auto_auth\":true},"
            "\"account_set\":{},\"password_action\":\"keep\"}", &r);
    CHECK(r.status == 200);
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    na_web_tick(f.app); /* apply_pending triggers wifi_begin -> inited=true (and runs main engine step) */
    const unsigned auths_after_apply = mock.auth_calls;
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(flag(root, "inited") && !flag(root, "online"));
    na_json_free(root);
    na_web_tick(f.app); /* na_wifi_tick executes secondary CONNECT */
    CHECK(mock.auth_calls == auths_after_apply + 1);
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(flag(root, "online"));
    na_json_free(root);

    /* Switch from A to B with an active secondary. Never attach A's ticket to B. */
    const unsigned before_switch = mock.term_calls;
    p3_post(f.server, "/api/v2/config",
        "{\"api_version\":2,\"revision\":4,\"selected_account_id\":\"b\",\"config\":{"
        "\"auto_auth\":false,\"accounts\":[{\"id\":\"a\"},{\"id\":\"b\",\"username\":\"user-b\","
        "\"password\":\"test-only\",\"portal\":\"" LOCAL "\",\"portal_port\":1234}]}}", &r);
    CHECK(r.status == 200);
    mock.term_io = NA_HTTP_TIMEOUT;
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    na_web_tick(f.app);
    CHECK(strcmp(f.app->active.selected_account_id, "a") == 0 && mock.term_calls > before_switch);
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(flag(root, "online"));
    na_json_free(root);
    mock.term_io = NA_HTTP_RECEIVED;
    const unsigned before_retry = mock.term_calls;
    post_empty(&f, "/api/applyConfigs", "{\"apply\":true}", &r);
    na_web_tick(f.app);
    CHECK(strcmp(f.app->active.selected_account_id, "b") == 0 && mock.term_calls > before_retry);
    CHECK(GetFileAttributesA("p3-wifi-gates-dir\\session-wifi.json") == INVALID_FILE_ATTRIBUTES);
    p3_exchange(f.server, GET("/api/wifi/status"), &r);
    root = json(&r);
    CHECK(!flag(root, "online"));
    na_json_free(root);
    p3_post(f.server, "/api/wifi/command", "{\"command\":\"connect\"}", &r);
    CHECK(r.status == 200);
    na_web_tick(f.app);
    const unsigned before_disable = mock.term_calls;

    /* 7) wifi_cleanup_step gate: if global enabled flips false before cleanup finishes, do NOT enqueue CONNECT. */
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":false}", &r);
    CHECK(r.status == 200);
    CHECK(mock.term_calls == before_disable);
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":true}", &r);
    CHECK(r.status == 409);
    na_web_tick(f.app);
    CHECK(mock.term_calls == before_disable + 1);
    f.app->active.auto_auth = true;
    struct na_config wifi_disk = f.app->active;
    strcpy(wifi_disk.client_id, "wifi-cid-test");
    const na_session_t leftover = leftover_session();
    CHECK(na_session_store_write("p3-wifi-gates-dir\\session-wifi.json", &leftover, &wifi_disk));
    p3_post(f.server, "/api/wifi/enable", "{\"enabled\":true}", &r);
    CHECK(r.status == 200);
    const unsigned auths_before_cleanup = mock.auth_calls;
    const unsigned terms_before_cleanup = mock.term_calls;
    f.app->active.enabled = false;
    na_web_tick(f.app);
    CHECK(mock.term_calls == terms_before_cleanup + 1);
    CHECK(mock.auth_calls == auths_before_cleanup);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);
    remove("p3-wifi-gates-dir\\sessions.json");
    remove("p3-wifi-gates-dir\\wifi.json");
    remove("p3-wifi-gates-dir\\session.json");
    remove("p3-wifi-gates-dir\\session-wifi.json");
    remove("p3-wifi-gates-dir\\config.json");
    RemoveDirectoryA("p3-wifi-gates-dir");
}

static void proxy_defaults(void)
{
    CreateDirectoryA("p3-proxy-def-dir", NULL);
    remove("p3-proxy-def-dir\\proxy.json");
    remove("p3-proxy-def-dir\\config.json");

    struct fixture f = {0};
    struct response r;
    const char* cfg = "{\"log_lv\":0,\"enabled\":false}";
    snprintf(f.config, sizeof(f.config), "p3-proxy-def-dir\\config.json");
    CHECK(na_pf_file_replace(f.config, cfg, strlen(cfg)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.transport = na_default_transport;
    f.transport.ctx = &f.fake;
    f.transport.get = fake_get;
    f.transport.get_bound = fake_get_bound;
    f.transport.udp = capture_rn;
    static const na_link_t link = {
        .ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 77
    };
    const na_flow_t flow = {
        .transport = &f.transport, .clock = clock_ms, .clock_ctx = &f.fake,
        .link = &link, .link_ctx = &f.fake, .resolve_interface = resolve_interface,
        .rn_host = LOCAL, .rn_port = 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = 80};
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    /* 1) Without proxy.json, network_proxy and link_aggregation must default to false. */
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    na_json_t* root = json(&r);
    CHECK(!flag(root, "network_proxy"));
    CHECK(!flag(root, "link_aggregation"));
    CHECK(!flag(root, "enabled"));
    CHECK(!flag(root, "running"));
    CHECK(!flag(root, "system_proxy"));
    CHECK(!flag(root, "tun"));
    na_json_free(root);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    /* 2) Existing proxy.json = {} (missing network_proxy) -> network_proxy defaults to false. */
    CHECK(na_pf_file_replace("p3-proxy-def-dir\\proxy.json", "{}\n", 3));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(!flag(root, "network_proxy") && !flag(root, "link_aggregation") && !flag(root, "enabled"));
    na_json_free(root);
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    /* 3) Existing proxy.json with only link_aggregation=true (missing network_proxy) -> network_proxy stays false. */
    const char* la_only = "{\"link_aggregation\":true}\n";
    CHECK(na_pf_file_replace("p3-proxy-def-dir\\proxy.json", la_only, strlen(la_only)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(!flag(root, "network_proxy") && flag(root, "link_aggregation") && flag(root, "enabled"));
    na_json_free(root);
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    remove("p3-proxy-def-dir\\proxy.json");
    remove("p3-proxy-def-dir\\config.json");
    RemoveDirectoryA("p3-proxy-def-dir");
}

static size_t json_array_len(const na_json_t* arr)
{
    size_t n = 0;
    while (na_json_at(arr, n) != NULL) ++n;
    return n;
}

#define ROUTING_PREFIX \
    "\nrules:\n" \
    "  - NETWORK,tcp,na-mode\n" \
    "  - NETWORK,udp,na-mode\n"

static void proxy_bypass_processes(void)
{
    CreateDirectoryA("p3-proxy-bp-dir", NULL);
    remove("p3-proxy-bp-dir\\proxy.json");
    remove("p3-proxy-bp-dir\\bypass_processes.txt");
    remove("p3-proxy-bp-dir\\rules.txt");
    remove("p3-proxy-bp-dir\\config.json");

    struct fixture f = {0};
    struct response r;
    const char* cfg = "{\"log_lv\":0,\"enabled\":false,\"portal\":\"175.12.104.1\"}";
    snprintf(f.config, sizeof(f.config), "p3-proxy-bp-dir\\config.json");
    CHECK(na_pf_file_replace(f.config, cfg, strlen(cfg)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.transport = na_default_transport;
    f.transport.ctx = &f.fake;
    f.transport.get = fake_get;
    f.transport.get_bound = fake_get_bound;
    f.transport.udp = capture_rn;
    static const na_link_t link = {
        .ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 77
    };
    const na_flow_t flow = {
        .transport = &f.transport, .clock = clock_ms, .clock_ctx = &f.fake,
        .link = &link, .link_ctx = &f.fake, .resolve_interface = resolve_interface,
        .rn_host = LOCAL, .rn_port = 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = 80};
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    /* 1) Missing bypass_processes.txt & proxy.json -> empty list (no hardcoded defaults). */
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    na_json_t* root = json(&r);
    const na_json_t* bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 0);
    na_json_free(root);
    CHECK(GetFileAttributesA("p3-proxy-bp-dir\\bypass_processes.txt") == INVALID_FILE_ATTRIBUTES);

    /* 2) Load bypass_processes.txt with UTF-8 BOM, # comments, blank lines, CRLF/LF, dups, invalid & pure wildcard lines. */
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    const char* txt_content =
        "\xEF\xBB\xBF# comment line\r\n"
        "   # indented comment\n"
        "\r\n"
        "  OneThingPcLite.exe  \r\n"
        "onethingpclite.exe\n"
        "*\r\n"
        "?*\n"
        "bad,name.exe\n"
        "C:\\evil.exe\n"
        "a'b.exe\n"
        "worker?.exe\r\n"
        "plugin_*.exe\n";
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\bypass_processes.txt", txt_content, strlen(txt_content)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 4);
    CHECK(strcmp(na_json_str(na_json_at(bp, 0)), "OneThingPcLite.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 1)), "a'b.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 2)), "worker?.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 3)), "plugin_*.exe") == 0);
    na_json_free(root);

    /* 3) Process bypass follows portal and LAN protection even without rules.txt.
     *    It still wins over conflicting subscription rules. */
    const char* sample_sub =
        "rules:\n"
        "  - PROCESS-NAME,OneThingPcLite.exe,PROXY\n"
        "  - DOMAIN-SUFFIX,example.com,PROXY\n"
        "  - MATCH,PROXY\n";
    char err[256] = {0};
    char* yaml = na_proxy_build_config_for_test(f.app->proxy, true, true, true, "Ethernet", "Wi-Fi",
                                                sample_sub, err, sizeof err);
    CHECK(yaml != NULL);
    CHECK(strstr(yaml, "\nfind-process-mode: strict\n") != NULL);
    const char* rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    const char* p_ot = strstr(rules_pos, "  - 'PROCESS-NAME,OneThingPcLite.exe,DIRECT'\n");
    const char* p_quote = strstr(rules_pos, "  - 'PROCESS-NAME,a''b.exe,DIRECT'\n");
    const char* p_q = strstr(rules_pos, "  - 'PROCESS-NAME-WILDCARD,worker?.exe,DIRECT'\n");
    const char* p_wc = strstr(rules_pos, "  - 'PROCESS-NAME-WILDCARD,plugin_*.exe,DIRECT'\n");
    const char* p_portal = strstr(rules_pos, "  - IP-CIDR,175.12.104.1/32,DIRECT,no-resolve\n");
    const char* p_sub_conflict = strstr(rules_pos, "  - 'PROCESS-NAME,OneThingPcLite.exe,proxy-select'\n");
    const char* p_sub = strstr(rules_pos, "DOMAIN-SUFFIX,example.com,proxy-select");
    CHECK(p_ot != NULL && p_quote != NULL && p_q != NULL && p_wc != NULL);
    CHECK(p_portal != NULL && p_sub_conflict != NULL && p_sub != NULL);
    const char* p_lan = strstr(rules_pos, "IP-CIDR,100.64.0.0/10,DIRECT,no-resolve");
    CHECK(p_portal == rules_pos + strlen(ROUTING_PREFIX));
    CHECK(p_lan && p_portal < p_lan && p_lan < p_ot && p_ot < p_quote && p_quote < p_q &&
          p_q < p_wc && p_wc < p_sub_conflict && p_sub_conflict < p_sub);
    free(yaml);

    /* Aggregation alone must not activate the user process bypass list.
     * Service-specific AND rules may include a process predicate. */
    yaml = na_proxy_build_config_for_test(f.app->proxy, true, false, true, "Ethernet", "Wi-Fi",
                                          sample_sub, err, sizeof err);
    CHECK(yaml != NULL);
    CHECK(strstr(yaml, "\nfind-process-mode: strict\n") != NULL);
    CHECK(!strstr(yaml, "  - 'PROCESS-NAME,") && !strstr(yaml, "  - 'PROCESS-NAME-WILDCARD,"));
    CHECK(strstr(yaml, "(NETWORK,udp),(DST-PORT,3544),(PROCESS-NAME,svchost.exe))"));
    CHECK(strstr(yaml, "MATCH,dual-direct") != NULL);
    free(yaml);

    /* 5) POST /api/proxy/settings: trim, drop empty, case-insensitive deduplicate, single-quote + wildcards. */
    p3_post(f.server, "/api/proxy/settings",
            "{\"bypass_processes\":[\"  OneThingPcLite.exe  \",\"\",\"   \",\"onethingpclite.exe\","
            "\"a'*.exe\",\"worker?.exe\",\"CustomApp.exe\"]}", &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 4);
    CHECK(strcmp(na_json_str(na_json_at(bp, 0)), "OneThingPcLite.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 1)), "a'*.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 2)), "worker?.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 3)), "CustomApp.exe") == 0);
    na_json_free(root);

    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, false, "Ethernet", NULL,
                                          NULL, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    const char* p_qw = strstr(rules_pos, "  - 'PROCESS-NAME-WILDCARD,a''*.exe,DIRECT'\n");
    p_q = strstr(rules_pos, "  - 'PROCESS-NAME-WILDCARD,worker?.exe,DIRECT'\n");
    const char* p_c = strstr(rules_pos, "  - 'PROCESS-NAME,CustomApp.exe,DIRECT'\n");
    p_portal = strstr(rules_pos, "  - IP-CIDR,175.12.104.1/32,DIRECT,no-resolve\n");
    CHECK(p_qw != NULL && p_q != NULL && p_c != NULL && p_portal != NULL);
    CHECK(p_portal < p_qw && p_qw < p_q && p_q < p_c);
    free(yaml);

    /* 6) Validation: invalid types / chars / pure wildcards / leading # / length / count -> 400. */
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":\"not-an-array\"}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":null}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"ok.exe\",123]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"bad,name.exe\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"C:\\\\bad.exe\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"sub/bad.exe\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"line1\\nline2.exe\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"#comment.exe\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"*\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"?\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"?*\"]}", &r);
    CHECK(r.status == 400);
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"*?*\"]}", &r);
    CHECK(r.status == 400);

    /* 129-char name -> 400; 128-char name -> 200. */
    char body_len[512];
    char name129[130];
    memset(name129, 'a', 129);
    name129[129] = '\0';
    snprintf(body_len, sizeof body_len, "{\"bypass_processes\":[\"%s\"]}", name129);
    p3_post(f.server, "/api/proxy/settings", body_len, &r);
    CHECK(r.status == 400);

    char name128[129];
    memset(name128, 'b', 128);
    name128[128] = '\0';
    snprintf(body_len, sizeof body_len, "{\"bypass_processes\":[\"%s\"]}", name128);
    p3_post(f.server, "/api/proxy/settings", body_len, &r);
    CHECK(r.status == 200);

    /* 65 distinct valid names -> 400; 64 distinct + dup + empty -> 200. */
    char big[4096];
    size_t pos = (size_t)snprintf(big, sizeof big, "{\"bypass_processes\":[");
    for (int i = 0; i < 65; ++i) {
        pos += (size_t)snprintf(big + pos, sizeof big - pos, "%s\"p%02d.exe\"", i ? "," : "", i);
    }
    snprintf(big + pos, sizeof big - pos, "]}");
    p3_post(f.server, "/api/proxy/settings", big, &r);
    CHECK(r.status == 400);

    pos = (size_t)snprintf(big, sizeof big, "{\"bypass_processes\":[\"\",\"P00.EXE\"");
    for (int i = 0; i < 64; ++i) {
        pos += (size_t)snprintf(big + pos, sizeof big - pos, ",\"p%02d.exe\"", i);
    }
    snprintf(big + pos, sizeof big - pos, "]}");
    p3_post(f.server, "/api/proxy/settings", big, &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(json_array_len(na_json_get(root, "bypass_processes")) == 64);
    na_json_free(root);

    /* 7) Persistence: writes bypass_processes.txt and does NOT write bypass_processes to proxy.json. */
    p3_post(f.server, "/api/proxy/settings",
            "{\"mode\":\"direct\",\"bypass_processes\":[\"OneThingPcLite.exe\",\"plugin_*.exe\"]}", &r);
    CHECK(r.status == 200);
    char* disk_json = NULL;
    size_t disk_json_len = 0;
    CHECK(na_pf_file_read("p3-proxy-bp-dir\\proxy.json", 65536, &disk_json, &disk_json_len));
    CHECK(strstr(disk_json, "bypass_processes") == NULL);
    free(disk_json);
    char* disk_txt = NULL;
    size_t disk_txt_len = 0;
    CHECK(na_pf_file_read("p3-proxy-bp-dir\\bypass_processes.txt", 65536, &disk_txt, &disk_txt_len));
    CHECK(strstr(disk_txt, "OneThingPcLite.exe\n") != NULL);
    CHECK(strstr(disk_txt, "plugin_*.exe\n") != NULL);
    free(disk_txt);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 2);
    CHECK(strcmp(na_json_str(na_json_at(bp, 0)), "OneThingPcLite.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 1)), "plugin_*.exe") == 0);
    CHECK(strcmp(string(root, "mode"), "direct") == 0);
    na_json_free(root);

    /* 8) Explicit empty list [] persists as empty in bypass_processes.txt and omits rules. */
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[]}", &r);
    CHECK(r.status == 200);
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 0);
    na_json_free(root);

    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, true, "Ethernet", NULL,
                                          sample_sub, err, sizeof err);
    CHECK(yaml != NULL);
    CHECK(strstr(yaml, "PROCESS-NAME,OneThingPcLite.exe,DIRECT") == NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL && strncmp(rules_pos + strlen(ROUTING_PREFIX),
                                       "  - IP-CIDR,175.12.104.1/32,DIRECT,no-resolve\n", 45) == 0);
    free(yaml);

    /* 9) One-time migration (M2): txt absent + legacy proxy.json has bypass_processes -> writes txt,
     *    strips bypass_processes from proxy.json (preserving other fields), so deleting txt later
     *    does NOT resurrect the old list. */
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    remove("p3-proxy-bp-dir\\bypass_processes.txt");
    remove("p3-proxy-bp-dir\\bypass_processes.default.txt");
    const char* legacy_bp =
        "{\"mode\":\"rule\",\"updated_at\":\"2026-12-25 12:00\",\"node_count\":7,\"secret\":\"keep-secret\","
        "\"bypass_processes\":[\"OneThingPcLite.exe\",\"*\",\"bad,name\",\"plugin_*.exe\",\"onethingpclite.exe\"]}\n";
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\proxy.json", legacy_bp, strlen(legacy_bp)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 2);
    CHECK(strcmp(na_json_str(na_json_at(bp, 0)), "OneThingPcLite.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 1)), "plugin_*.exe") == 0);
    CHECK(strcmp(string(root, "updated_at"), "2026-12-25 12:00") == 0);
    CHECK(na_json_int(na_json_get(root, "node_count"), &(long){0}));
    na_json_free(root);
    CHECK(GetFileAttributesA("p3-proxy-bp-dir\\bypass_processes.txt") != INVALID_FILE_ATTRIBUTES);

    /* Verify proxy.json was cleaned of legacy bypass_processes while keeping other fields intact. */
    disk_json = NULL;
    disk_json_len = 0;
    CHECK(na_pf_file_read("p3-proxy-bp-dir\\proxy.json", 65536, &disk_json, &disk_json_len));
    CHECK(strstr(disk_json, "bypass_processes") == NULL);
    CHECK(strstr(disk_json, "keep-secret") == NULL && strstr(disk_json, "\"secret_dpapi\"") != NULL);
    CHECK(strstr(disk_json, "2026-12-25 12:00") != NULL);
    free(disk_json);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    /* Delete bypass_processes.txt -> must stay empty (legacy proxy.json field must NOT resurrect). */
    remove("p3-proxy-bp-dir\\bypass_processes.txt");
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 0);
    na_json_free(root);
    CHECK(GetFileAttributesA("p3-proxy-bp-dir\\bypass_processes.txt") == INVALID_FILE_ATTRIBUTES);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    /* Edit txt while legacy proxy.json still has old bypass_processes -> txt must win! */
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\proxy.json", legacy_bp, strlen(legacy_bp)));
    const char* override_txt = "OverrideApp.exe\n";
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\bypass_processes.txt", override_txt, strlen(override_txt)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 1);
    CHECK(strcmp(na_json_str(na_json_at(bp, 0)), "OverrideApp.exe") == 0);
    na_json_free(root);

    /* 9b) M5: dynamic reload on build_config + preserve user # comments in bypass_save. */
    const char* commented_bp =
        "# my-custom-header\n"
        "AppA.exe\n"
        "# inline-note\n"
        "AppB.exe\n";
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\bypass_processes.txt", commented_bp, strlen(commented_bp)));
    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, false, "Ethernet", NULL,
                                          NULL, err, sizeof err);
    CHECK(yaml != NULL);
    CHECK(strstr(yaml, "  - 'PROCESS-NAME,AppA.exe,DIRECT'\n") != NULL);
    CHECK(strstr(yaml, "  - 'PROCESS-NAME,AppB.exe,DIRECT'\n") != NULL);
    CHECK(strstr(yaml, "OverrideApp.exe") == NULL);
    free(yaml);

    /* POST same list as disk -> must NOT rewrite file (inline comment stays untouched byte-for-byte). */
    p3_post(f.server, "/api/proxy/settings", "{\"bypass_processes\":[\"AppA.exe\",\"AppB.exe\"]}", &r);
    CHECK(r.status == 200);
    disk_txt = NULL;
    disk_txt_len = 0;
    CHECK(na_pf_file_read("p3-proxy-bp-dir\\bypass_processes.txt", 65536, &disk_txt, &disk_txt_len));
    CHECK(strcmp(disk_txt, commented_bp) == 0);
    free(disk_txt);

    /* POST modified list -> must preserve user # comment lines while writing updated entries. */
    p3_post(f.server, "/api/proxy/settings",
            "{\"mode\":\"rule\",\"bypass_processes\":[\"AppA.exe\",\"AppB.exe\",\"AppC.exe\"]}", &r);
    CHECK(r.status == 200);
    disk_txt = NULL;
    disk_txt_len = 0;
    CHECK(na_pf_file_read("p3-proxy-bp-dir\\bypass_processes.txt", 65536, &disk_txt, &disk_txt_len));
    CHECK(strstr(disk_txt, "# my-custom-header\n") != NULL);
    CHECK(strstr(disk_txt, "# inline-note\n") != NULL);
    CHECK(strstr(disk_txt, "AppC.exe\n") != NULL);
    free(disk_txt);

    /* 9c) M1: bypass_save failure returns HTTP 500 and rolls back memory (bypass & mode). */
    remove("p3-proxy-bp-dir\\bypass_processes.txt");
    CHECK(CreateDirectoryA("p3-proxy-bp-dir\\bypass_processes.txt", NULL));
    p3_post(f.server, "/api/proxy/settings",
            "{\"mode\":\"global\",\"bypass_processes\":[\"ShouldRollback.exe\"]}", &r);
    CHECK(r.status == 500);
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    CHECK(strcmp(string(root, "mode"), "rule") == 0);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 3);
    CHECK(strcmp(na_json_str(na_json_at(bp, 0)), "AppA.exe") == 0);
    CHECK(strcmp(na_json_str(na_json_at(bp, 2)), "AppC.exe") == 0);
    na_json_free(root);
    RemoveDirectoryA("p3-proxy-bp-dir\\bypass_processes.txt");

    /* 9d) H1 optional: bypass_processes.default.txt restores missing bypass_processes.txt on startup. */
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    remove("p3-proxy-bp-dir\\bypass_processes.txt");
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\proxy.json", "{\"mode\":\"rule\"}\n", 16));
    const char* bp_default = "# default template\nDefaultBypass.exe\n";
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\bypass_processes.default.txt", bp_default, strlen(bp_default)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 1);
    CHECK(strcmp(na_json_str(na_json_at(bp, 0)), "DefaultBypass.exe") == 0);
    na_json_free(root);
    CHECK(GetFileAttributesA("p3-proxy-bp-dir\\bypass_processes.txt") != INVALID_FILE_ATTRIBUTES);
    remove("p3-proxy-bp-dir\\bypass_processes.default.txt");

    /* 10) Legacy proxy.json without bypass_processes + corrupt proxy.json -> empty list, no crash. */
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    remove("p3-proxy-bp-dir\\bypass_processes.txt");
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\proxy.json", "{\"mode\":\"rule\"}\n", 16));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 0);
    na_json_free(root);
    CHECK(GetFileAttributesA("p3-proxy-bp-dir\\bypass_processes.txt") == INVALID_FILE_ATTRIBUTES);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    const char* bad_bp_type = "{\"mode\":\"rule\",\"bypass_processes\":\"corrupt\"}\n";
    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\proxy.json", bad_bp_type, strlen(bad_bp_type)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 0);
    na_json_free(root);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);

    CHECK(na_pf_file_replace("p3-proxy-bp-dir\\proxy.json", "{broken", 7));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    root = json(&r);
    bp = na_json_get(root, "bypass_processes");
    CHECK(na_json_is_array(bp) && json_array_len(bp) == 0);
    na_json_free(root);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);
    remove("p3-proxy-bp-dir\\proxy.json");
    remove("p3-proxy-bp-dir\\bypass_processes.txt");
    remove("p3-proxy-bp-dir\\bypass_processes.default.txt");
    remove("p3-proxy-bp-dir\\rules.txt");
    remove("p3-proxy-bp-dir\\rules.default.txt");
    remove("p3-proxy-bp-dir\\config.json");
    RemoveDirectoryA("p3-proxy-bp-dir");
}

static size_t count_substr(const char* haystack, const char* needle)
{
    size_t count = 0;
    const size_t nlen = strlen(needle);
    if (nlen == 0) return 0;
    const char* p = haystack;
    while ((p = strstr(p, needle)) != NULL) {
        ++count;
        p += nlen;
    }
    return count;
}

static void check_builtin_rules(const char* rules, const char* prefix, const char* suffix, const char* fallback)
{
    CHECK(!strncmp(rules, prefix, strlen(prefix)));
    const char* portal = strstr(rules, "  - IP-CIDR,175.12.104.1/32,DIRECT,no-resolve\n");
    const char* local = strstr(rules, "  - IP-CIDR,100.64.0.0/10,DIRECT,no-resolve\n");
    const char* cn = strstr(rules, suffix);
    const char* match = strstr(rules, "  - MATCH,");
    CHECK(portal && local && cn && match && portal == rules + strlen(prefix));
    CHECK(portal < local && local < cn && cn < match && !strcmp(match, fallback));
    CHECK(!strstr(rules, "GEOSITE,") && !strstr(rules, "GEOIP,"));
}

static void proxy_rules(void)
{
    CreateDirectoryA("p3-proxy-rules-dir", NULL);
    remove("p3-proxy-rules-dir\\proxy.json");
    remove("p3-proxy-rules-dir\\bypass_processes.txt");
    remove("p3-proxy-rules-dir\\bypass_processes.default.txt");
    remove("p3-proxy-rules-dir\\rules.txt");
    remove("p3-proxy-rules-dir\\rules.default.txt");
    remove("p3-proxy-rules-dir\\config.json");

    struct fixture f = {0};
    const char* cfg = "{\"log_lv\":0,\"enabled\":false,\"portal\":\"175.12.104.1\"}";
    snprintf(f.config, sizeof(f.config), "p3-proxy-rules-dir\\config.json");
    CHECK(na_pf_file_replace(f.config, cfg, strlen(cfg)));
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.transport = na_default_transport;
    f.transport.ctx = &f.fake;
    f.transport.get = fake_get;
    f.transport.get_bound = fake_get_bound;
    f.transport.udp = capture_rn;
    static const na_link_t link = {
        .ipv4 = LOCAL, .gateway = LOCAL, .mac = "aabbccddeeff", .host_name = "p3", .interface_index = 77
    };
    const na_flow_t flow = {
        .transport = &f.transport, .clock = clock_ms, .clock_ctx = &f.fake,
        .link = &link, .link_ctx = &f.fake, .resolve_interface = resolve_interface,
        .rn_host = LOCAL, .rn_port = 9000
    };
    const na_url_t probe = {.host = LOCAL, .target = "/generate_204", .port = 80};
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    char err[256] = {0};

    /* 1) Without rules.txt, its template or geo files, retain built-in
     *    protection, suffixes and a single fallback. Report missing files. */
    struct response r;
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    na_json_t* st = json(&r);
    const char* rw = string(st, "rules_warning");
    CHECK(rw != NULL && strstr(rw, "rules.default.txt") != NULL);
    CHECK(na_json_bool(na_json_get(st, "cn_domain"), false));
    CHECK(na_json_bool(na_json_get(st, "cn_ip"), false));
    CHECK(na_json_bool(na_json_get(st, "cn_aggregate"), false));
    CHECK(na_json_bool(na_json_get(st, "windows_direct"), false));
    CHECK(na_json_bool(na_json_get(st, "windows_update_aggregate"), false));
    na_json_free(st);

    char* yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, true, "Ethernet", NULL,
                                                NULL, err, sizeof err);
    CHECK(yaml != NULL);
    const char* rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    check_builtin_rules(rules_pos, ROUTING_PREFIX,
                        "DOMAIN-SUFFIX,cn,DIRECT\n", "  - MATCH,proxy-select\n");
    free(yaml);

    yaml = na_proxy_build_config_for_test(f.app->proxy, true, false, true, "Ethernet", "Wi-Fi",
                                          NULL, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    check_builtin_rules(rules_pos, ROUTING_PREFIX,
                        "DOMAIN-SUFFIX,cn,dual-direct\n", "  - MATCH,dual-direct\n");
    free(yaml);

    yaml = na_proxy_build_config_for_test(f.app->proxy, false, false, false, "Ethernet", NULL,
                                          NULL, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    CHECK(strcmp(rules_pos,
                 "\nrules:\n"
                 "  - IP-CIDR,175.12.104.1/32,DIRECT,no-resolve\n"
                 "  - MATCH,DIRECT\n") == 0);
    free(yaml);

    /* 2) Full precedence: portal -> reject -> bypass -> custom -> CN -> sub -> MATCH.
     *    Also verify BOM, # comments, blank lines, whitespace trimming, single-quote escaping,
     *    compound rule parens, and skipping malformed/unknown-target lines. */
    const char* bp_txt = "OneThingPcLite.exe\n";
    CHECK(na_pf_file_replace("p3-proxy-rules-dir\\bypass_processes.txt", bp_txt, strlen(bp_txt)));
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));

    const char* custom_rules =
        "\xEF\xBB\xBF# header comment\r\n"
        "   # indented comment\n"
        "\r\n"
        "DOMAIN-SUFFIX, local , DIRECT\r\n"
        "IP-CIDR,100.64.0.0/10,DIRECT,no-resolve\n"
        "IP-CIDR,192.168.0.0/16,DIRECT,src\n"
        "DOMAIN-SUFFIX,campus.edu.cn,eth-direct\n"
        "DOMAIN-SUFFIX,wifi-only.test,wifi-direct\n"
        "DOMAIN-SUFFIX,cn-agg.test,dual-direct\n"
        "DOMAIN-SUFFIX,fast.test,proxy-auto\n"
        "DOMAIN-SUFFIX,custom-proxy.test,proxy-select\n"
        "DOMAIN-KEYWORD,ads,REJECT\n"
        "PROCESS-NAME,a'b.exe,DIRECT\n"
        "AND,((DOMAIN,x.test),(NETWORK,UDP)),PASS\n"
        "domain-suffix,lowercase.bad,DIRECT\n"
        "DOMAIN-SUFFIX,missing-target\n"
        "DOMAIN,,DIRECT\n"
        "DOMAIN,empty-target.bad,\n"
        "IP-CIDR,1.2.3.4/32,DIRECT,bogus-opt\n"
        "DOMAIN,unknown-target.bad,NO-SUCH-GROUP\n"
        "AND,((DOMAIN,unbalanced.bad),DIRECT\n"
        "DOMAIN,too-many.bad,DIRECT,no-resolve,extra\n";
    CHECK(na_pf_file_replace("p3-proxy-rules-dir\\rules.txt", custom_rules, strlen(custom_rules)));

    const char* sub_with_match =
        "rules:\n"
        "  - DOMAIN-SUFFIX,sub-direct.test,DIRECT\n"
        "  - DOMAIN-SUFFIX,sub-proxy.test,PROXY\n"
        "  - MATCH,PROXY\n";

    yaml = na_proxy_build_config_for_test(f.app->proxy, true, true, true, "Ethernet", "Wi-Fi",
                                          sub_with_match, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    const char* r_bp = strstr(rules_pos, "  - 'PROCESS-NAME,OneThingPcLite.exe,DIRECT'\n");
    const char* r_portal = strstr(rules_pos, "  - IP-CIDR,175.12.104.1/32,DIRECT,no-resolve\n");
    const char* r_local = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,local,DIRECT'\n");
    const char* r_cgnat = strstr(rules_pos, "  - 'IP-CIDR,100.64.0.0/10,DIRECT,no-resolve'\n");
    const char* r_src = strstr(rules_pos, "  - 'IP-CIDR,192.168.0.0/16,DIRECT,src'\n");
    const char* r_eth = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,campus.edu.cn,eth-direct'\n");
    const char* r_wifi = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,wifi-only.test,wifi-direct'\n");
    const char* r_dual = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,cn-agg.test,dual-direct'\n");
    const char* r_auto = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,fast.test,proxy-auto'\n");
    const char* r_psel = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,custom-proxy.test,proxy-select'\n");
    const char* r_rej = strstr(rules_pos, "  - 'DOMAIN-KEYWORD,ads,REJECT'\n");
    const char* r_quote = strstr(rules_pos, "  - 'PROCESS-NAME,a''b.exe,DIRECT'\n");
    const char* r_and = strstr(rules_pos, "  - 'AND,((DOMAIN,x.test),(NETWORK,UDP)),PASS'\n");
    const char* r_win = strstr(rules_pos, "  - DOMAIN-SUFFIX,windowsupdate.com,dual-direct\n");
    const char* r_cn = strstr(rules_pos, "  - DOMAIN-SUFFIX,cn,dual-direct\n");
    const char* r_sub_d = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,sub-direct.test,dual-direct'\n");
    const char* r_sub_p = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,sub-proxy.test,proxy-select'\n");
    const char* r_match = strstr(rules_pos, "  - 'MATCH,proxy-select'\n");
    CHECK(r_bp && r_portal && r_local && r_cgnat && r_src && r_eth && r_wifi && r_dual &&
          r_auto && r_psel && r_rej && r_quote && r_and && r_win && r_cn && r_sub_d && r_sub_p && r_match);
    CHECK(r_portal < r_rej && r_rej < r_bp && r_bp < r_local && r_local < r_cgnat && r_cgnat < r_src &&
          r_src < r_eth && r_eth < r_wifi && r_wifi < r_dual && r_dual < r_auto &&
          r_auto < r_psel && r_psel < r_quote && r_quote < r_and &&
          r_and < r_win && r_win < r_cn && r_cn < r_sub_d && r_sub_d < r_sub_p && r_sub_p < r_match);
    CHECK(count_substr(rules_pos, "MATCH,") == 1);
    CHECK(strstr(rules_pos, ".bad") == NULL);
    CHECK(strstr(rules_pos, "missing-target") == NULL);
    CHECK(strstr(rules_pos, "bogus-opt") == NULL);
    free(yaml);

    /* 3) Subscription rules without MATCH still get automatic trailing MATCH,proxy-select. */
    const char* sub_no_match =
        "rules:\n"
        "  - DOMAIN-SUFFIX,only-sub.test,PROXY\n";
    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, false, "Ethernet", NULL,
                                          sub_no_match, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    const char* p_only_sub = strstr(rules_pos, "  - 'DOMAIN-SUFFIX,only-sub.test,proxy-select'\n");
    const char* p_auto_match = strstr(rules_pos, "  - MATCH,proxy-select\n");
    CHECK(p_only_sub != NULL && p_auto_match != NULL && p_only_sub < p_auto_match);
    /* In la=false, main_nic=ethernet: dual-direct and wifi-direct must be skipped. */
    CHECK(strstr(rules_pos, "dual-direct") == NULL);
    CHECK(strstr(rules_pos, "wifi-direct") == NULL);
    CHECK(strstr(rules_pos, "campus.edu.cn,eth-direct") != NULL);
    CHECK(count_substr(rules_pos, "MATCH,") == 1);
    free(yaml);

    /* 4) Mode-dependent target filtering when np=false, la=true: proxy-select/proxy-auto skipped,
     *    DIRECT/REJECT/dual-direct/eth-direct/wifi-direct kept, ends with MATCH,dual-direct. */
    yaml = na_proxy_build_config_for_test(f.app->proxy, true, false, false, "Ethernet", "Wi-Fi",
                                          sub_with_match, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    CHECK(strstr(rules_pos, "OneThingPcLite.exe") == NULL);
    CHECK(strstr(rules_pos, "proxy-select") == NULL);
    CHECK(strstr(rules_pos, "proxy-auto") == NULL);
    CHECK(strstr(rules_pos, "sub-proxy.test") == NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-SUFFIX,local,DIRECT'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-SUFFIX,campus.edu.cn,eth-direct'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-SUFFIX,wifi-only.test,wifi-direct'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-SUFFIX,cn-agg.test,dual-direct'\n") != NULL);
    CHECK(strstr(rules_pos, "  - MATCH,dual-direct\n") != NULL);
    CHECK(count_substr(rules_pos, "MATCH,") == 1);
    free(yaml);

    /* 5) Explicit MATCH in rules.txt terminates rule chain cleanly (skips trailing lines, sub & auto-MATCH). */
    const char* custom_match =
        "DOMAIN-SUFFIX,only-proxy.test,proxy-select\n"
        "MATCH,DIRECT\n"
        "DOMAIN-SUFFIX,after-match.test,REJECT\n";
    CHECK(na_pf_file_replace("p3-proxy-rules-dir\\rules.txt", custom_match, strlen(custom_match)));
    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, false, "Ethernet", NULL,
                                          sub_with_match, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-SUFFIX,only-proxy.test,proxy-select'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'MATCH,DIRECT'\n") != NULL);
    CHECK(strstr(rules_pos, "after-match.test") == NULL);
    CHECK(strstr(rules_pos, "sub-proxy.test") == NULL);
    CHECK(count_substr(rules_pos, "MATCH,") == 1);
    free(yaml);

    /* 6) Template-like rules (local + private CIDRs + CGNAT 100.64/10) without sub -> all 6 emitted + MATCH,proxy-select. */
    const char* tpl_rules =
        "DOMAIN-SUFFIX,local,DIRECT\n"
        "IP-CIDR,127.0.0.0/8,DIRECT,no-resolve\n"
        "IP-CIDR,10.0.0.0/8,DIRECT,no-resolve\n"
        "IP-CIDR,172.16.0.0/12,DIRECT,no-resolve\n"
        "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve\n"
        "IP-CIDR,100.64.0.0/10,DIRECT,no-resolve\n";
    CHECK(na_pf_file_replace("p3-proxy-rules-dir\\rules.txt", tpl_rules, strlen(tpl_rules)));
    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, true, "Ethernet", NULL,
                                          NULL, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-SUFFIX,local,DIRECT'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'IP-CIDR,127.0.0.0/8,DIRECT,no-resolve'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'IP-CIDR,10.0.0.0/8,DIRECT,no-resolve'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'IP-CIDR,172.16.0.0/12,DIRECT,no-resolve'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'IP-CIDR,192.168.0.0/16,DIRECT,no-resolve'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'IP-CIDR,100.64.0.0/10,DIRECT,no-resolve'\n") != NULL);
    CHECK(strstr(rules_pos, "  - MATCH,proxy-select\n") != NULL);
    CHECK(count_substr(rules_pos, "MATCH,") == 1);
    free(yaml);

    /* 7) H1: rules.txt missing + rules.default.txt present -> auto-restores rules.txt on build_config and startup. */
    remove("p3-proxy-rules-dir\\rules.txt");
    CHECK(na_pf_file_replace("p3-proxy-rules-dir\\rules.default.txt", tpl_rules, strlen(tpl_rules)));
    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, true, "Ethernet", NULL,
                                          NULL, err, sizeof err);
    CHECK(yaml != NULL);
    CHECK(GetFileAttributesA("p3-proxy-rules-dir\\rules.txt") != INVALID_FILE_ATTRIBUTES);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-SUFFIX,local,DIRECT'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'IP-CIDR,100.64.0.0/10,DIRECT,no-resolve'\n") != NULL);
    free(yaml);

    /* Startup restore clears rules_warning. */
    remove("p3-proxy-rules-dir\\rules.txt");
    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);
    f.server = na_http_server_open(0);
    CHECK(f.server != NULL);
    f.app = calloc(1, sizeof(*f.app));
    CHECK(f.app != NULL && na_web_init(f.app, f.server, f.config, &flow, &probe));
    CHECK(GetFileAttributesA("p3-proxy-rules-dir\\rules.txt") != INVALID_FILE_ATTRIBUTES);
    p3_exchange(f.server, GET("/api/proxy/status"), &r);
    CHECK(r.status == 200);
    st = json(&r);
    CHECK(strcmp(string(st, "rules_warning"), "") == 0);
    na_json_free(st);
    remove("p3-proxy-rules-dir\\rules.default.txt");

    /* 8) M3: reject RULE-SET, SUB-RULE, typos/unknown rule types; allow *-REGEX with commas/braces. */
    const char* m3_rules =
        "RULE-SET,cn,DIRECT\n"
        "SUB-RULE,(DOMAIN,sub.bad),sub1\n"
        "DOMAIN-SUFIX,typo.bad,DIRECT\n"
        "UNKNOWN-RULE,unknown.bad,DIRECT\n"
        "DOMAIN-REGEX,^[a-z]{1,3}\\.example\\.com$,proxy-select\n"
        "PROCESS-NAME-REGEX,^worker_(a|b){1,2}\\.exe$,DIRECT\n";
    CHECK(na_pf_file_replace("p3-proxy-rules-dir\\rules.txt", m3_rules, strlen(m3_rules)));
    yaml = na_proxy_build_config_for_test(f.app->proxy, false, true, false, "Ethernet", NULL,
                                          NULL, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    CHECK(strstr(rules_pos, "RULE-SET") == NULL);
    CHECK(count_substr(rules_pos, "SUB-RULE") == 0);
    CHECK(!strstr(rules_pos, "na-hotspot") && !strstr(rules_pos, "127.0.0.3/32,"));
    CHECK(strstr(rules_pos, "DOMAIN-SUFIX") == NULL);
    CHECK(strstr(rules_pos, "UNKNOWN-RULE") == NULL);
    CHECK(strstr(rules_pos, "  - 'DOMAIN-REGEX,^[a-z]{1,3}\\.example\\.com$,proxy-select'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'PROCESS-NAME-REGEX,^worker_(a|b){1,2}\\.exe$,DIRECT'\n") != NULL);
    free(yaml);

    /* 9) FINAL becomes MATCH. Reject unsupported external rules before replacing a subscription,
     *    and preserves long compound rules with >24 commas without truncation. */
    CHECK(na_pf_file_replace("p3-proxy-rules-dir\\rules.txt", "", 0));
    CHECK(!na_proxy_build_config_for_test(f.app->proxy, true, true, false, "Ethernet", "Wi-Fi",
                                           "rules:\n  - RULE-SET,deny,REJECT\n", err, sizeof err));
    CHECK(!na_proxy_build_config_for_test(f.app->proxy, true, true, false, "Ethernet", "Wi-Fi",
                                           "rules:\n  - SUB-RULE,(DOMAIN,ignored.sub),sub1\n", err, sizeof err));
    char long_sub[4096];
    size_t spos = (size_t)snprintf(long_sub, sizeof long_sub,
                                   "rules:\n"
                                   "  - OR,(");
    for (int i = 0; i < 30; ++i) {
        spos += (size_t)snprintf(long_sub + spos, sizeof long_sub - spos,
                                 "%s(DOMAIN,d%02d.test)", i ? "," : "", i);
    }
    snprintf(long_sub + spos, sizeof long_sub - spos,
             "),PROXY\n"
             "  - IP-CIDR,8.8.8.8/32,DIRECT,no-resolve\n"
             "  - FINAL,PROXY\n"
             "  - DOMAIN-SUFFIX,after-final.test,PROXY\n"
             "  - MATCH,DIRECT\n");

    yaml = na_proxy_build_config_for_test(f.app->proxy, true, true, false, "Ethernet", "Wi-Fi",
                                          long_sub, err, sizeof err);
    CHECK(yaml != NULL);
    rules_pos = strstr(yaml, "\nrules:\n");
    CHECK(rules_pos != NULL);
    CHECK(strstr(rules_pos, "RULE-SET") == NULL);
    CHECK(count_substr(rules_pos, "SUB-RULE") == 0);
    CHECK(!strstr(rules_pos, "na-hotspot") && !strstr(rules_pos, "127.0.0.3/32,"));
    CHECK(strstr(rules_pos, "(DOMAIN,d00.test)") != NULL);
    CHECK(strstr(rules_pos, "(DOMAIN,d29.test)),proxy-select'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'IP-CIDR,8.8.8.8/32,dual-direct,no-resolve'\n") != NULL);
    CHECK(strstr(rules_pos, "  - 'MATCH,proxy-select'\n") != NULL);
    CHECK(strstr(rules_pos, "FINAL,") == NULL);
    CHECK(strstr(rules_pos, "after-final.test") == NULL);
    CHECK(count_substr(rules_pos, "MATCH,") == 1);
    free(yaml);

    na_wifi_shutdown(f.app);
    na_proxy_shutdown(f.app->proxy);
    f.app->proxy = NULL;
    close_fixture(&f);
    remove("p3-proxy-rules-dir\\proxy.json");
    remove("p3-proxy-rules-dir\\bypass_processes.txt");
    remove("p3-proxy-rules-dir\\bypass_processes.default.txt");
    remove("p3-proxy-rules-dir\\rules.txt");
    remove("p3-proxy-rules-dir\\rules.default.txt");
    remove("p3-proxy-rules-dir\\config.json");
    RemoveDirectoryA("p3-proxy-rules-dir");
}

int main(int argc, char** argv)
{
    CHECK(argc == 2);
    const char* name = argv[1];
    if (strcmp(name, "cleanup_connect_unblocked") == 0) {
        cleanup_connect_unblocked();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "cleanup_expired_30m") == 0) {
        cleanup_expired_30m();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "cleanup_term_14") == 0) {
        cleanup_term_14();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "cleanup_term_timeout") == 0) {
        cleanup_term_timeout();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "force_logout_unvalidatable") == 0) {
        force_logout_unvalidatable();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "force_logout_refused_connect") == 0) {
        force_logout_refused_connect();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "apply_delete_fail") == 0) {
        apply_delete_fail();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "stale_session") == 0) {
        stale_session();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "force_logout_wait") == 0) {
        force_logout_wait();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "force_logout") == 0) {
        force_logout();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "empty_credentials") == 0) {
        empty_credentials();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "wait_pump") == 0) {
        wait_pump();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "e2e") == 0) {
        end_to_end();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "sessions_config") == 0) {
        sessions_config();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "shutdown_protection") == 0) {
        shutdown_protection();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "proxy_remap_delay") == 0) {
        proxy_remap_delay();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "auto_auth") == 0) {
        auto_auth_api();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "wifi_gates") == 0) {
        wifi_gates();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "proxy_defaults") == 0) {
        proxy_defaults();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "proxy_bypass_processes") == 0) {
        proxy_bypass_processes();
        return EXIT_SUCCESS;
    }
    if (strcmp(name, "proxy_rules") == 0) {
        proxy_rules();
        return EXIT_SUCCESS;
    }
    struct fixture f = {0};
    struct response r;
    const char* cfg = strcmp(name, "port_only") == 0 ? "{\"revision\":4,\"enabled\":true,\"log_lv\":0,\"selected_account_id\":\"a\",\"accounts\":[{\"id\":\"a\",\"username\":\"first\",\"password\":\"secret-a\"}]}" :
                      strcmp(name, "logs") == 0 ? "{\"log_dir\":\"p3-logs\"}" :
                      strcmp(name, "online") == 0 ? ONLINE_FIXTURE :
                      strcmp(name, "probe_classification") == 0 ? ONLINE_FIXTURE :
                      strcmp(name, "probe_fallback") == 0 ? ONLINE_FIXTURE :
                      strcmp(name, "commands") == 0 ? ONLINE_FIXTURE :
                      strcmp(name, "disabled_command") == 0 ? "{\"log_lv\":0}" :
                      strcmp(name, "origin_guard") == 0 ? ONLINE_FIXTURE :
                      strcmp(name, "config_corrupt") == 0 ? "{" : TWO_ACCOUNTS;
    start(&f, name, 0, cfg);
    if (strcmp(name, "root_404") == 0) {
        p3_exchange(f.server, GET("/"), &r);
        CHECK(r.status == 404 && r.body_len == 0);
        p3_exchange(f.server, GET("/assets/js/app.js"), &r);
        CHECK(r.status == 404 && r.body_len == 0);
        p3_exchange(f.server, GET("/assets/css/app.css"), &r);
        CHECK(r.status == 404 && r.body_len == 0);
        p3_exchange(f.server, GET("/index.html"), &r);
        CHECK(r.status == 404 && r.body_len == 0);
        p3_exchange(f.server, GET("/api/unknown"), &r);
        CHECK(r.status == 404);
        na_json_t* err = json(&r);
        CHECK(strcmp(string(err, "error"), "not_found") == 0);
        na_json_free(err);
        p3_exchange(f.server, GET("/api"), &r);
        CHECK(r.status == 404);
        err = json(&r);
        CHECK(strcmp(string(err, "error"), "not_found") == 0);
        na_json_free(err);
    } else if (strcmp(name, "config_get") == 0) {
        p3_exchange(f.server, GET("/api/v2/config"), &r);
        projection(&r, 4, true, "a");
    } else if (strcmp(name, "config_post") == 0) config_post(&f, &r);
    else if (strcmp(name, "config_corrupt") == 0) config_corrupt(&f, &r);
    else if (strcmp(name, "auth") == 0) auth(&f, &r, false, "down");
    else if (strcmp(name, "sys") == 0) {
        f.fake.now = 99;
        sys(&f, &r);
    } else if (strcmp(name, "logs") == 0) logs(&f, &r);
    else if (strcmp(name, "online") == 0) online(&f, &r);
    else if (strcmp(name, "probe_classification") == 0) probe_classification(&f, &r);
    else if (strcmp(name, "probe_fallback") == 0) probe_fallback(&f, &r);
    else if (strcmp(name, "commands") == 0) commands(&f, &r);
    else if (strcmp(name, "disabled_command") == 0) disabled_command(&f, &r);
    else if (strcmp(name, "origin_guard") == 0) origin_guard(&f, &r);
    else if (strcmp(name, "header_policy") == 0) header_policy(&f, &r);
    else if (strcmp(name, "request_policy") == 0) request_policy(&f, &r);
    else if (strcmp(name, "config_snapshot") == 0) config_snapshot(&f, &r);
    else if (strcmp(name, "external_guard") == 0) external_guard(&f, &r);
    else if (strcmp(name, "apply") == 0) apply(&f, &r);
    else if (strcmp(name, "port_only") == 0) port_only(&f, &r);
    else CHECK(0);
    finish(&f);
    return EXIT_SUCCESS;
}
