#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "runner.h"
#include "websrv.h"
#include "proxy.h"
#include "wifi.h"
#include "links.h"
#include "adapter_win32.h"
#include "platform_if/platform.h"
#include "win32_internal.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#define TICK_MS 50u

static void poll_waiting_http(void* ctx)
{
    na_web_t* app = ctx;
    na_http_server_poll(app->server);
    if (!app->links) na_engine_report_status(&app->engine);
}

static uint64_t monotonic(void* ctx)
{
    (void)ctx;
    return na_pf_monotonic_ms();
}

static bool select_link(void* ctx, const char* advertised_ipv4, na_link_t* out)
{
    (void)ctx;
    return na_win32_select_adapter(advertised_ipv4, out);
}

static void print_web_address(uint16_t port)
{
    char line[180];
    snprintf(line, sizeof(line), "本地 API 服务： http://127.0.0.1:%u/  http://localhost:%u/  （Ctrl+C 退出）",
             (unsigned)port, (unsigned)port);
    na_win32_console_line(line);
}

static void poll_self_check(void* ctx)
{
    na_http_server_poll(ctx);
}

static void self_check(na_web_t* app, bool verbose_console)
{
    const na_url_t url = {.host = "127.0.0.1", .port = na_http_server_port(app->server), .target = "/health"};
    na_http_get_response_t response;
    const uint64_t started = na_pf_monotonic_ms();
    /* The TCP waits let this same thread accept and answer the self-check. */
    na_win32_set_wait_pump(poll_self_check, app->server, 1u);
    const na_http_io_t result = na_http_get(&url, 1000u, &response);
    na_win32_set_wait_pump(NULL, NULL, 0);

    char line[200];
    const unsigned long long elapsed = (unsigned long long)(na_pf_monotonic_ms() - started);
    if (result == NA_HTTP_RECEIVED && response.status == 200) {
        snprintf(line, sizeof(line), "自检通过：GET /health 返回 200（%llu ms）", elapsed);
    } else {
        char reason[80];
        if (result == NA_HTTP_RECEIVED) snprintf(reason, sizeof(reason), "GET /health 返回 %ld", response.status);
        else snprintf(reason, sizeof(reason), "%s", result == NA_HTTP_TIMEOUT ? "GET /health 请求超时" : "本机 HTTP 连接或响应失败");
        snprintf(line, sizeof(line), "自检失败：%s；请检查防火墙/代理/端口占用", reason);
    }
    if (verbose_console) {
        na_win32_console_line(line);
    } else {
        na_web_log(app, (result == NA_HTTP_RECEIVED && response.status == 200) ? NA_LOG_INFO : NA_LOG_WARN, line);
    }
}

static bool stop_signaled(HANDLE stop_event)
{
    return stop_event != NULL && WaitForSingleObject(stop_event, 0) == WAIT_OBJECT_0;
}

int na_websrv_run(const na_websrv_run_options_t* opts)
{
    const wchar_t* config = (opts != NULL && opts->config_path != NULL && opts->config_path[0] != L'\0')
        ? opts->config_path : L"config.json";
    const wchar_t* probe = (opts != NULL && opts->probe_url != NULL && opts->probe_url[0] != L'\0')
        ? opts->probe_url : NULL;
    HANDLE stop_event = opts != NULL ? (HANDLE)opts->stop_event : NULL;
    const bool verbose = opts != NULL && opts->verbose_console;

    char* config_path = na_win32_utf8(config);
    char* probe_url = probe != NULL ? na_win32_utf8(probe) : NULL;
    na_url_t url;
    const bool valid = config_path != NULL &&
        (probe == NULL || probe_url != NULL) &&
        na_url_parse(probe != NULL ? probe_url : NA_DEFAULT_PROBE_URL, NULL, &url);
    free(probe_url);

    int result = 1;
    na_web_t* app = NULL;
    char standalone_token[65];
    char* token_path = NULL;
    char* token = opts && opts->api_token ? opts->api_token : standalone_token;

    if (!valid) {
        const char* err = "无效的配置文件路径或探测 URL";
        if (verbose) fputs("Invalid paths or probe URL\n", stderr);
        if (opts != NULL && opts->on_ready != NULL) opts->on_ready(opts->cb_ctx, false, 0, err);
        result = 2;
        goto cleanup;
    }

    unsigned char random[32];
    if (!na_pf_random(random, sizeof random)) {
        if (opts && opts->on_ready) opts->on_ready(opts->cb_ctx, false, 0, "无法生成本机服务凭据");
        goto cleanup;
    }
    for (size_t i = 0; i < sizeof random; ++i)
        snprintf(token + i * 2, 3, "%02x", (unsigned)random[i]);
    app = calloc(1, sizeof(*app));
    if (app) { app->api_token = token; app->use_links = true; }
    const na_flow_t flow = {
        .transport = &na_default_transport,
        .clock = monotonic,
        .select_link = select_link,
        .resolve_interface = na_win32_resolve_interface
    };

    na_win32_clear_socket_error();
    if (app == NULL || !na_web_init(app, NULL, config_path, &flow, &url)) {
        const char* sock_err = na_win32_last_socket_error();
        char errbuf[560];
        if (sock_err != NULL && sock_err[0] != '\0') {
            snprintf(errbuf, sizeof(errbuf), "%s（若端口被占用，请修改 config.json 中的 web_port）", sock_err);
        } else {
            snprintf(errbuf, sizeof(errbuf), "无法启动本机核心服务，请检查配置文件（config.json）与 web_port 设置");
        }
        if (verbose) {
            na_win32_console_path("无法启动本机 Web 服务。配置文件：", config);
            na_win32_console_line("若端口绑定失败，请修改配置文件（默认 config.json）中的 web_port 后重试。");
        }
        if (opts != NULL && opts->on_ready != NULL) opts->on_ready(opts->cb_ctx, false, 0, errbuf);
        goto cleanup;
    }

    if (token == standalone_token) {
        const size_t cap = strlen(config_path) + sizeof ".api-token";
        char* path = malloc(cap);
        if (path) snprintf(path, cap, "%s.api-token", config_path);
        if (!path || !na_pf_file_replace_private(path, token, 64)) {
            free(path);
            fputs("Cannot create private API credential file\n", stderr);
            goto cleanup;
        }
        token_path = path;
    }
    uint16_t port = na_http_server_port(app->server);
    if (verbose) {
        na_win32_console_line("ESNetauth_Pro v" NA_VERSION);
        na_win32_console_path("配置文件: ", config);
    }
    if (!stop_signaled(stop_event)) {
        self_check(app, verbose);
    }
    if (verbose) print_web_address(port);
    if (opts != NULL && opts->on_ready != NULL) opts->on_ready(opts->cb_ctx, true, port, NULL);

    na_win32_set_wait_pump(poll_waiting_http, app, TICK_MS);
    bool exit_notified = false;
    while (!stop_signaled(stop_event)) {
        if (app->exit_requested) {
            if (!exit_notified) {
                exit_notified = true;
                if (opts != NULL && opts->on_exit_requested != NULL) opts->on_exit_requested(opts->cb_ctx);
            }
            if (na_pf_monotonic_ms() >= app->exit_deadline_ms) break;
        }
        const uint64_t tick = na_pf_monotonic_ms();
        na_http_server_poll(app->server);
        na_web_tick(app);
        if (app->exit_requested && !exit_notified) {
            exit_notified = true;
            if (opts != NULL && opts->on_exit_requested != NULL) opts->on_exit_requested(opts->cb_ctx);
        }
        if (port != na_http_server_port(app->server)) {
            port = na_http_server_port(app->server);
            if (opts != NULL && opts->on_port_changed != NULL) opts->on_port_changed(opts->cb_ctx, port);
            if (verbose) print_web_address(port);
        }
        const uint64_t now = na_pf_monotonic_ms();
        if (now - tick < TICK_MS) {
            const DWORD wait_ms = (DWORD)(TICK_MS - (now - tick));
            if (stop_event != NULL) {
                if (WaitForSingleObject(stop_event, wait_ms) == WAIT_OBJECT_0) break;
            } else {
                na_pf_sleep_ms((uint32_t)wait_ms);
            }
        }
    }
    na_win32_set_wait_pump(NULL, NULL, 0);

    bool cleaned = app->shutdown_state != NA_SHUTDOWN_DONE || app->shutdown_ok;
    if (app->shutdown_state != NA_SHUTDOWN_DONE) {
        if (verbose) na_win32_console_line("正在清理代理并注销...");
        if (app->proxy != NULL) na_proxy_cleanup_for_shutdown(app->proxy, NULL, NULL, NULL);
        cleaned = na_links_shutdown(app,app->shutdown_main_error,sizeof app->shutdown_main_error);
    }
    na_flow_session_release(&app->engine.flow, &app->engine.session);
    if (app->proxy != NULL) {
        na_proxy_shutdown(app->proxy);
        app->proxy = NULL;
    }
    na_wifi_shutdown(app);
    na_links_destroy(app);
    result = cleaned ? 0 : 1;
    na_http_server_close(app->server);
    app->server = NULL;
    if (app->session_owner != NULL) {
        CloseHandle(app->session_owner);
        app->session_owner = NULL;
    }

cleanup:
    if (token_path) {
        (void)na_pf_file_delete(token_path);
        free(token_path);
    }
    if (app != NULL) {
        na_links_destroy(app);
        if (app->proxy != NULL) { na_proxy_shutdown(app->proxy); app->proxy = NULL; }
        na_wifi_shutdown(app);
        if (app->server != NULL) { na_http_server_close(app->server); app->server = NULL; }
        free(app->saved_text);
        if (app->session_owner != NULL) { CloseHandle(app->session_owner); app->session_owner = NULL; }
        free(app->session_path);
        free(app);
    }
    free(config_path);
    return result;
}
