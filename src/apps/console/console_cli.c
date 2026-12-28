#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <conio.h>

#include "console_cli.h"
#include "adapter_win32.h"
#include "platform_if/platform.h"
#include "session/engine.h"
#include "session/persist.h"
#include "win32_internal.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#define COMMAND_POLL_MS 100u

static volatile LONG stop_requested;
static HANDLE g_console_cleanup_done;
static volatile LONG g_console_handler_closing;
static volatile LONG g_console_handler_inflight;

static void usage(FILE* out)
{
    fputs("Usage: ESNetauth_Pro --headless               (same as: run config.json)\n"
          "       ESNetauth_Pro --help\n"
          "       ESNetauth_Pro --check-config <path>\n"
          "       ESNetauth_Pro once [<config>] [--probe-url <http-url>]\n"
          "       ESNetauth_Pro run [<config>] [--probe-url <http-url>]\n"
          "\n"
          "In headless mode without subcommands the client runs ./config.json and creates a template\n"
          "when the file is missing. once probes without authentication.\n"
          "While running: C connect, D disconnect, R reauthenticate, Q or Ctrl+C stop.\n", out);
}

static bool load_config(const wchar_t* arg, struct na_config* cfg)
{
    char* path = na_win32_utf8(arg);
    char error[160] = "Invalid configuration path";
    const bool ok = path != NULL && na_config_load(path, cfg, error, sizeof(error));
    free(path);
    if (!ok) fprintf(stderr, "%s\n", error);
    return ok;
}

static bool probe_url(const wchar_t* arg, na_url_t* url)
{
    if (arg == NULL) return na_url_parse(NA_DEFAULT_PROBE_URL, NULL, url);
    char* text = na_win32_utf8(arg);
    const bool ok = na_url_parse(text, NULL, url);
    free(text);
    return ok;
}

static int probe_once(const struct na_config* cfg, const na_url_t* url)
{
    na_link_t link = {0};
    const bool bound = !na_win32_is_loopback_host(url->host) && na_win32_select_adapter(NULL, &link);
    na_portal_t portal;
    switch (na_portal_probe_bound(&na_default_transport, url, cfg, bound ? link.ipv4 : NULL,
                                  bound ? link.interface_index : 0, cfg->conn_timeout * 1000u, &portal)) {
        case NA_PORTAL_OPEN:
            if (portal.via_fallback) {
                printf("Internet available (HTTP %ld via %s)\n", portal.status, portal.fallback_host);
            } else {
                puts("Internet available (HTTP 204)");
            }
            return 0;
        case NA_PORTAL_AUTH:
            printf("Authentication required (HTTP 302, portal %s:%u)\n", portal.base.host, (unsigned)portal.base.port);
            return 0;
        case NA_PORTAL_TIMEOUT:
            puts(portal.fallback_attempted ? "Probe timed out (IP fallback attempted)" : "Probe timed out");
            return 1;
        case NA_PORTAL_FAILED:
            if (portal.status != 0) printf("Probe failed (HTTP %ld)\n", portal.status);
            else puts("Probe connection failed");
            return 1;
    }
    return 1;
}

static void run_log(void* ctx, na_log_level_t level, const char* message)
{
    const struct na_config* cfg = ctx;
    if (level <= NA_LOG_INFO) na_win32_console_line(message);
    if (!na_log_write(cfg->log_dir, cfg->log_lv, level, message)) fputs("Could not append to the log\n", stderr);
}

static uint64_t now_ms(void* ctx)
{
    (void)ctx;
    return na_pf_monotonic_ms();
}

static void report_waiting_status(void* ctx)
{
    na_engine_report_status(ctx);
}

static bool select_link(void* ctx, const char* advertised_ipv4, na_link_t* out)
{
    if (na_win32_select_adapter(advertised_ipv4, out)) return true;
    run_log(ctx, NA_LOG_WARN, "No usable campus network adapter found");
    return false;
}

static BOOL WINAPI on_console_control(DWORD event)
{
    if (event != CTRL_C_EVENT && event != CTRL_BREAK_EVENT &&
        event != CTRL_CLOSE_EVENT && event != CTRL_LOGOFF_EVENT &&
        event != CTRL_SHUTDOWN_EVENT) return FALSE;
    InterlockedExchange(&stop_requested, 1);
    InterlockedIncrement(&g_console_handler_inflight);
    if (InterlockedCompareExchange(&g_console_handler_closing, 0, 0) == 0) {
        if (event == CTRL_CLOSE_EVENT || event == CTRL_LOGOFF_EVENT ||
            event == CTRL_SHUTDOWN_EVENT) {
            HANDLE done_ev = g_console_cleanup_done;
            if (done_ev != NULL) (void)WaitForSingleObject(done_ev, 4500);
        }
    }
    InterlockedDecrement(&g_console_handler_inflight);
    return TRUE;
}

static na_command_t console_command(void)
{
    if (!_kbhit()) return NA_COMMAND_NONE;
    switch (_getwch()) {
        case 'c': case 'C': return NA_COMMAND_CONNECT;
        case 'd': case 'D': return NA_COMMAND_DISCONNECT;
        case 'r': case 'R': return NA_COMMAND_REAUTH;
        case 'q': case 'Q': return NA_COMMAND_STOP;
        case 0: case 224: (void)_getwch(); break; /* Extended key scan code. */
    }
    return NA_COMMAND_NONE;
}

static bool config_exists(const wchar_t* path)
{
    char* utf8 = na_win32_utf8(path);
    uint64_t size, modified;
    const bool exists = utf8 != NULL && na_pf_file_info(utf8, &size, &modified);
    free(utf8);
    return exists;
}

static bool write_default_config(const wchar_t* path)
{
    static const char text[] =
        "{\n"
        "  \"enabled\": false,\n"
        "  \"auto_auth\": true,\n"
        "  \"username\": \"\",\n"
        "  \"password\": \"\",\n"
        "  \"portal\": \"175.12.104.1\",\n"
        "  \"portal_port\": 10001,\n"
        "  \"log_lv\": 4\n"
        "}\n";
    char* utf8 = na_win32_utf8(path);
    const bool ok = utf8 != NULL && na_pf_file_create(utf8, text, sizeof(text) - 1);
    free(utf8);
    return ok;
}

/* Keeps a double-clicked / dedicated console window open long enough to read the message.
 * Requires BOTH stdin and stdout to be attached to a console so redirected runs never hang.
 */
static void pause_if_interactive(const char* message)
{
    DWORD in_mode = 0, out_mode = 0;
    if (!GetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), &in_mode) ||
        !GetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), &out_mode)) return;
    na_win32_console_line(message);
    (void)_getch();
}

/* Test hook: NA_FORCE_DYNAMIC=1 lets a Windows instance present itself as a
 * mobile terminal (iOS UA + module-negotiated cipher), e.g. for a second
 * session on the Wi-Fi adapter. Unset in normal runs. */
static bool console_uses_dynamic(void)
{
    const char* value = getenv("NA_FORCE_DYNAMIC");
    if (value != NULL && value[0] != '\0' && strcmp(value, "0") != 0) return true;
    return na_platform_uses_dynamic();
}

static na_flow_t console_flow(struct na_config* cfg)
{
    return (na_flow_t){
        .config = cfg, .select_link = select_link, .link_ctx = cfg, .transport = &na_default_transport,
        .resolve_interface = na_win32_resolve_interface,
        .clock = now_ms, .timeout_ms = cfg->op_timeout * 1000u,
        .probe_timeout_ms = cfg->conn_timeout * 1000u,
        .platform_uses_dynamic = console_uses_dynamic
    };
}

static int run_client(struct na_config* cfg, const na_url_t* url, const wchar_t* config_path)
{
    InterlockedExchange(&stop_requested, 0);
    InterlockedExchange(&g_console_handler_closing, 0);
    InterlockedExchange(&g_console_handler_inflight, 0);
    g_console_cleanup_done = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (g_console_cleanup_done == NULL) {
        fputs("Could not create console shutdown event\n", stderr);
        return 1;
    }
    const na_flow_t flow = console_flow(cfg);
    na_engine_t engine;
    na_engine_init(&engine, &flow, url, run_log, cfg);
    if (!SetConsoleCtrlHandler(on_console_control, TRUE)) {
        fputs("Could not install the console stop handler\n", stderr);
        CloseHandle(g_console_cleanup_done);
        g_console_cleanup_done = NULL;
        return 1;
    }
    char* session_path;
    HANDLE session_owner = na_win32_open_session_store(config_path, &session_path);
    engine.flow.session_path = session_path != NULL ? session_path : "";
    if (session_owner == NULL) run_log(cfg, NA_LOG_WARN, "无法使用残留会话文件 session.json");
    DWORD input_mode = 0, output_mode = 0;
    const bool interactive = GetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), &input_mode) != 0 &&
                             GetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), &output_mode) != 0;
    na_win32_console_line("C 连接，D 断开，R 重新认证，Q 或 Ctrl+C 退出");
    const char* cfg_msg = !cfg->enabled
        ? "配置已应用，认证已停用：请在 config.json 中把 enabled 改成 true 后重新运行"
        : !cfg->auto_auth
            ? "配置已应用，自动认证与重连已关闭（按 C 手动连接）"
            : "配置已应用";
    run_log(cfg, NA_LOG_INFO, cfg_msg);
    na_win32_set_wait_pump(report_waiting_status, &engine, COMMAND_POLL_MS);

    bool ready = true;
    na_session_t restored;
    uint64_t size, modified;
    if (na_pf_file_info(session_path, &size, &modified)) {
        na_session_inspect_t info;
        time_t wall;
        if (na_session_store_inspect(session_path, &info) && info.has_saved_at &&
            na_pf_wall_time(&wall) && wall >= 0 && na_session_is_expired(info.saved_at, (uint64_t)wall)) {
            (void)na_session_store_delete(session_path);
            run_log(cfg, NA_LOG_INFO, "残留记录已过期，已清理（服务端应已注销）");
        } else {
            ready = na_engine_restore_session(&engine, false, &restored) &&
                    na_exchange_term_confirmed(na_engine_force_logout(&engine, &restored)) &&
                    !engine.logout_store_delete_failed;
        }
    }
    if (cfg->enabled && cfg->auto_auth && ready) na_engine_command(&engine, NA_COMMAND_CONNECT);

    while (engine.status != NA_ENGINE_STOPPED) {
        na_command_t command = InterlockedCompareExchange(&stop_requested, 0, 0) != 0 ? NA_COMMAND_STOP
            : interactive ? console_command() : NA_COMMAND_NONE;
        if (!cfg->enabled && (command == NA_COMMAND_CONNECT || command == NA_COMMAND_REAUTH)) {
            run_log(cfg, NA_LOG_WARN, "认证已停用，忽略认证请求：请在 config.json 中把 enabled 改成 true 后重新运行");
            command = NA_COMMAND_NONE;
        }
        if (command == NA_COMMAND_STOP) {
            na_win32_set_wait_pump(NULL, NULL, 0);
            na_win32_console_line("正在注销...");
        }
        na_engine_command(&engine, command);
        const uint64_t next = na_engine_step(&engine);
        if (engine.status == NA_ENGINE_STOPPED) break;
        const uint64_t now = na_pf_monotonic_ms();
        if (next > now) {
            const uint64_t wait = next - now;
            na_pf_sleep_ms(wait < COMMAND_POLL_MS ? (uint32_t)wait : COMMAND_POLL_MS);
        }
    }
    na_win32_set_wait_pump(NULL, NULL, 0);
    na_flow_session_release(&engine.flow, &engine.session);
    if (g_console_cleanup_done != NULL) SetEvent(g_console_cleanup_done);
    InterlockedExchange(&g_console_handler_closing, 1);
    SetConsoleCtrlHandler(on_console_control, FALSE);
    while (InterlockedCompareExchange(&g_console_handler_inflight, 0, 0) != 0) {
        Sleep(1);
    }
    if (g_console_cleanup_done != NULL) {
        CloseHandle(g_console_cleanup_done);
        g_console_cleanup_done = NULL;
    }
    if (session_owner != NULL) CloseHandle(session_owner);
    free(session_path);
    return engine.term_status == NA_TERM_UNCONFIRMED ? 1 : 0;
}

int na_console_main(int argc, wchar_t** argv)
{
    int rc = 0;
    if (argc == 2 && (_wcsicmp(argv[1], L"--help") == 0 || _wcsicmp(argv[1], L"-h") == 0)) {
        usage(stdout);
        goto done;
    }

    struct na_config cfg;
    na_config_defaults(&cfg);
    if (argc == 3 && _wcsicmp(argv[1], L"--check-config") == 0) {
        if (!load_config(argv[2], &cfg)) {
            rc = 1;
            goto done;
        }
        puts("Configuration OK");
        goto done;
    }

    /* A double-clicked or bare --headless binary has no subcommand: run ./config.json. */
    const bool run = argc == 1 || (argc >= 2 && _wcsicmp(argv[1], L"run") == 0);
    const bool once = argc >= 2 && _wcsicmp(argv[1], L"once") == 0;
    if (!run && !once) {
        usage(stderr);
        rc = 2;
        goto done;
    }
    const wchar_t* config_path = NULL;
    const wchar_t* url_arg = NULL;
    for (int i = 2; i < argc; ++i) {
        if (_wcsicmp(argv[i], L"--probe-url") == 0 && url_arg == NULL && i + 1 < argc) {
            url_arg = argv[++i];
        } else if (config_path == NULL && argv[i][0] != L'-') {
            config_path = argv[i];
        } else {
            usage(stderr);
            rc = 2;
            goto done;
        }
    }
    na_url_t url;
    if (!probe_url(url_arg, &url)) {
        fputs("Invalid probe URL. Use a plain HTTP URL.\n", stderr);
        rc = 2;
        goto done;
    }
    if (run && config_path == NULL) config_path = L"config.json";
    if (run) {
        na_win32_console_line("ESNetauth_Pro v" NA_VERSION);
        na_win32_console_path("配置文件: ", config_path);
    }
    if (run && config_path != NULL && !config_exists(config_path)) {
        if (write_default_config(config_path)) {
            na_win32_console_path("已创建默认配置文件: ", config_path);
            na_win32_console_line("请填写账号和密码，并把 enabled 改成 true，然后重新运行本程序。");
        } else {
            na_win32_console_path("无法创建配置文件: ", config_path);
        }
        pause_if_interactive("按任意键退出...");
        goto done;
    }
    if (config_path != NULL && !load_config(config_path, &cfg)) {
        if (run) {
            na_config_defaults(&cfg);
            run_log(&cfg, NA_LOG_WARN, "配置无效，无法读取配置文件");
            pause_if_interactive("按任意键退出...");
        }
        rc = 1;
        goto done;
    }
    rc = once ? probe_once(&cfg, &url) : run_client(&cfg, &url, config_path);

done:
    fflush(stdout);
    fflush(stderr);
    return rc;
}
