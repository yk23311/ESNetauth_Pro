#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <winhttp.h>
#include <iphlpapi.h>

#ifndef INTERNET_OPTION_SETTINGS_CHANGED
#define INTERNET_OPTION_SETTINGS_CHANGED 39
#endif
#ifndef INTERNET_OPTION_REFRESH
#define INTERNET_OPTION_REFRESH 37
#endif
#ifndef LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR
#define LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR 0x00000100
#endif
#ifndef LOAD_LIBRARY_SEARCH_SYSTEM32
#define LOAD_LIBRARY_SEARCH_SYSTEM32 0x00000800
#endif
BOOL WINAPI InternetSetOptionW(HINTERNET hInternet, DWORD dwOption, LPVOID lpBuffer, DWORD dwBufferLength);

#include "websrv.h"
#include "proxy.h"
#include "tun_health.h"
#include "links.h"
#include "mihomo_dll.h"

#include "adapter_win32.h"
#include "win32_internal.h"
#include "platform_if/platform.h"
#include "config/json.h"

#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define PROXY_PORT 7899
#define PROXY_API_PORT 9099
#define PROXY_SETTINGS_FILE "proxy.json"
#define PROXY_BYPASS_FILE "bypass_processes.txt"
#define PROXY_BYPASS_DEFAULT_FILE "bypass_processes.default.txt"
#define PROXY_RULES_FILE "rules.txt"
#define PROXY_RULES_DEFAULT_FILE "rules.default.txt"
#define PROXY_SUB_FILE "proxy-subscription.yaml"
#define PROXY_NODES_FILE "proxy-nodes.yaml"
#define PROXY_ROUTES_FILE "proxy-links.yaml"
#define PROXY_ROUTES_DEBOUNCE_MS 350u
#define TUN_PROBE_MS 2000u
#define TUN_CONFIRM_SAMPLES 3u
#define TUN_RETRY_MS 20000u
#define TUN_MAX_ATTEMPTS 2u
#define TUN_REARM_MS 60000u
#define PROXY_CONFIG_FILE "proxy-mihomo.yaml"
#define PROXY_JOURNAL_FILE "proxy.na-tmp-provider"
#define PROXY_LOG_FILE "proxy-mihomo.log"
#define PROXY_SUB_LIMIT (4u * 1024u * 1024u)
#define PROXY_BYPASS_LIMIT (256u * 1024u)
#define PROXY_RULES_LIMIT (1024u * 1024u)
#define PROXY_RULES_LINE_MAX 1024u
#define PROXY_RULES_MAX 4096u
#define PROXY_SUB_UA "clash-verge/v2.2.3"
#define PROXY_DELAY_URL "https://www.gstatic.com/generate_204"
#define PROXY_HEALTH_URL "https://www.gstatic.com/generate_204"
#define PROXY_BYPASS_MAX 64u
#define PROXY_BYPASS_ITEM_LEN 128u
#define PROXY_BYPASS_ITEM_CAP (PROXY_BYPASS_ITEM_LEN + 1u)

struct bypass_list {
    char items[PROXY_BYPASS_MAX][PROXY_BYPASS_ITEM_CAP];
    size_t count;
};

struct proxy_job;
/* Cancellation detaches the owner immediately. A worker inside a synchronous
 * WinHTTP call retains the sole slot until it has actually finished its I/O. */
static volatile LONG g_worker_busy;

struct route_config {
    char* yaml;
    uint64_t generation;
    size_t count;
    bool eth, wifi;
};

struct routing_settings {
    bool cn_domain, cn_ip, cn_aggregate;
    bool windows_direct, windows_update_aggregate;
};

/* Runtime-only. A generation identifies the active core, never a Windows
 * interface. Neither the binding stamp nor the driver event is persisted. */
enum tun_state {
    TUN_CHECKING, TUN_HEALTHY, TUN_OFFLINE, TUN_UNKNOWN,
    TUN_DEGRADED, TUN_RECOVERING, TUN_FAILED
};

struct tun_watch {
    enum tun_state state;
    unsigned generation;
    uint64_t stamp, next_probe, retry_after, healthy_since;
    unsigned attempts, faults;
    enum na_tun_health last_sample;
    uint64_t last_stamp, last_links;
    bool rebind, retry_start;
};

struct na_proxy {
    na_web_t* app;
    char dir[1024];
    char settings_path[1100];
    char bypass_path[1100];
    char rules_path[1100];
    char sub_path[1100];
    char nodes_path[1100];
    char routes_path[1100];
    struct route_config routes;
    uint64_t routes_due;
    uint64_t next_primary_check;
    char bound_interface[sizeof ((na_adapter_t*)0)->name];
    unsigned bound_type;
    bool waiting_for_links;
    bool waiting_for_primary;
    bool pause_pending;
    char journal_path[1100];
    uint32_t provider_generation;
    bool recovery_pending;
    char yaml_path[1100];
    char log_path[1100];
    char mihomo_path[1100];
    bool credentials_locked;
    char secret[80];

    char sub_url[2048];
    char mode[16];
    bool want_system_proxy;
    bool want_tun;
    struct tun_watch tun;
    bool link_aggregation; /* 直连按可用线路加权分配 */
    bool network_proxy;    /* 网络代理：使用订阅节点 */
    bool pin_proxy;        /* 订阅节点、健康检查和测速只走主网卡 */
    struct routing_settings routing;
    struct bypass_list bypass;
    char updated_at[40];
    unsigned long long upload, download, total;
    long long expire;
    int node_count;
    char import_name[260]; /* 非空 = 节点来自导入的 Clash 配置 */
    char last_error[300];
    char rules_warning[512];

    bool prev_saved;
    bool prev_enable_present;
    bool prev_server_present;
    unsigned long prev_enable;
    char prev_server[32768 * 3]; /* full REG_SZ in UTF-8 */
    uint64_t next_restore;

    struct proxy_job* job;
    unsigned job_id;
    char job_error[320];
    char* job_result;

    DWORD pid;
    bool running;
    bool api_ready;
    bool stop_unconfirmed;
    bool system_proxy_now;
    uint64_t next_api_probe;
    uint64_t next_retry;
};

/* Process-wide singleton for mihomo.dll (Go c-shared runtime must stay loaded once loaded). */
typedef struct {
    INIT_ONCE init_once;
    CRITICAL_SECTION lock;
    HMODULE volatile mod;
    mihomo_set_log_file_fn set_log_file;
    mihomo_validate_provider_fn validate_provider;
    mihomo_start_fn start;
    mihomo_stop_fn stop;
    mihomo_is_running_fn is_running;
    mihomo_copy_last_error_fn copy_last_error;
    mihomo_last_error_fn last_error;
    mihomo_version_fn version;
    mihomo_connections_fn connections;
    mihomo_cancel_delay_fn cancel_delay;
} mihomo_dll_t;

static mihomo_dll_t g_mihomo = {.init_once = INIT_ONCE_STATIC_INIT};

static BOOL CALLBACK init_mihomo_lock(PINIT_ONCE once, PVOID param, PVOID* ctx)
{
    (void)once;
    (void)param;
    (void)ctx;
    InitializeCriticalSection(&g_mihomo.lock);
    return TRUE;
}

static void ensure_mihomo_lock(void)
{
    (void)InitOnceExecuteOnce(&g_mihomo.init_once, init_mihomo_lock, NULL, NULL);
}

static bool mihomo_dll_loaded(void)
{
    return InterlockedCompareExchangePointer((PVOID volatile*)&g_mihomo.mod, NULL, NULL) != NULL;
}

static bool has_dll_extension(const char* path)
{
    if (path == NULL) return false;
    const size_t len = strlen(path);
    return len > 4 && _stricmp(path + len - 4, ".dll") == 0;
}

static bool ensure_mihomo_dll(const char* dll_path, char* err, size_t errcap)
{
    ensure_mihomo_lock();
    EnterCriticalSection(&g_mihomo.lock);
    if (mihomo_dll_loaded()) {
        LeaveCriticalSection(&g_mihomo.lock);
        return true;
    }

    if (!has_dll_extension(dll_path)) {
        LeaveCriticalSection(&g_mihomo.lock);
        snprintf(err, errcap, "mihomo 模块路径必须为 .dll 文件");
        return false;
    }

    wchar_t* wp = na_win32_wide(dll_path);
    if (wp == NULL) {
        LeaveCriticalSection(&g_mihomo.lock);
        snprintf(err, errcap, "路径转换失败");
        return false;
    }

    const DWORD full_need = GetFullPathNameW(wp, 0, NULL, NULL);
    if (full_need == 0) {
        const DWORD path_err = GetLastError();
        free(wp);
        LeaveCriticalSection(&g_mihomo.lock);
        snprintf(err, errcap, "规范化 mihomo.dll 路径失败 (%lu)", (unsigned long)path_err);
        return false;
    }
    wchar_t* full_w = (wchar_t*)malloc((size_t)full_need * sizeof(wchar_t));
    if (full_w == NULL) {
        free(wp);
        LeaveCriticalSection(&g_mihomo.lock);
        snprintf(err, errcap, "内存不足");
        return false;
    }
    const DWORD full_len = GetFullPathNameW(wp, full_need, full_w, NULL);
    const DWORD path_err = GetLastError();
    free(wp);
    if (full_len == 0 || full_len >= full_need) {
        free(full_w);
        LeaveCriticalSection(&g_mihomo.lock);
        snprintf(err, errcap, "规范化 mihomo.dll 路径失败 (%lu)", (unsigned long)path_err);
        return false;
    }

    HMODULE mod = LoadLibraryExW(full_w, NULL,
                                 LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    const DWORD load_err = GetLastError();
    free(full_w);
    if (mod == NULL) {
        LeaveCriticalSection(&g_mihomo.lock);
        snprintf(err, errcap, "加载 mihomo.dll 失败 (%lu)", (unsigned long)load_err);
        return false;
    }

    union { FARPROC raw; mihomo_set_log_file_fn fn; } p_log = { GetProcAddress(mod, "mihomo_set_log_file") };
    union { FARPROC raw; mihomo_validate_provider_fn fn; } validate = { GetProcAddress(mod, "mihomo_validate_provider") };
    union { FARPROC raw; mihomo_start_fn fn; } p_start = { GetProcAddress(mod, "mihomo_start") };
    union { FARPROC raw; mihomo_stop_fn fn; } p_stop = { GetProcAddress(mod, "mihomo_stop") };
    union { FARPROC raw; mihomo_is_running_fn fn; } p_running = { GetProcAddress(mod, "mihomo_is_running") };
    union { FARPROC raw; mihomo_copy_last_error_fn fn; } p_copy_err = { GetProcAddress(mod, "mihomo_copy_last_error") };
    union { FARPROC raw; mihomo_last_error_fn fn; } p_last_err = { GetProcAddress(mod, "mihomo_last_error") };
    union { FARPROC raw; mihomo_version_fn fn; } p_ver = { GetProcAddress(mod, "mihomo_version") };

    if (p_start.fn == NULL || p_stop.fn == NULL || p_running.fn == NULL) {
        FreeLibrary(mod);
        LeaveCriticalSection(&g_mihomo.lock);
        snprintf(err, errcap, "mihomo.dll 缺少必要导出符号（mihomo_start/mihomo_stop/mihomo_is_running）");
        return false;
    }

    /* Publish all function pointers before atomically publishing g_mihomo.mod. */
    g_mihomo.set_log_file = p_log.fn;
    g_mihomo.validate_provider = validate.fn;
    g_mihomo.start = p_start.fn;
    g_mihomo.stop = p_stop.fn;
    g_mihomo.is_running = p_running.fn;
    g_mihomo.copy_last_error = p_copy_err.fn;
    g_mihomo.last_error = p_last_err.fn;
    union { FARPROC raw; mihomo_connections_fn fn; } snapshot = { GetProcAddress(mod, "mihomo_connections") };
    union { FARPROC raw; mihomo_cancel_delay_fn fn; } cancel = { GetProcAddress(mod, "mihomo_cancel_delay") };
    g_mihomo.connections = snapshot.fn;
    g_mihomo.cancel_delay = cancel.fn;
    g_mihomo.version = p_ver.fn;
    (void)InterlockedExchangePointer((PVOID volatile*)&g_mihomo.mod, mod);
    LeaveCriticalSection(&g_mihomo.lock);
    return true;
}

static void fetch_mihomo_error(char* out, size_t cap)
{
    if (out == NULL || cap == 0) return;
    out[0] = '\0';
    if (!mihomo_dll_loaded()) return;
    if (g_mihomo.copy_last_error != NULL) {
        (void)g_mihomo.copy_last_error(out, (int)cap);
    } else if (g_mihomo.last_error != NULL) {
        const char* s = g_mihomo.last_error();
        if (s != NULL) snprintf(out, cap, "%s", s);
    }
}

static bool detect_mihomo(struct na_proxy* p);

static bool proxy_core_needed(const struct na_proxy* p)
{
    return p->link_aggregation || p->network_proxy;
}

static bool proxy_pinned(const struct na_proxy* p)
{
    return p->network_proxy && p->pin_proxy;
}

typedef struct { char* data; size_t len, cap; bool failed; } abuf;

static void abuf_add(abuf* b, const char* s, size_t n)
{
    if (b->failed) return;
    if (n >= SIZE_MAX - b->len) { b->failed = true; return; }
    if (b->len + n + 1 > b->cap) {
        size_t cap = b->cap ? b->cap : 256;
        while (cap < b->len + n + 1) {
            if (cap > SIZE_MAX / 2) { b->failed = true; return; }
            cap *= 2;
        }
        char* grown = (char*)realloc(b->data, cap);
        if (grown == NULL) { b->failed = true; return; }
        b->data = grown;
        b->cap = cap;
    }
    if (n) memcpy(b->data + b->len, s, n);
    b->len += n;
    b->data[b->len] = '\0';
}

static void abuf_adds(abuf* b, const char* s) { abuf_add(b, s, strlen(s)); }

static void abuf_printf(abuf* b, const char* fmt, ...)
{
    char tmp[2048];
    va_list ap;
    va_start(ap, fmt);
    const int n = vsnprintf(tmp, sizeof tmp, fmt, ap);
    va_end(ap);
    if (n < 0) { b->failed = true; return; }
    abuf_add(b, tmp, (size_t)n < sizeof tmp ? (size_t)n : sizeof tmp - 1);
}

static void abuf_yaml_dq(abuf* b, const char* s)
{
    abuf_adds(b, "\"");
    for (; *s != '\0'; ++s) {
        if (*s == '"' || *s == '\\') { char e[2] = {'\\', *s}; abuf_add(b, e, 2); }
        else abuf_add(b, s, 1);
    }
    abuf_adds(b, "\"");
}

static const char* jb(bool value) { return value ? "true" : "false"; }

static void set_text(char* out, size_t cap, const char* text)
{
    if (cap == 0) return;
    if (text == NULL) text = "";
    size_t n = strlen(text);
    if (n >= cap) n = cap - 1;
    memcpy(out, text, n);
    out[n] = '\0';
}

/* ------------------------------------------------------------------ paths */

static void dir_of(const char* path, char* out, size_t cap)
{
    snprintf(out, cap, "%s", path);
    char* slash = strrchr(out, '\\');
    char* alt = strrchr(out, '/');
    if (alt != NULL && (slash == NULL || alt > slash)) slash = alt;
    if (slash != NULL) *slash = '\0';
    else set_text(out, cap, ".");
}

static void join_path(char* out, size_t cap, const char* dir, const char* name)
{
    snprintf(out, cap, "%s\\%s", dir, name);
}

static bool file_exists(const char* path)
{
    wchar_t* w = na_win32_wide(path);
    if (w == NULL) return false;
    const DWORD attrs = GetFileAttributesW(w);
    free(w);
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

static bool get_exe_dir(char* out, size_t cap)
{
    if (out == NULL || cap == 0) return false;
    out[0] = '\0';
    wchar_t exe_w[4096];
    const DWORD n = GetModuleFileNameW(NULL, exe_w, (DWORD)(sizeof exe_w / sizeof exe_w[0]));
    if (n == 0 || n >= (DWORD)(sizeof exe_w / sizeof exe_w[0])) return false;
    char* exe_u = na_win32_utf8(exe_w);
    if (exe_u == NULL) return false;
    dir_of(exe_u, out, cap);
    free(exe_u);
    return out[0] != '\0';
}

static bool find_template_file(const struct na_proxy* p, const char* default_name, char* out, size_t cap)
{
    if (out == NULL || cap == 0) return false;
    out[0] = '\0';
    char exe_dir[1024];
    if (get_exe_dir(exe_dir, sizeof exe_dir)) {
        join_path(out, cap, exe_dir, default_name);
        if (file_exists(out)) return true;
    }
    if (p != NULL && p->dir[0] != '\0') {
        join_path(out, cap, p->dir, default_name);
        if (file_exists(out)) return true;
    }
    out[0] = '\0';
    return false;
}

static bool ensure_rules_file(struct na_proxy* p)
{
    if (p == NULL || p->rules_path[0] == '\0') return false;
    if (file_exists(p->rules_path)) return true;

    char tpl_path[1100];
    if (find_template_file(p, PROXY_RULES_DEFAULT_FILE, tpl_path, sizeof tpl_path)) {
        char* raw = NULL;
        size_t len = 0;
        if (na_pf_file_read(tpl_path, PROXY_RULES_LIMIT, &raw, &len)) {
            const bool created = na_pf_file_create(p->rules_path, raw, len);
            free(raw);
            if (created) {
                if (p->app != NULL) {
                    na_web_log(p->app, NA_LOG_INFO,
                               PROXY_RULES_FILE " 缺失，已从默认模板 " PROXY_RULES_DEFAULT_FILE " 自动恢复");
                }
                p->rules_warning[0] = '\0';
                return true;
            }
            if (file_exists(p->rules_path)) return true;
            if (p->app != NULL) {
                na_web_log(p->app, NA_LOG_WARN,
                           "警告：" PROXY_RULES_FILE " 缺失，且从 " PROXY_RULES_DEFAULT_FILE
                           " 自动恢复失败，已跳过自定义分流规则");
            }
            set_text(p->rules_warning, sizeof p->rules_warning,
                     PROXY_RULES_FILE " 缺失且自动恢复失败，已跳过自定义分流规则");
            return false;
        }
        if (p->app != NULL) {
            na_web_log(p->app, NA_LOG_WARN,
                       "警告：" PROXY_RULES_FILE " 缺失，且无法读取默认模板 " PROXY_RULES_DEFAULT_FILE
                       "，已跳过自定义分流规则");
        }
        set_text(p->rules_warning, sizeof p->rules_warning,
                 PROXY_RULES_FILE " 缺失且无法读取 " PROXY_RULES_DEFAULT_FILE
                 "，已跳过自定义分流规则");
        return false;
    }

    if (p->app != NULL) {
        na_web_log(p->app, NA_LOG_WARN,
                   "警告：未找到 " PROXY_RULES_FILE " 与默认模板 " PROXY_RULES_DEFAULT_FILE
                   "，已跳过自定义分流规则。请放回 " PROXY_RULES_DEFAULT_FILE " 或编辑 " PROXY_RULES_FILE);
    }
    set_text(p->rules_warning, sizeof p->rules_warning,
             "未找到 " PROXY_RULES_FILE " 与 " PROXY_RULES_DEFAULT_FILE
             "，已跳过自定义分流规则");
    return false;
}

static bool ensure_bypass_file(struct na_proxy* p)
{
    if (p == NULL || p->bypass_path[0] == '\0') return false;
    if (file_exists(p->bypass_path)) return true;

    char tpl_path[1100];
    if (!find_template_file(p, PROXY_BYPASS_DEFAULT_FILE, tpl_path, sizeof tpl_path)) return false;
    char* raw = NULL;
    size_t len = 0;
    if (!na_pf_file_read(tpl_path, PROXY_BYPASS_LIMIT, &raw, &len)) {
        if (p->app != NULL) {
            na_web_log(p->app, NA_LOG_WARN,
                       PROXY_BYPASS_FILE " 缺失，且无法读取默认模板 " PROXY_BYPASS_DEFAULT_FILE);
        }
        return false;
    }
    const bool created = na_pf_file_create(p->bypass_path, raw, len);
    free(raw);
    if (created) {
        if (p->app != NULL) {
            na_web_log(p->app, NA_LOG_INFO,
                       PROXY_BYPASS_FILE " 缺失，已从默认模板 " PROXY_BYPASS_DEFAULT_FILE " 自动恢复");
        }
        return true;
    }
    return file_exists(p->bypass_path);
}

/* ---------------------------------------------------------------- settings */

static bool bypass_name_valid_chars(const char* s, size_t len)
{
    for (size_t i = 0; i < len; ++i) {
        const unsigned char c = (unsigned char)s[i];
        if (c < 0x20u || c == 0x7fu || c == ',' || c == '/' || c == '\\') return false;
    }
    return true;
}

static bool bypass_name_is_pure_wildcard(const char* s, size_t len)
{
    if (len == 0) return false;
    for (size_t i = 0; i < len; ++i) {
        if (s[i] != '*' && s[i] != '?') return false;
    }
    return true;
}

static bool bypass_list_contains_ci(const struct bypass_list* list, const char* name)
{
    for (size_t i = 0; i < list->count; ++i) {
        if (_stricmp(list->items[i], name) == 0) return true;
    }
    return false;
}

static bool bypass_list_equal(const struct bypass_list* a, const struct bypass_list* b)
{
    if (a->count != b->count) return false;
    for (size_t i = 0; i < a->count; ++i) {
        if (strcmp(a->items[i], b->items[i]) != 0) return false;
    }
    return true;
}

static bool bypass_list_try_add(struct bypass_list* out, const char* raw, size_t raw_len,
                                bool strict, char* err, size_t errcap, const char** warn_reason)
{
    if (warn_reason != NULL) *warn_reason = NULL;
    const char* start = raw;
    const char* end = raw + raw_len;
    while (start < end && (*start == ' ' || *start == '\t' || *start == '\r' || *start == '\n')) ++start;
    while (end > start && (end[-1] == ' ' || end[-1] == '\t' || end[-1] == '\r' || end[-1] == '\n')) --end;
    const size_t len = (size_t)(end - start);
    if (len == 0) return true;
    if (start[0] == '#') {
        if (strict) {
            if (err != NULL && errcap > 0) snprintf(err, errcap, "进程名不能以 # 开头（# 为注释行标记）");
            return false;
        }
        if (warn_reason != NULL) *warn_reason = "以 # 开头";
        return true;
    }
    if (len > PROXY_BYPASS_ITEM_LEN) {
        if (strict) {
            if (err != NULL && errcap > 0) {
                snprintf(err, errcap, "进程名长度不能超过 %u 个字符", (unsigned)PROXY_BYPASS_ITEM_LEN);
            }
            return false;
        }
        if (warn_reason != NULL) *warn_reason = "长度超过 128 字符";
        return true;
    }
    if (!bypass_name_valid_chars(start, len)) {
        if (strict) {
            if (err != NULL && errcap > 0) {
                snprintf(err, errcap, "进程名不能包含逗号、路径分隔符或控制字符");
            }
            return false;
        }
        if (warn_reason != NULL) *warn_reason = "包含逗号、路径分隔符或控制字符";
        return true;
    }
    if (bypass_name_is_pure_wildcard(start, len)) {
        if (strict) {
            if (err != NULL && errcap > 0) {
                snprintf(err, errcap, "进程名不能仅由通配符 * 或 ? 组成");
            }
            return false;
        }
        if (warn_reason != NULL) *warn_reason = "纯通配符项";
        return true;
    }
    char trimmed[PROXY_BYPASS_ITEM_CAP];
    memcpy(trimmed, start, len);
    trimmed[len] = '\0';
    if (bypass_list_contains_ci(out, trimmed)) return true;
    if (out->count >= PROXY_BYPASS_MAX) {
        if (strict) {
            if (err != NULL && errcap > 0) {
                snprintf(err, errcap, "不走代理的进程数量不能超过 %u 个", (unsigned)PROXY_BYPASS_MAX);
            }
            return false;
        }
        if (warn_reason != NULL) *warn_reason = "超出最多 64 项上限";
        return false;
    }
    memcpy(out->items[out->count], trimmed, len + 1);
    ++out->count;
    return true;
}

static bool parse_bypass_array(na_web_t* app, const na_json_t* arr, bool strict,
                               struct bypass_list* out, char* err, size_t errcap)
{
    memset(out, 0, sizeof(*out));
    if (!na_json_is_array(arr)) {
        if (err != NULL && errcap > 0) snprintf(err, errcap, "bypass_processes 必须是字符串数组");
        return false;
    }
    for (size_t idx = 0;; ++idx) {
        const na_json_t* elem = na_json_at(arr, idx);
        if (elem == NULL) break;
        const char* raw = na_json_str(elem);
        if (raw == NULL) {
            if (strict) {
                if (err != NULL && errcap > 0) snprintf(err, errcap, "bypass_processes 每项必须是字符串");
                return false;
            }
            if (app != NULL) {
                char msg[160];
                snprintf(msg, sizeof msg, "proxy.json bypass_processes 第 %zu 项不是字符串，已忽略", idx + 1);
                na_web_log(app, NA_LOG_WARN, msg);
            }
            continue;
        }
        const char* warn_reason = NULL;
        const bool ok = bypass_list_try_add(out, raw, strlen(raw), strict, err, errcap, &warn_reason);
        if (!ok) {
            if (strict) return false;
            if (app != NULL && warn_reason != NULL) {
                char msg[160];
                snprintf(msg, sizeof msg, "proxy.json bypass_processes 第 %zu 项%s，其余项已截断",
                         idx + 1, warn_reason);
                na_web_log(app, NA_LOG_WARN, msg);
            }
            break;
        }
        if (!strict && warn_reason != NULL && app != NULL) {
            char msg[160];
            snprintf(msg, sizeof msg, "proxy.json bypass_processes 第 %zu 项无效（%s），已跳过",
                     idx + 1, warn_reason);
            na_web_log(app, NA_LOG_WARN, msg);
        }
    }
    return true;
}

static void bypass_parse_buffer(na_web_t* app, const char* raw, size_t len,
                                struct bypass_list* out, bool log_warnings)
{
    memset(out, 0, sizeof(*out));
    if (raw == NULL || len == 0) return;
    const char* cur = raw;
    const char* end = raw + len;
    if (len >= 3 && (unsigned char)cur[0] == 0xEF && (unsigned char)cur[1] == 0xBB &&
        (unsigned char)cur[2] == 0xBF) {
        cur += 3;
    }
    size_t line_no = 0;
    while (cur < end) {
        ++line_no;
        const char* nl = (const char*)memchr(cur, '\n', (size_t)(end - cur));
        const char* line_end = nl != NULL ? nl : end;
        const char* s = cur;
        const char* e = line_end;
        while (s < e && (*s == ' ' || *s == '\t' || *s == '\r')) ++s;
        while (e > s && (e[-1] == ' ' || e[-1] == '\t' || e[-1] == '\r')) --e;
        cur = nl != NULL ? nl + 1 : end;
        if (s == e || *s == '#') continue;

        const char* warn_reason = NULL;
        const bool ok = bypass_list_try_add(out, s, (size_t)(e - s), false, NULL, 0, &warn_reason);
        if (!ok) {
            if (log_warnings && app != NULL && warn_reason != NULL) {
                char msg[160];
                snprintf(msg, sizeof msg, "bypass_processes.txt 第 %zu 行%s，其余行已截断",
                         line_no, warn_reason);
                na_web_log(app, NA_LOG_WARN, msg);
            }
            break;
        }
        if (log_warnings && app != NULL && warn_reason != NULL) {
            char msg[160];
            snprintf(msg, sizeof msg, "bypass_processes.txt 第 %zu 行无效（%s），已跳过",
                     line_no, warn_reason);
            na_web_log(app, NA_LOG_WARN, msg);
        }
    }
}

static bool bypass_disk_matches(const struct na_proxy* p, const struct bypass_list* target)
{
    if (p == NULL || p->bypass_path[0] == '\0' || !file_exists(p->bypass_path)) return false;
    char* raw = NULL;
    size_t len = 0;
    if (!na_pf_file_read(p->bypass_path, PROXY_BYPASS_LIMIT, &raw, &len)) return false;
    struct bypass_list disk = {0};
    bypass_parse_buffer(NULL, raw, len, &disk, false);
    free(raw);
    return bypass_list_equal(&disk, target);
}

static bool bypass_save_ex(struct na_proxy* p, bool* out_written)
{
    if (out_written != NULL) *out_written = false;

    char* old_raw = NULL;
    size_t old_len = 0;
    const bool existed = file_exists(p->bypass_path);
    if (existed && na_pf_file_read(p->bypass_path, PROXY_BYPASS_LIMIT, &old_raw, &old_len)) {
        struct bypass_list disk = {0};
        bypass_parse_buffer(NULL, old_raw, old_len, &disk, false);
        if (bypass_list_equal(&disk, &p->bypass)) {
            free(old_raw);
            return true;
        }
    }

    abuf b = {0};
    bool kept_comment = false;
    if (old_raw != NULL && old_len > 0) {
        const char* cur = old_raw;
        const char* end = old_raw + old_len;
        if (old_len >= 3 && (unsigned char)cur[0] == 0xEF && (unsigned char)cur[1] == 0xBB &&
            (unsigned char)cur[2] == 0xBF) {
            cur += 3;
        }
        bool saw_entry = false;
        bool last_was_blank = false;
        while (cur < end) {
            const char* nl = (const char*)memchr(cur, '\n', (size_t)(end - cur));
            const char* line_end = nl != NULL ? nl : end;
            const char* raw_end = line_end;
            if (raw_end > cur && raw_end[-1] == '\r') --raw_end;
            const char* s = cur;
            const char* e = raw_end;
            while (s < e && (*s == ' ' || *s == '\t')) ++s;
            while (e > s && (e[-1] == ' ' || e[-1] == '\t')) --e;
            if (s < e && *s == '#') {
                abuf_add(&b, cur, (size_t)(raw_end - cur));
                abuf_adds(&b, "\n");
                kept_comment = true;
                last_was_blank = false;
            } else if (s == e) {
                if (kept_comment && !saw_entry && !last_was_blank) {
                    abuf_adds(&b, "\n");
                    last_was_blank = true;
                }
            } else {
                saw_entry = true;
            }
            cur = nl != NULL ? nl + 1 : end;
        }
    }
    free(old_raw);

    if (!kept_comment) {
        abuf_adds(&b, "# 不走代理的进程名单（直连，仅 rule 分流模式且开启网络代理时生效）\n");
        abuf_adds(&b, "# 每行一个进程名，支持 * 与 ? 通配符；允许空行与 # 注释行（UTF-8）\n");
    }
    for (size_t i = 0; i < p->bypass.count; ++i) {
        abuf_adds(&b, p->bypass.items[i]);
        abuf_adds(&b, "\n");
    }
    if (b.failed || b.data == NULL) {
        free(b.data);
        na_web_log(p->app, NA_LOG_WARN, "无法保存直连进程名单 bypass_processes.txt（内存不足）");
        return false;
    }
    const bool ok = na_pf_file_replace(p->bypass_path, b.data, b.len);
    free(b.data);
    if (!ok) {
        na_web_log(p->app, NA_LOG_WARN, "无法保存直连进程名单 bypass_processes.txt");
    } else if (out_written != NULL) {
        *out_written = true;
    }
    return ok;
}

static bool bypass_save(struct na_proxy* p)
{
    return bypass_save_ex(p, NULL);
}

static void bypass_load_file(struct na_proxy* p)
{
    memset(&p->bypass, 0, sizeof(p->bypass));
    char* raw = NULL;
    size_t len = 0;
    if (!na_pf_file_read(p->bypass_path, PROXY_BYPASS_LIMIT, &raw, &len)) {
        if (p->app != NULL) na_web_log(p->app, NA_LOG_WARN, "无法读取 bypass_processes.txt，已使用空直连名单");
        return;
    }
    bypass_parse_buffer(p->app, raw, len, &p->bypass, true);
    free(raw);
}

static void bypass_reload_for_config(struct na_proxy* p)
{
    if (p == NULL || p->bypass_path[0] == '\0') return;
    if (!file_exists(p->bypass_path)) {
        (void)ensure_bypass_file(p);
    }
    if (file_exists(p->bypass_path)) {
        bypass_load_file(p);
    } else {
        memset(&p->bypass, 0, sizeof(p->bypass));
    }
}

static void settings_defaults(struct na_proxy* p)
{
    strcpy(p->mode, "rule");
    p->want_system_proxy = false;
    p->want_tun = false;
    p->link_aggregation = false;
    p->network_proxy = false;
    p->pin_proxy = false;
    p->routing = (struct routing_settings){
        .cn_domain = true, .cn_ip = true, .cn_aggregate = true,
        .windows_direct = true, .windows_update_aggregate = true
    };
    memset(&p->bypass, 0, sizeof(p->bypass));
}

static struct routing_settings read_routing_settings(const na_json_t* j, struct routing_settings current)
{
    return (struct routing_settings){
        .cn_domain = na_json_bool(na_json_get(j, "cn_domain"), current.cn_domain),
        .cn_ip = na_json_bool(na_json_get(j, "cn_ip"), current.cn_ip),
        .cn_aggregate = na_json_bool(na_json_get(j, "cn_aggregate"), current.cn_aggregate),
        .windows_direct = na_json_bool(na_json_get(j, "windows_direct"), current.windows_direct),
        .windows_update_aggregate = na_json_bool(na_json_get(j, "windows_update_aggregate"),
                                                current.windows_update_aggregate)
    };
}

static void write_routing_settings(na_json_writer_t* w, struct routing_settings r)
{
    na_json_write(w, ",\"cn_domain\":%s,\"cn_ip\":%s,\"cn_aggregate\":%s"
                     ",\"windows_direct\":%s,\"windows_update_aggregate\":%s",
                  jb(r.cn_domain), jb(r.cn_ip), jb(r.cn_aggregate),
                  jb(r.windows_direct), jb(r.windows_update_aggregate));
}

static void settings_make_secret(struct na_proxy* p)
{
    unsigned char raw[16];
    if (!na_pf_random(raw, sizeof raw)) {
        p->credentials_locked = true;
        na_web_log(p->app, NA_LOG_WARN, "无法生成代理凭据，已阻止代理启动");
        return;
    }
    static const char hex[] = "0123456789abcdef";
    for (size_t i = 0; i < sizeof raw; ++i) {
        p->secret[i * 2] = hex[raw[i] >> 4];
        p->secret[i * 2 + 1] = hex[raw[i] & 15];
    }
    p->secret[sizeof raw * 2] = '\0';
}

static bool settings_save(struct na_proxy* p)
{
    na_json_writer_t w = {0};
    if (p->credentials_locked) return false;
    char* url = na_pf_protect_text(p->sub_url);
    char* secret = na_pf_protect_text(p->secret);
    if (!url || !secret) {
        free(url);
        free(secret);
        na_web_log(p->app, NA_LOG_WARN, "无法保护代理凭据，已保留原配置");
        return false;
    }
    na_json_write(&w, "{\n\"subscription_url_dpapi\":");
    na_json_write_string(&w, url);
    free(url);
    na_json_write(&w, ",\n\"mode\":");
    na_json_write_string(&w, p->mode);
    na_json_write(&w, ",\n\"system_proxy\":%s,\n\"tun\":%s,\n\"link_aggregation\":%s,\n\"network_proxy\":%s,\n\"enabled\":%s",
                  jb(p->want_system_proxy), jb(p->want_tun), jb(p->link_aggregation), jb(p->network_proxy),
                  jb(proxy_core_needed(p)));
    na_json_write(&w, ",\n\"pin_proxy\":%s", jb(p->pin_proxy));
    write_routing_settings(&w, p->routing);
    na_json_write(&w, ",\n\"updated_at\":");
    na_json_write_string(&w, p->updated_at);
    na_json_write(&w, ",\n\"upload\":%llu,\n\"download\":%llu,\n\"total\":%llu,\n\"expire\":%lld",
                  p->upload, p->download, p->total, p->expire);
    na_json_write(&w, ",\n\"node_count\":%d", p->node_count);
    na_json_write(&w, ",\n\"provider_generation\":%u", (unsigned)p->provider_generation);
    na_json_write(&w, ",\n\"import_name\":");
    na_json_write_string(&w, p->import_name);
    na_json_write(&w, ",\n\"secret_dpapi\":");
    na_json_write_string(&w, secret);
    free(secret);
    na_json_write(&w, ",\n\"prev_saved\":%s,\n\"prev_enable\":%lu,\n\"prev_server\":", jb(p->prev_saved), p->prev_enable);
    na_json_write_string(&w, p->prev_server);
    na_json_write(&w, ",\n\"prev_enable_present\":%s,\n\"prev_server_present\":%s",
                  jb(p->prev_enable_present), jb(p->prev_server_present));
    na_json_write(&w, "\n}\n");
    char* text = na_json_finish(&w);
    const bool ok = text != NULL && na_pf_file_replace_private(p->settings_path, text, strlen(text));
    free(text);
    if (!ok) na_web_log(p->app, NA_LOG_WARN, "无法保存代理设置 proxy.json");
    return ok;
}

static void settings_load(struct na_proxy* p)
{
    settings_defaults(p);
    const bool bypass_txt_exists = file_exists(p->bypass_path);
    if (bypass_txt_exists) {
        bypass_load_file(p);
    }
    if (!file_exists(p->settings_path)) {
        if (!bypass_txt_exists && ensure_bypass_file(p)) {
            bypass_load_file(p);
        }
        return;
    }

    char* raw = NULL;
    size_t len = 0;
    if (!na_pf_file_read(p->settings_path, 1024u * 1024u, &raw, &len)) {
        na_web_log(p->app, NA_LOG_WARN, "无法读取 proxy.json，已使用默认代理设置");
        if (!bypass_txt_exists && ensure_bypass_file(p)) {
            bypass_load_file(p);
        }
        return;
    }
    na_json_t* j = na_json_parse(raw, NULL, 0);
    if (j == NULL) {
        na_web_log(p->app, NA_LOG_WARN, "解析 proxy.json 失败，已使用默认代理设置");
        free(raw);
        if (!bypass_txt_exists && ensure_bypass_file(p)) {
            bypass_load_file(p);
        }
        return;
    }
    const bool migrate_credentials = na_json_get(j, "subscription_url") || na_json_get(j, "secret");
    const char* s = na_json_str(na_json_get(j, "subscription_url"));
    if (na_json_get(j, "subscription_url_dpapi")) {
        if (!na_pf_unprotect_text(na_json_str(na_json_get(j, "subscription_url_dpapi")),
                                  p->sub_url, sizeof p->sub_url)) p->credentials_locked = true;
    } else if (s) set_text(p->sub_url, sizeof p->sub_url, s);
    s = na_json_str(na_json_get(j, "mode"));
    if (s != NULL && (strcmp(s, "rule") == 0 || strcmp(s, "global") == 0 || strcmp(s, "direct") == 0))
        set_text(p->mode, sizeof p->mode, s);
    p->want_system_proxy = na_json_bool(na_json_get(j, "system_proxy"), false);
    p->want_tun = na_json_bool(na_json_get(j, "tun"), false);
    p->pin_proxy = na_json_bool(na_json_get(j, "pin_proxy"), false);
    p->routing = read_routing_settings(j, p->routing);
    const na_json_t* la_node = na_json_get(j, "link_aggregation");
    const na_json_t* np_node = na_json_get(j, "network_proxy");
    if (la_node != NULL || np_node != NULL) {
        p->link_aggregation = na_json_bool(la_node, false);
        p->network_proxy = na_json_bool(np_node, false);
    } else {
        const bool legacy = na_json_bool(na_json_get(j, "enabled"), false);
        p->link_aggregation = legacy;
        p->network_proxy = legacy;
    }
    /* 一次性迁移：bypass_processes.txt 不存在但旧 proxy.json 含 bypass_processes 字段时迁出到 txt。 */
    bool migrated_bypass = false;
    if (!bypass_txt_exists) {
        const na_json_t* bp_node = na_json_get(j, "bypass_processes");
        if (bp_node != NULL) {
            if (na_json_is_array(bp_node)) {
                struct bypass_list migrated = {0};
                if (parse_bypass_array(p->app, bp_node, false, &migrated, NULL, 0)) {
                    p->bypass = migrated;
                    if (bypass_save(p)) {
                        migrated_bypass = true;
                        char msg[160];
                        snprintf(msg, sizeof msg,
                                 "已从 proxy.json 一次性迁移 %zu 项直连进程到 bypass_processes.txt",
                                 p->bypass.count);
                        na_web_log(p->app, NA_LOG_INFO, msg);
                    }
                }
            } else {
                na_web_log(p->app, NA_LOG_WARN, "proxy.json 中 bypass_processes 不是数组，已忽略");
            }
        }
    }
    s = na_json_str(na_json_get(j, "updated_at"));
    if (s != NULL) set_text(p->updated_at, sizeof p->updated_at, s);
    uint64_t v = 0;
    if (na_json_uint64(na_json_get(j, "provider_generation"), &v) && v <= UINT32_MAX)
        p->provider_generation = (uint32_t)v;
    if (na_json_uint64(na_json_get(j, "upload"), &v)) p->upload = v;
    if (na_json_uint64(na_json_get(j, "download"), &v)) p->download = v;
    if (na_json_uint64(na_json_get(j, "total"), &v)) p->total = v;
    long lv = 0;
    if (na_json_int(na_json_get(j, "expire"), &lv)) p->expire = (long long)lv;
    if (na_json_int(na_json_get(j, "node_count"), &lv)) p->node_count = (int)lv;
    s = na_json_str(na_json_get(j, "import_name"));
    if (s != NULL) set_text(p->import_name, sizeof p->import_name, s);
    s = na_json_str(na_json_get(j, "secret"));
    if (na_json_get(j, "secret_dpapi")) {
        if (!na_pf_unprotect_text(na_json_str(na_json_get(j, "secret_dpapi")),
                                  p->secret, sizeof p->secret)) p->credentials_locked = true;
    } else if (s) set_text(p->secret, sizeof p->secret, s);
    if (p->credentials_locked) {
        p->want_system_proxy = p->want_tun = p->link_aggregation = p->network_proxy = false;
        set_text(p->last_error, sizeof p->last_error, "无法读取代理凭据，请使用保存配置的 Windows 用户");
        na_web_log(p->app, NA_LOG_WARN, p->last_error);
    }
    p->prev_saved = na_json_bool(na_json_get(j, "prev_saved"), false);
    if (na_json_int(na_json_get(j, "prev_enable"), &lv)) p->prev_enable = (unsigned long)lv;
    s = na_json_str(na_json_get(j, "prev_server"));
    if (s != NULL) set_text(p->prev_server, sizeof p->prev_server, s);
    /* Legacy snapshots did not distinguish missing registry values. */
    p->prev_enable_present = na_json_bool(na_json_get(j, "prev_enable_present"), true);
    p->prev_server_present = na_json_bool(na_json_get(j, "prev_server_present"), p->prev_server[0] != '\0');
    na_json_free(j);
    free(raw);

    if (migrated_bypass || migrate_credentials) {
        /* 剥离 proxy.json 中旧 bypass_processes 字段，避免删除 txt 后旧名单复活。 */
        if (!settings_save(p)) {
            na_web_log(p->app, NA_LOG_WARN, "迁移 proxy.json 旧字段失败");
        }
    }
    if (!migrated_bypass && !bypass_txt_exists && ensure_bypass_file(p)) {
        bypass_load_file(p);
    }
}

/* --------------------------------------------------------------- WinHTTP */

typedef struct {
    char* body;
    size_t len;
    DWORD status;
    char userinfo[512];
} hresp;

/* The worker only owns request/response data. It never dereferences na_proxy,
 * touches the registry or commits files. The service loop is the sole writer. */
struct proxy_job {
    HANDLE thread;
    HMODULE module;
    volatile LONG refs;
    volatile LONG cancelled;
    ULONGLONG deadline;
    char url[2048]; /* empty = local delay request */
    char secret[80];
    wchar_t* path;
    const char* strip_prefix;
    hresp response;
    char error[256];
};

static bool job_expired(struct proxy_job* job)
{
    return job && (InterlockedCompareExchange(&job->cancelled, 0, 0) ||
                   GetTickCount64() >= job->deadline);
}

static void hresp_free(hresp* r)
{
    free(r->body);
    memset(r, 0, sizeof *r);
}

static bool request_time_left(HINTERNET req, struct proxy_job* job, ULONGLONG deadline, int max_wait)
{
    const ULONGLONG now = GetTickCount64();
    if (job_expired(job) || now >= deadline) return false;
    const int timeout = deadline - now < (ULONGLONG)max_wait ? (int)(deadline - now) : max_wait;
    return WinHttpSetTimeouts(req, timeout, timeout, timeout, timeout) != FALSE;
}

static bool winhttp_call(struct proxy_job* job, const wchar_t* host, uint16_t port, bool tls, const wchar_t* method,
                         const wchar_t* path, const wchar_t* headers, const char* body, size_t body_len,
                         hresp* out, char* err, size_t errcap)
{
    memset(out, 0, sizeof *out);
    bool ok = false;
    const ULONGLONG deadline = job ? job->deadline : GetTickCount64() + 2000u;
    HINTERNET ses = WinHttpOpen(L"ESNetauth_Pro/1.0", WINHTTP_ACCESS_TYPE_NO_PROXY,
                                WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (ses == NULL) { snprintf(err, errcap, "WinHttpOpen 失败 (%lu)", GetLastError()); return false; }
    const int timeout = job ? (job->url[0] ? 10000 : 185000) : 1200;
    (void)WinHttpSetTimeouts(ses, timeout, timeout, timeout, timeout);
    HINTERNET con = NULL, req = NULL;
    con = WinHttpConnect(ses, host, port, 0);
    if (con == NULL) { snprintf(err, errcap, "连接 %ls:%u 失败 (%lu)", host, (unsigned)port, GetLastError()); goto done; }
    req = WinHttpOpenRequest(con, method, path, NULL, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES,
                             tls ? WINHTTP_FLAG_SECURE : 0);
    if (req == NULL) { snprintf(err, errcap, "WinHttpOpenRequest 失败 (%lu)", GetLastError()); goto done; }
    if (headers != NULL) {
        (void)WinHttpAddRequestHeaders(req, headers, (DWORD)-1L, WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE);
    }
    if (!request_time_left(req, job, deadline, timeout)) { snprintf(err, errcap, "代理操作已取消或超时"); goto done; }
    if (!WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                            body != NULL ? (LPVOID)body : WINHTTP_NO_REQUEST_DATA, (DWORD)body_len, (DWORD)body_len, 0)) {
        snprintf(err, errcap, "发送请求失败 (%lu)", GetLastError());
        goto done;
    }
    if (!request_time_left(req, job, deadline, timeout) || !WinHttpReceiveResponse(req, NULL)) {
        snprintf(err, errcap, "接收响应失败或超时");
        goto done;
    }
    DWORD status = 0, status_size = sizeof status;
    if (!WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX,
                             &status, &status_size, WINHTTP_NO_HEADER_INDEX)) {
        snprintf(err, errcap, "读取状态码失败 (%lu)", GetLastError());
        goto done;
    }
    out->status = status;
    wchar_t info[512];
    DWORD info_size = sizeof info;
    if (WinHttpQueryHeaders(req, WINHTTP_QUERY_CUSTOM, L"subscription-userinfo", info, &info_size, NULL)) {
        WideCharToMultiByte(CP_UTF8, 0, info, -1, out->userinfo, sizeof out->userinfo, NULL, NULL);
    }
    const size_t limit = job && job->url[0] ? PROXY_SUB_LIMIT : 32u * 1024u * 1024u;
    DWORD declared = 0, length_size = sizeof declared;
    const bool has_length = WinHttpQueryHeaders(req,
            WINHTTP_QUERY_CONTENT_LENGTH | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX,
            &declared, &length_size, WINHTTP_NO_HEADER_INDEX) != FALSE;
    if (has_length && declared > limit) { snprintf(err, errcap, "响应过大"); goto done; }
    abuf b = {0};
    for (;;) {
        char chunk[16384];
        DWORD got = 0;
        if (!request_time_left(req, job, deadline, timeout) ||
            !WinHttpReadData(req, chunk, sizeof chunk, &got) || GetTickCount64() >= deadline) {
            snprintf(err, errcap, "读取响应中断或超时");
            free(b.data);
            goto done;
        }
        if (got == 0) break;
        if (got > limit - b.len) {
            snprintf(err, errcap, "响应过大");
            free(b.data);
            goto done;
        }
        abuf_add(&b, chunk, got);
        if (b.failed) break;
    }
    if (b.data == NULL) abuf_add(&b, "", 0);
    if (b.failed || (has_length && declared != b.len)) {
        snprintf(err, errcap, "未能完整读取响应");
        free(b.data);
        goto done;
    }
    out->body = b.data;
    out->len = b.len;
    ok = true;
done:
    if (req != NULL) WinHttpCloseHandle(req);
    if (con != NULL) WinHttpCloseHandle(con);
    WinHttpCloseHandle(ses);
    if (!ok) hresp_free(out);
    return ok;
}

static bool controller_request(struct proxy_job* job, const char* secret, const wchar_t* method, const wchar_t* path,
                        const char* body, size_t body_len, hresp* out)
{
    wchar_t* ws = na_win32_wide(secret);
    wchar_t hdr[200];
    swprintf(hdr, sizeof hdr / sizeof hdr[0], L"Authorization: Bearer %ls\r\nContent-Type: application/json\r\n",
             ws != NULL ? ws : L"");
    free(ws);
    char err[200] = {0};
    return winhttp_call(job, L"127.0.0.1", PROXY_API_PORT, false, method, path, hdr, body, body_len, out, err, sizeof err);
}

static bool api_request(struct na_proxy* p, const wchar_t* method, const wchar_t* path,
                        const char* body, size_t body_len, hresp* out)
{
    return controller_request(NULL, p->secret, method, path, body, body_len, out);
}

static bool api_version_ok(struct na_proxy* p)
{
    hresp r;
    if (!api_request(p, L"GET", L"/version", NULL, 0, &r)) return false;
    const bool ok = r.status == 200;
    hresp_free(&r);
    return ok;
}

/* ------------------------------------------------------- subscription fetch */

static bool parse_sub_url(const char* url, bool* tls, wchar_t* host, size_t hcap, uint16_t* port,
                          wchar_t* path, size_t pcap)
{
    const char* p = NULL;
    *tls = false;
    if (strncmp(url, "https://", 8) == 0) { *tls = true; p = url + 8; }
    else if (strncmp(url, "http://", 7) == 0) { *tls = false; p = url + 7; }
    else return false;
    const char* slash = strchr(p, '/');
    const size_t hlen = slash != NULL ? (size_t)(slash - p) : strlen(p);
    if (hlen == 0 || hlen >= 240 || strchr(p, ' ')) return false;
    char hb[256];
    memcpy(hb, p, hlen);
    hb[hlen] = '\0';
    *port = *tls ? 443 : 80;
    char* colon = strchr(hb, ':');
    if (colon != NULL) { *colon = '\0'; *port = (uint16_t)atoi(colon + 1); if (*port == 0) return false; }
    wchar_t* wh = na_win32_wide(hb);
    if (wh == NULL) return false;
    wcsncpy(host, wh, hcap - 1); host[hcap - 1] = L'\0';
    free(wh);
    char pbuf[2048];
    size_t plen = slash != NULL ? strlen(slash) : 1;
    if (plen >= sizeof pbuf) return false;
    if (slash != NULL) memcpy(pbuf, slash, plen + 1);
    else strcpy(pbuf, "/");
    wchar_t* wp = na_win32_wide(pbuf);
    if (wp == NULL) return false;
    wcsncpy(path, wp, pcap - 1); path[pcap - 1] = L'\0';
    free(wp);
    return true;
}


/* 从 Clash/Mihomo 配置里只抽出顶层 proxies: 段 -> 仅含 proxies 的 provider 文件文本 */
static char* extract_proxies_block(const char* text, int* out_count)
{
    if (text == NULL) return NULL;
    const char* s = text;
    if ((unsigned char)s[0] == 0xEF && (unsigned char)s[1] == 0xBB && (unsigned char)s[2] == 0xBF) s += 3;
    const char* block = NULL;
    while (*s != '\0') {
        const char* nl = strchr(s, '\n');
        size_t n = nl ? (size_t)(nl - s) : strlen(s);
        bool hit = (n >= 8 && strncmp(s, "proxies:", 8) == 0);
        if (!hit && n >= 10 && (s[0] == '"' || s[0] == '\'') && strncmp(s + 1, "proxies", 7) == 0 &&
            s[8] == s[0] && s[9] == ':') hit = true;
        if (hit) { block = nl ? nl + 1 : s + n; break; }
        if (nl == NULL) break;
        s = nl + 1;
    }
    if (block == NULL) return NULL;
    const char* e = block;
    int count = 0;
    int item_indent = -1;
    while (*e != '\0') {
        const char* nl = strchr(e, '\n');
        size_t n = nl ? (size_t)(nl - e) : strlen(e);
        size_t k = 0;
        while (k < n && (e[k] == ' ' || e[k] == '\t')) ++k;
        if (k == 0 && n > 0 && e[0] != '#' && e[0] != '\r') {
            const bool list_item = n >= 2 && e[0] == '-' && (e[1] == ' ' || e[1] == '\t');
            if (!list_item) break; /* 下一个顶层 key / --- 文档标记 */
        }
        if (k + 1 < n && e[k] == '-' && e[k + 1] == ' ') {
            if (item_indent < 0) item_indent = (int)k;
            if ((int)k == item_indent) ++count;
        }
        if (nl == NULL) { e += n; break; }
        e = nl + 1;
    }
    if (count == 0) return NULL;
    abuf b = {0};
    abuf_adds(&b, "proxies:\n");
    abuf_add(&b, block, (size_t)(e - block));
    if (!b.failed && (b.len == 0 || b.data[b.len - 1] != '\n')) abuf_adds(&b, "\n");
    if (b.failed) { free(b.data); return NULL; }
    if (out_count != NULL) *out_count = count;
    return b.data;
}

static void parse_userinfo(const char* text, struct na_proxy* p)
{
    const char* u = strstr(text, "upload=");
    const char* d = strstr(text, "download=");
    const char* t = strstr(text, "total=");
    const char* e = strstr(text, "expire=");
    if (u != NULL) p->upload = strtoull(u + 7, NULL, 10);
    if (d != NULL) p->download = strtoull(d + 9, NULL, 10);
    if (t != NULL) p->total = strtoull(t + 6, NULL, 10);
    if (e != NULL) p->expire = (long long)strtoll(e + 7, NULL, 10);
}

static void set_updated_now(struct na_proxy* p)
{
    time_t now;
    time(&now);
    struct tm tm;
    if (localtime_s(&tm, &now) == 0) strftime(p->updated_at, sizeof p->updated_at, "%Y-%m-%d %H:%M", &tm);
}

static void job_release(struct proxy_job* job)
{
    if (InterlockedDecrement(&job->refs) != 0) return;
    hresp_free(&job->response);
    free(job->path);
    free(job);
    InterlockedExchange(&g_worker_busy, 0);
}

static DWORD WINAPI job_run(LPVOID param)
{
    struct proxy_job* job = param;
    HMODULE module = job->module;
    char* err = job->error;
    const size_t cap = sizeof job->error;
    hresp* r = &job->response;
    if (job->url[0]) {
        bool tls;
        wchar_t host[256], path[2048];
        uint16_t port;
        const wchar_t* hdr = L"User-Agent: " PROXY_SUB_UA L"\r\nAccept: */*\r\n";
        if (!parse_sub_url(job->url, &tls, host, 256, &port, path, 2048)) {
            snprintf(err, cap, "订阅链接无效（需 http/https 地址）");
        } else if (winhttp_call(job, host, port, tls, L"GET", path, hdr, NULL, 0, r, err, cap)) {
            if (r->status != 200) snprintf(err, cap, "订阅请求返回 HTTP %lu", (unsigned long)r->status);
            else if (memchr(r->body, 0, r->len)) snprintf(err, cap, "订阅包含无效字符");
        }
    } else if (!controller_request(job, job->secret, L"GET", job->path, NULL, 0, r) || r->status != 200) {
        snprintf(err, cap, "测速失败（HTTP %lu）", (unsigned long)r->status);
    }
    job_release(job);
    /* Shutdown may have detached a worker during synchronous WinHTTP. Keep
     * the host image loaded until this last thread has actually exited. */
    if (module) FreeLibraryAndExitThread(module, 0);
    return 0;
}

static void job_detach(struct na_proxy* p, const char* reason)
{
    struct proxy_job* job = p->job;
    if (!job) return;
    p->job = NULL;
    if (reason) {
        InterlockedExchange(&job->cancelled, 1);
        if (!job->url[0] && g_mihomo.cancel_delay) g_mihomo.cancel_delay();
        set_text(p->job_error, sizeof p->job_error, reason);
    }
    CloseHandle(job->thread);
    job_release(job);
}

static void job_start(struct na_proxy* p, const char* url, wchar_t* path, const char* strip,
                      na_http_reply_t* res)
{
    if (p->job) {
        free(path);
        na_web_error_detail(res, 409, "已有代理操作正在执行");
        return;
    }
    struct proxy_job* job = calloc(1, sizeof *job);
    if (!job) { free(path); na_web_error(res, 500); return; }
    if (InterlockedCompareExchange(&g_worker_busy, 1, 0) != 0) {
        free(job);
        free(path);
        na_web_error_detail(res, 409, "上一个代理任务正在结束，请稍后重试");
        return;
    }
    job->path = path;
    job->strip_prefix = strip;
    set_text(job->url, sizeof job->url, url);
    set_text(job->secret, sizeof job->secret, p->secret);
    job->deadline = GetTickCount64() + (url ? 30000u : 190000u);
    job->refs = 2;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)&g_mihomo, &job->module)) {
        job->thread = CreateThread(NULL, 0, job_run, job, 0, NULL);
    }
    if (!job->thread) {
        if (job->module) FreeLibrary(job->module);
        job->refs = 1;
        job_release(job);
        na_web_error_detail(res, 500, "无法创建代理工作线程");
        return;
    }
    p->job = job;
    free(p->job_result);
    p->job_result = NULL;
    p->job_error[0] = '\0';
    if (++p->job_id == 0) ++p->job_id;
    na_json_writer_t w = {0};
    na_json_write(&w, "{\"job_id\":%u}", p->job_id);
    na_web_json(res, 202, na_json_finish(&w));
}

/* ------------------------------------------------------------------ config */

struct nics {
    bool dynamic;
    char eth[sizeof ((na_adapter_t*)0)->name];
    char wifi[sizeof ((na_adapter_t*)0)->name];
    char primary[sizeof ((na_adapter_t*)0)->name];
    unsigned primary_type;
    int eth_rank;
    int wifi_rank;
    unsigned eth_metric;
    unsigned wifi_metric;
};

static void visit_nic(void* ctx, const na_adapter_t* a)
{
    struct nics* n = (struct nics*)ctx;
    const unsigned rank = na_win32_adapter_rank(a);
    if (rank == 0) return;
    if (a->type == IF_TYPE_IEEE80211 &&
        ((int)rank > n->wifi_rank || ((int)rank == n->wifi_rank && a->ipv4_metric < n->wifi_metric))) {
        set_text(n->wifi, sizeof n->wifi, a->name);
        n->wifi_rank = (int)rank;
        n->wifi_metric = a->ipv4_metric;
    } else if (a->type == IF_TYPE_ETHERNET_CSMACD &&
               ((int)rank > n->eth_rank || ((int)rank == n->eth_rank && a->ipv4_metric < n->eth_metric))) {
        set_text(n->eth, sizeof n->eth, a->name);
        n->eth_rank = (int)rank;
        n->eth_metric = a->ipv4_metric;
    }
}

static bool rule_type_valid(const char* s, size_t len)
{
    if (len == 0 || len > 48u) return false;
    if (s[0] < 'A' || s[0] > 'Z') return false;
    for (size_t i = 0; i < len; ++i) {
        const char c = s[i];
        if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-')) return false;
    }
    return true;
}

static bool rule_type_is_regex(const char* type)
{
    return strcmp(type, "DOMAIN-REGEX") == 0 ||
           strcmp(type, "PROCESS-NAME-REGEX") == 0 ||
           strcmp(type, "PROCESS-PATH-REGEX") == 0;
}

static const char* rule_type_reject_reason(const char* type)
{
    if (strcmp(type, "RULE-SET") == 0) {
        return "不支持 RULE-SET 规则（未配置 rule-providers）";
    }
    if (strcmp(type, "SUB-RULE") == 0) {
        return "不支持自定义 SUB-RULE 规则（子规则仅供内置策略使用）";
    }
    static const char* const allowed[] = {
        "DOMAIN",
        "DOMAIN-SUFFIX",
        "DOMAIN-KEYWORD",
        "DOMAIN-WILDCARD",
        "DOMAIN-REGEX",
        "GEOSITE",
        "GEOIP",
        "SRC-GEOIP",
        "IP-CIDR",
        "IP-CIDR6",
        "IP-SUFFIX",
        "IP-ASN",
        "SRC-IP-CIDR",
        "SRC-IP-SUFFIX",
        "SRC-IP-ASN",
        "DST-PORT",
        "SRC-PORT",
        "IN-PORT",
        "IN-TYPE",
        "IN-USER",
        "IN-NAME",
        "NETWORK",
        "DSCP",
        "UID",
        "PROCESS-NAME",
        "PROCESS-NAME-REGEX",
        "PROCESS-NAME-WILDCARD",
        "PROCESS-PATH",
        "PROCESS-PATH-REGEX",
        "PROCESS-PATH-WILDCARD",
        "AND",
        "OR",
        "NOT",
        "MATCH"
    };
    for (size_t i = 0; i < sizeof allowed / sizeof allowed[0]; ++i) {
        if (strcmp(type, allowed[i]) == 0) return NULL;
    }
    return "不支持的规则类型（请检查拼写）";
}

static void copy_utf8_prefix(char* out, size_t cap, const char* src, size_t max_bytes)
{
    if (out == NULL || cap == 0) return;
    if (src == NULL) { out[0] = '\0'; return; }
    size_t limit = cap - 1;
    if (max_bytes < limit) limit = max_bytes;
    size_t len = strlen(src);
    if (len > limit) {
        len = limit;
        /* Avoid splitting a multi-byte UTF-8 sequence in half. */
        while (len > 0 && ((unsigned char)src[len] & 0xC0u) == 0x80u) {
            --len;
        }
    }
    memcpy(out, src, len);
    out[len] = '\0';
}

static bool rule_part_has_ctrl(const char* s)
{
    for (; *s != '\0'; ++s) {
        const unsigned char c = (unsigned char)*s;
        if (c < 0x20u || c == 0x7fu) return true;
    }
    return false;
}

static char* trim_inplace(char* s)
{
    while (*s == ' ' || *s == '\t') ++s;
    size_t n = strlen(s);
    while (n > 0 && (s[n - 1] == ' ' || s[n - 1] == '\t')) s[--n] = '\0';
    return s;
}

enum rule_target_state {
    RULE_TARGET_OK,
    RULE_TARGET_UNAVAILABLE,
    RULE_TARGET_UNKNOWN
};

static enum rule_target_state check_rule_target(const char* target, bool la, bool np,
                                                bool need_eth, bool need_wifi)
{
    if (strcmp(target, "DIRECT") == 0 || strcmp(target, "REJECT") == 0 ||
        strcmp(target, "REJECT-DROP") == 0 || strcmp(target, "PASS") == 0) {
        return RULE_TARGET_OK;
    }
    if (strcmp(target, "proxy-select") == 0 || strcmp(target, "proxy-auto") == 0) {
        return np ? RULE_TARGET_OK : RULE_TARGET_UNAVAILABLE;
    }
    if (strcmp(target, "dual-direct") == 0) {
        return la ? RULE_TARGET_OK : RULE_TARGET_UNAVAILABLE;
    }
    if (strcmp(target, "eth-direct") == 0) {
        return need_eth ? RULE_TARGET_OK : RULE_TARGET_UNAVAILABLE;
    }
    if (strcmp(target, "wifi-direct") == 0) {
        return need_wifi ? RULE_TARGET_OK : RULE_TARGET_UNAVAILABLE;
    }
    return RULE_TARGET_UNKNOWN;
}

static void log_rule_warn(const struct na_proxy* p, size_t line_no, const char* reason)
{
    if (p->app == NULL) return;
    char msg[220];
    snprintf(msg, sizeof msg, PROXY_RULES_FILE " 第 %zu 行%s，已跳过", line_no, reason);
    na_web_log(p->app, NA_LOG_WARN, msg);
}

static void emit_yaml_sq_rule(abuf* out, char* const* parts, int np)
{
    abuf_adds(out, "  - '");
    for (int i = 0; i < np; ++i) {
        if (i > 0) abuf_adds(out, ",");
        for (const char* c = parts[i]; *c != '\0'; ++c) {
            if (*c == '\'') abuf_adds(out, "''");
            else abuf_add(out, c, 1);
        }
    }
    abuf_adds(out, "'\n");
}

enum geo_file { GEO_SITE = 1, GEO_IP = 2, GEO_ASN = 4 };

struct geo_files {
    unsigned available, skipped;
};

/* The desktop verifies and stages the data. Check it is still readable in
 * mihomo's actual home before referencing it, including for imported rules. */
static bool geo_readable(const struct na_proxy* p, const char* file)
{
    char path[1100];
    join_path(path, sizeof path, p->dir, file);
    wchar_t* w = na_win32_wide(path);
    if (!w) return false;
    HANDLE h = CreateFileW(w, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, NULL,
                           OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    free(w);
    if (h == INVALID_HANDLE_VALUE) return false;
    BY_HANDLE_FILE_INFORMATION info;
    const bool ok = GetFileInformationByHandle(h, &info) &&
        !(info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) &&
        (info.nFileSizeHigh || info.nFileSizeLow);
    CloseHandle(h);
    return ok;
}

static unsigned geo_dependency(const char* type, const char* payload)
{
    if (!strcmp(type, "GEOSITE")) return GEO_SITE;
    if (!strcmp(type, "IP-ASN") || !strcmp(type, "SRC-IP-ASN")) return GEO_ASN;
    if (strcmp(type, "GEOIP") && strcmp(type, "SRC-GEOIP")) return 0;
    /* LAN is a built-in matcher and does not initialize the MMDB. */
    payload += strspn(payload, " \t");
    if (_strnicmp(payload, "lan", 3)) return GEO_IP;
    payload += 3;
    payload += strspn(payload, " \t");
    return (*payload == '\0' || *payload == ',' || *payload == ')') ? 0 : GEO_IP;
}

static bool have_rule_data(struct geo_files* geo, const char* type, const char* payload)
{
    if (!geo) return true; /* syntax validation when saving a subscription */
    unsigned required = geo_dependency(type, payload);
    if (!strcmp(type, "AND") || !strcmp(type, "OR") || !strcmp(type, "NOT")) {
        /* A logical expression must be kept or skipped as a whole. */
        for (const char* q = payload; (q = strchr(q, '(')) != NULL;) {
            ++q;
            q += strspn(q, " \t");
            char nested[16];
            const size_t n = strspn(q, "ABCDEFGHIJKLMNOPQRSTUVWXYZ-");
            if (!n || n >= sizeof nested) continue;
            const char* comma = q + n + strspn(q + n, " \t");
            if (*comma != ',') continue;
            memcpy(nested, q, n);
            nested[n] = '\0';
            required |= geo_dependency(nested, comma + 1);
        }
    }
    unsigned missing = required & ~geo->available;
    geo->skipped |= missing;
    return !missing;
}

static void emit_custom_rules(abuf* reject, abuf* other, abuf* match, struct na_proxy* p,
                              struct geo_files* geo, bool need_eth, bool need_wifi)
{
    p->rules_warning[0] = '\0';
    if (!ensure_rules_file(p)) return;
    char* raw = NULL;
    size_t len = 0;
    if (!na_pf_file_read(p->rules_path, PROXY_RULES_LIMIT, &raw, &len)) {
        if (p->app != NULL) na_web_log(p->app, NA_LOG_WARN, "无法读取 " PROXY_RULES_FILE "，已跳过自定义分流规则");
        set_text(p->rules_warning, sizeof p->rules_warning, "无法读取 " PROXY_RULES_FILE "，已跳过自定义分流规则");
        return;
    }
    const char* cur = raw;
    const char* end = raw + len;
    if (len >= 3 && (unsigned char)cur[0] == 0xEF && (unsigned char)cur[1] == 0xBB &&
        (unsigned char)cur[2] == 0xBF) {
        cur += 3;
    }
    size_t line_no = 0;
    size_t emitted = 0;
    size_t skipped_invalid = 0;
    bool saw_match = false;
    while (cur < end) {
        ++line_no;
        const char* nl = (const char*)memchr(cur, '\n', (size_t)(end - cur));
        const char* line_end = nl != NULL ? nl : end;
        const char* s = cur;
        const char* e = line_end;
        while (s < e && (*s == ' ' || *s == '\t' || *s == '\r')) ++s;
        while (e > s && (e[-1] == ' ' || e[-1] == '\t' || e[-1] == '\r')) --e;
        cur = nl != NULL ? nl + 1 : end;
        if (s == e || *s == '#') continue;

        if (saw_match) {
            log_rule_warn(p, line_no, "位于 MATCH 之后");
            ++skipped_invalid;
            continue;
        }
        if (emitted >= PROXY_RULES_MAX) {
            if (p->app != NULL) {
                char msg[160];
                snprintf(msg, sizeof msg, PROXY_RULES_FILE " 第 %zu 行超出最多 %u 条上限，其余行已截断",
                         line_no, (unsigned)PROXY_RULES_MAX);
                na_web_log(p->app, NA_LOG_WARN, msg);
            }
            ++skipped_invalid;
            break;
        }
        const size_t line_len = (size_t)(e - s);
        if (line_len > PROXY_RULES_LINE_MAX) {
            log_rule_warn(p, line_no, "长度超过 1024 字符");
            ++skipped_invalid;
            continue;
        }
        bool has_ctrl = false;
        for (const char* c = s; c < e; ++c) {
            const unsigned char uc = (unsigned char)*c;
            if ((uc < 0x20u && uc != '\t') || uc == 0x7fu) { has_ctrl = true; break; }
        }
        if (has_ctrl) {
            log_rule_warn(p, line_no, "包含控制字符");
            ++skipped_invalid;
            continue;
        }

        char buf[PROXY_RULES_LINE_MAX + 1u];
        memcpy(buf, s, line_len);
        buf[line_len] = '\0';

        char* parts[5];
        int nparts = 0;
        bool syntax_err = false;

        /* Peek rule type before the first comma so *-REGEX rules can contain commas/escaped parens. */
        char* first_comma = strchr(buf, ',');
        char type_peek[64];
        bool use_regex_split = false;
        if (first_comma != NULL) {
            const char* ts = buf;
            const char* te = first_comma;
            while (ts < te && (*ts == ' ' || *ts == '\t')) ++ts;
            while (te > ts && (te[-1] == ' ' || te[-1] == '\t')) --te;
            const size_t tlen = (size_t)(te - ts);
            if (tlen > 0 && tlen < sizeof type_peek) {
                memcpy(type_peek, ts, tlen);
                type_peek[tlen] = '\0';
                use_regex_split = rule_type_is_regex(type_peek);
            }
        }

        if (use_regex_split) {
            *first_comma = '\0';
            char* rest = first_comma + 1;
            char* last_comma = strrchr(rest, ',');
            if (last_comma == NULL) {
                syntax_err = true;
            } else {
                *last_comma = '\0';
                parts[0] = buf;
                parts[1] = rest;
                parts[2] = last_comma + 1;
                nparts = 3;
            }
        } else {
            int paren_depth = 0;
            parts[nparts++] = buf;
            for (char* c = buf; *c != '\0'; ++c) {
                if (*c == '(') {
                    ++paren_depth;
                } else if (*c == ')') {
                    if (paren_depth == 0) { syntax_err = true; break; }
                    --paren_depth;
                } else if (*c == ',' && paren_depth == 0) {
                    if (nparts >= 5) { syntax_err = true; break; }
                    *c = '\0';
                    parts[nparts++] = c + 1;
                }
            }
            if (paren_depth != 0) syntax_err = true;
        }

        if (syntax_err) {
            log_rule_warn(p, line_no, "格式无效（括号不匹配或字段过多）");
            ++skipped_invalid;
            continue;
        }
        bool bad_part = false;
        for (int i = 0; i < nparts; ++i) {
            parts[i] = trim_inplace(parts[i]);
            if (rule_part_has_ctrl(parts[i])) { bad_part = true; break; }
        }
        if (bad_part) {
            log_rule_warn(p, line_no, "字段包含非法控制字符");
            ++skipped_invalid;
            continue;
        }
        if (!rule_type_valid(parts[0], strlen(parts[0]))) {
            log_rule_warn(p, line_no, "规则类型无效（需大写字母/数字/连字符）");
            ++skipped_invalid;
            continue;
        }
        const char* type_err = rule_type_reject_reason(parts[0]);
        if (type_err != NULL) {
            log_rule_warn(p, line_no, type_err);
            ++skipped_invalid;
            continue;
        }

        const bool is_match = strcmp(parts[0], "MATCH") == 0;
        const char* target = NULL;
        if (is_match) {
            if (nparts != 2 || parts[1][0] == '\0') {
                log_rule_warn(p, line_no, "MATCH 规则格式应为 MATCH,<target>");
                ++skipped_invalid;
                continue;
            }
            target = parts[1];
        } else {
            if ((nparts != 3 && nparts != 4) || parts[1][0] == '\0' || parts[2][0] == '\0') {
                log_rule_warn(p, line_no, "格式无效（应为 type,payload,target[,no-resolve]）");
                ++skipped_invalid;
                continue;
            }
            if (nparts == 4 && strcmp(parts[3], "no-resolve") != 0 && strcmp(parts[3], "src") != 0) {
                log_rule_warn(p, line_no, "第四段选项无效（仅支持 no-resolve 或 src）");
                ++skipped_invalid;
                continue;
            }
            target = parts[2];
        }

        const enum rule_target_state tstate = check_rule_target(target, p->link_aggregation, p->network_proxy,
                                                               need_eth, need_wifi);
        if (tstate != RULE_TARGET_OK) {
            char target_short[52];
            copy_utf8_prefix(target_short, sizeof target_short, target, 48u);
            char reason[140];
            snprintf(reason, sizeof reason, "目标 %s %s", target_short,
                     tstate == RULE_TARGET_UNAVAILABLE ? "在当前开关模式下不可用" : "无效");
            log_rule_warn(p, line_no, reason);
            if (tstate == RULE_TARGET_UNKNOWN) ++skipped_invalid;
            continue;
        }

        if (!have_rule_data(geo, parts[0], parts[1])) continue;
        const bool deny = !strcmp(target, "REJECT") || !strcmp(target, "REJECT-DROP");
        emit_yaml_sq_rule(is_match ? match : (deny ? reject : other), parts, nparts);
        ++emitted;
        if (is_match) saw_match = true;
    }
    free(raw);
    if (skipped_invalid > 0) {
        snprintf(p->rules_warning, sizeof p->rules_warning,
                 PROXY_RULES_FILE " 有 %zu 条无效规则已跳过（详见日志）", skipped_invalid);
    }
}

static void emit_yaml_sq_str(abuf* out, const char* s, size_t len)
{
    for (size_t i = 0; i < len; ++i) {
        if (s[i] == '\'') abuf_adds(out, "''");
        else abuf_add(out, s + i, 1);
    }
}

/* Only a top-level block sequence of scalar rules can be rewritten safely here.
 * Accept both YAML indentation styles. Reject ambiguous or unsupported syntax
 * instead of falling through to MATCH,proxy-select. */
static bool read_rule_scalar(abuf* out, const char* q, const char* end)
{
    if (q >= end || (size_t)(end - q) > 16384u) return false;
    if (*q != '\'' && *q != '"') {
        if (strchr("!|>&*[{", *q)) return false;
        const char* comment = q;
        while (comment < end && !(*comment == '#' &&
               (comment == q || comment[-1] == ' ' || comment[-1] == '\t'))) ++comment;
        while (comment > q && (comment[-1] == ' ' || comment[-1] == '\t')) --comment;
        abuf_add(out, q, (size_t)(comment - q));
    } else {
        const char* first = q;
        const char quote = *q++;
        for (;;) {
            if (q == end) return false;
            if (*q == quote) {
                if (quote == '\'' && q + 1 < end && q[1] == '\'') ++q;
                else break;
            } else if (quote == '"' && *q == '\\') {
                if (++q == end) return false;
            }
            if (quote == '\'') abuf_add(out, q, 1);
            ++q;
        }
        ++q;
        if (quote == '"') {
            const size_t len = (size_t)(q - first);
            char* token = malloc(len + 1);
            if (!token) return false;
            memcpy(token, first, len);
            token[len] = '\0';
            na_json_t* parsed = na_json_parse(token, NULL, 0);
            free(token);
            const char* decoded = na_json_str(parsed);
            if (decoded) abuf_adds(out, decoded);
            na_json_free(parsed);
        }
        while (q < end && (*q == ' ' || *q == '\t')) ++q;
        if (q < end && *q != '#') return false;
    }
    return !out->failed && out->len > 0 && !rule_part_has_ctrl(out->data);
}

static bool emit_rules(abuf* out, struct geo_files* geo, const char* sub, const char* direct_target, const char* proxy_target,
                       bool* out_has_match, char* err, size_t errcap)
{
    if (out_has_match != NULL) *out_has_match = false;
    const char* p = sub;
    if (strncmp(p, "\xef\xbb\xbf", 3) == 0) p += 3;
    bool in_rules = false, seen_key = false, saw_match = false;
    size_t indent = SIZE_MAX;
    abuf rbuf = {0};
    while (*p != '\0') {
        const char* line = p;
        const char* qe = strchr(line, '\n');
        if (qe == NULL) qe = line + strlen(line);
        p = *qe == '\n' ? qe + 1 : qe;
        while (qe > line && (qe[-1] == '\r' || qe[-1] == ' ' || qe[-1] == '\t')) --qe;
        const char* q = line;
        while (q < qe && (*q == ' ' || *q == '\t')) ++q;
        if (q == qe || *q == '#') continue;
        if (q == line && *q != '-') {
            in_rules = false;
            size_t keylen;
            if (qe - q >= 5 && !memcmp(q, "rules", 5)) keylen = 5;
            else if (qe - q >= 7 && (!memcmp(q, "'rules'", 7) || !memcmp(q, "\"rules\"", 7))) keylen = 7;
            else continue;
            q += keylen;
            while (q < qe && (*q == ' ' || *q == '\t')) ++q;
            if (q == qe || *q != ':') continue;
            ++q;
            if (seen_key) goto invalid;
            seen_key = true;
            while (q < qe && (*q == ' ' || *q == '\t')) ++q;
            if (qe - q >= 2 && !memcmp(q, "[]", 2)) {
                q += 2;
                while (q < qe && (*q == ' ' || *q == '\t')) ++q;
            } else in_rules = true;
            if (q != qe && *q != '#') goto invalid;
            continue;
        }
        if (!in_rules || saw_match) continue;
        if (indent == SIZE_MAX) indent = (size_t)(q - line);
        if (indent != (size_t)(q - line) || qe - q < 2 || q[0] != '-' ||
            (q[1] != ' ' && q[1] != '\t')) goto invalid;
        q += 2;
        while (q < qe && (*q == ' ' || *q == '\t')) ++q;
        rbuf.len = 0;
        if (!read_rule_scalar(&rbuf, q, qe)) goto invalid;

        char* rule = rbuf.data;
        char* first_comma = strchr(rule, ',');
        if (first_comma == NULL) goto invalid;

        /* Extract rule type (before first comma). */
        const char* ts = rule;
        const char* te = first_comma;
        while (ts < te && (*ts == ' ' || *ts == '\t')) ++ts;
        while (te > ts && (te[-1] == ' ' || te[-1] == '\t')) --te;
        const size_t tlen = (size_t)(te - ts);
        if (tlen == 0 || tlen >= 64u) goto invalid;
        char type[64];
        memcpy(type, ts, tlen);
        type[tlen] = '\0';

        /* The profile does not import external rule providers or sub-rules.
         * Dropping one can silently change an explicit reject/direct into a proxy route. */
        if (strcmp(type, "RULE-SET") == 0 || strcmp(type, "SUB-RULE") == 0) {
            free(rbuf.data);
            snprintf(err, errcap, "订阅依赖不支持的 %s 规则，已拒绝更新", type);
            return false;
        }
        if (strcmp(type, "FINAL") && rule_type_reject_reason(type)) goto invalid;

        const bool is_match = strcmp(type, "MATCH") == 0 || strcmp(type, "FINAL") == 0;
        char* last_comma = strrchr(rule, ',');
        if (last_comma == NULL) goto invalid;

        const char* prefix = rule;
        size_t prefix_len = 0;
        const char* orig_target = NULL;
        size_t orig_target_len = 0;
        const char* suffix = "";
        size_t suffix_len = 0;

        if (is_match) {
            if (first_comma != last_comma) {
                goto invalid;
            }
            /* Normalize FINAL -> MATCH so mihomo never sees duplicate or legacy FINAL rules. */
            prefix = "MATCH,";
            prefix_len = 6;
            const char* gs = last_comma + 1;
            const char* ge = rule + rbuf.len;
            while (gs < ge && (*gs == ' ' || *gs == '\t')) ++gs;
            while (ge > gs && (ge[-1] == ' ' || ge[-1] == '\t')) --ge;
            if (gs == ge) goto invalid;
            orig_target = gs;
            orig_target_len = (size_t)(ge - gs);
        } else {
            /* Locate target from the right so compound rules with arbitrary commas stay intact. */
            const char* ls = last_comma + 1;
            const char* le = rule + rbuf.len;
            while (ls < le && (*ls == ' ' || *ls == '\t')) ++ls;
            while (le > ls && (le[-1] == ' ' || le[-1] == '\t')) --le;
            const size_t llen = (size_t)(le - ls);
            const bool has_opt = (llen == 10 && memcmp(ls, "no-resolve", 10) == 0) ||
                                 (llen == 3 && memcmp(ls, "src", 3) == 0);
            if (has_opt) {
                char* prev_comma = NULL;
                for (char* c = last_comma; c > rule;) {
                    --c;
                    if (*c == ',') { prev_comma = c; break; }
                }
                if (prev_comma == NULL || prev_comma == first_comma) {
                    goto invalid;
                }
                prefix = rule;
                prefix_len = (size_t)((prev_comma + 1) - rule);
                const char* gs = prev_comma + 1;
                const char* ge = last_comma;
                while (gs < ge && (*gs == ' ' || *gs == '\t')) ++gs;
                while (ge > gs && (ge[-1] == ' ' || ge[-1] == '\t')) --ge;
                if (gs == ge) goto invalid;
                orig_target = gs;
                orig_target_len = (size_t)(ge - gs);
                suffix = last_comma;
                suffix_len = (size_t)((rule + rbuf.len) - last_comma);
            } else {
                if (last_comma == first_comma) {
                    goto invalid;
                }
                prefix = rule;
                prefix_len = (size_t)((last_comma + 1) - rule);
                if (ls == le) goto invalid;
                orig_target = ls;
                orig_target_len = llen;
            }
        }

        if (!have_rule_data(geo, type, first_comma + 1)) continue;
        const char* new_target = NULL;
        size_t new_target_len = 0;
        if (orig_target_len == 6 && memcmp(orig_target, "DIRECT", 6) == 0) {
            new_target = direct_target;
            new_target_len = strlen(direct_target);
        } else if ((orig_target_len == 6 && memcmp(orig_target, "REJECT", 6) == 0) ||
                   (orig_target_len == 11 && memcmp(orig_target, "REJECT-DROP", 11) == 0) ||
                   (orig_target_len == 4 && memcmp(orig_target, "PASS", 4) == 0)) {
            new_target = orig_target;
            new_target_len = orig_target_len;
        } else {
            new_target = proxy_target;
            new_target_len = strlen(proxy_target);
        }

        abuf_adds(out, "  - '");
        emit_yaml_sq_str(out, prefix, prefix_len);
        emit_yaml_sq_str(out, new_target, new_target_len);
        if (suffix_len > 0) emit_yaml_sq_str(out, suffix, suffix_len);
        abuf_adds(out, "'\n");
        if (is_match) {
            saw_match = true;
            if (out_has_match != NULL) *out_has_match = true;
        }
    }
    free(rbuf.data);
    return !out->failed;

invalid:
    free(rbuf.data);
    snprintf(err, errcap, "订阅 rules 格式不受支持，无法保证分流规则正确，已拒绝更新");
    return false;
}

/* The links manager has already deduplicated interfaces and measured their
 * readiness. Keep one copy of each name, even for very unequal weights. */
struct route_item {
    char name[sizeof ((na_adapter_t*)0)->name];
    unsigned weight;
    char kind;
};
struct route_list {
    struct route_item* items;
    size_t count, cap, total;
    unsigned divisor;
    bool failed;
};
struct route_slot {
    size_t index;
    unsigned ordinal, weight;
};

static void collect_route(void* ctx, const char* id, const char* name, unsigned weight, unsigned type)
{
    (void)id;
    struct route_list* list = ctx;
    if (list->failed) return;
    if (!name || !*name || strlen(name) >= sizeof list->items[0].name || rule_part_has_ctrl(name) ||
        !weight || weight > 100 || list->total > SIZE_MAX - weight) {
        list->failed = true;
        return;
    }
    if (list->count == list->cap) {
        if (list->cap > SIZE_MAX / 2 / sizeof *list->items) { list->failed = true; return; }
        const size_t cap = list->cap ? list->cap * 2 : 4;
        struct route_item* items = realloc(list->items, cap * sizeof *items);
        if (!items) { list->failed = true; return; }
        list->items = items;
        list->cap = cap;
    }
    struct route_item* item = &list->items[list->count++];
    strcpy(item->name, name);
    item->kind = type == NA_IF_TYPE_ETHERNET ? 'e' : type == NA_IF_TYPE_WIFI ? 'w' : 'o';
    item->weight = weight;
    list->total += weight;
    while (weight) {
        const unsigned rem = list->divisor % weight;
        list->divisor = weight;
        weight = rem;
    }
}

/* Interleave each interface's slots by midpoint (2k+1)/(2w). Comparing
 * fractions keeps equal weights deterministic without floating point. */
static int compare_slots(const void* x, const void* y)
{
    const struct route_slot *a = x, *b = y;
    const unsigned left = (2 * a->ordinal + 1) * b->weight;
    const unsigned right = (2 * b->ordinal + 1) * a->weight;
    if (left != right) return left < right ? -1 : 1;
    return (a->index > b->index) - (a->index < b->index);
}

static bool render_routes(struct route_config* out, const struct route_list* list)
{
    if (list->failed || !list->count) return false;
    const size_t n = list->total / list->divisor;
    if (n > SIZE_MAX / sizeof(struct route_slot)) return false;
    struct route_slot* slots = malloc(n * sizeof *slots);
    if (!slots) return false;
    size_t offset = 0;
    for (size_t i = 0; i < list->count; ++i) {
        const struct route_item* item = &list->items[i];
        const unsigned weight = item->weight / list->divisor;
        if (item->kind == 'e') out->eth = true;
        if (item->kind == 'w') out->wifi = true;
        for (unsigned j = 0; j < weight; ++j)
            slots[offset++] = (struct route_slot){i, j, weight};
    }
    qsort(slots, n, sizeof *slots, compare_slots);
    abuf b = {0};
    abuf_adds(&b, "proxies:\n");
    for (size_t i = 0; i < n && !b.failed; ++i) {
        const struct route_slot* s = &slots[i];
        const struct route_item* item = &list->items[s->index];
        abuf_printf(&b, "  - name: na-%c-%zu-%u\n    type: direct\n    interface-name: ",
                    item->kind, s->index, s->ordinal);
        abuf_yaml_dq(&b, item->name);
        abuf_adds(&b, "\n");
    }
    free(slots);
    if (b.failed) { free(b.data); return false; }
    out->yaml = b.data;
    out->count = list->count;
    return true;
}

struct portal_rules {
    abuf* out;
    const char* legacy;
    bool invalid;
};

static void emit_portal(void* ctx, const char* portal)
{
    struct portal_rules* rules = ctx;
    if (!portal || !*portal || (rules->legacy && !strcmp(rules->legacy, portal))) return;
    IN_ADDR v4;
    IN6_ADDR v6;
    char address[sizeof ((na_web_t*)0)->active.portal];
    if (strlen(portal) >= sizeof address || rule_part_has_ctrl(portal) || strpbrk(portal, ", #")) {
        rules->invalid = true;
    } else if (InetPtonA(AF_INET, portal, &v4) == 1) {
        abuf_printf(rules->out, "  - IP-CIDR,%s/32,DIRECT,no-resolve\n", portal);
    } else if (strchr(portal, ':')) {
        strcpy(address, portal);
        address[strcspn(address, "%")] = '\0';
        if (InetPtonA(AF_INET6, address, &v6) != 1) rules->invalid = true;
        else abuf_printf(rules->out, "  - IP-CIDR6,%s/128,DIRECT,no-resolve\n", address);
    } else {
        abuf_printf(rules->out, "  - DOMAIN,%s,DIRECT\n", portal);
    }
}

/* PASS resumes normal per-process, portal and user routing in rule mode. */
static const char* mode_target(const struct na_proxy* p, const char* mode)
{
    if (strcmp(mode, "global") == 0)
        return p->network_proxy ? "na-global" : (p->link_aggregation ? "dual-direct" : "DIRECT");
    return strcmp(mode, "direct") == 0 ? "DIRECT" : "PASS";
}

/* .cn / .中国 / .公司 / .网络 are also useful without GeoSite.dat. */
static const char* const cn_suffixes[] = {"music.163.com", "music.126.net",
                                          "cn", "xn--fiqs8s", "xn--55qx5d", "xn--io0a7i"};

/* Keep DNS and routing in sync. Only suffix-match dedicated update and
 * Store delivery zones, never Microsoft sign-in, telemetry or general CDNs.
 * https://learn.microsoft.com/windows/privacy/manage-windows-11-endpoints */
static const struct {
    const char* host;
    enum { WIN_SERVICE, WIN_TEREDO, WIN_UPDATE, WIN_UPDATE_ZONE } kind;
} windows_endpoints[] = {
    {"www.msftconnecttest.com", WIN_SERVICE},
    {"ipv6.msftconnecttest.com", WIN_SERVICE},
    {"www.msftncsi.com", WIN_SERVICE},
    {"dns.msftncsi.com", WIN_SERVICE},
    {"time.windows.com", WIN_SERVICE},
    {"teredo.ipv6.microsoft.com", WIN_TEREDO},
    {"win10.ipv6.microsoft.com", WIN_TEREDO},
    {"win1910.ipv6.microsoft.com", WIN_TEREDO},
    {"windowsupdate.com", WIN_UPDATE_ZONE},
    {"windowsupdate.microsoft.com", WIN_UPDATE_ZONE},
    {"update.microsoft.com", WIN_UPDATE_ZONE},
    {"delivery.mp.microsoft.com", WIN_UPDATE_ZONE},
    {"definitionupdates.microsoft.com", WIN_UPDATE}
};

static void emit_dns(abuf* b, const struct na_proxy* p, bool use_proxy, const struct geo_files* geo)
{
    /* The tagged domestic resolver uses one transport at a time. A name-based
     * last attempt is bootstrapped only over a separate encrypted IP pair.
     * Do not set a global fallback: it would also see overseas questions. */
    static const char local[] = "['https://223.5.5.5/dns-query#esn=cn', "
                                "'https://1.12.12.12/dns-query#esn=cn', "
                                "'https://dns.alidns.com/dns-query#esn=cn']";
    static const char remote[] = "['https://1.1.1.1/dns-query#proxy-select', 'https://8.8.8.8/dns-query#proxy-select']";
    /* Resolve the provider's own hosts without going through that provider.
     * Enable the internal resolver for mixed-port clients too, without opening
     * a DNS listener or allocating fake IPs outside TUN. */
    abuf_adds(b, "\ndns:\n  enable: true\n  ipv6: false\n");
    if (p->want_tun)
        abuf_adds(b, "  enhanced-mode: fake-ip\n  fake-ip-range: 198.18.0.1/16\n");
    abuf_printf(b, "  default-nameserver: ['https://223.6.6.6/dns-query#esn=cn', "
                   "'https://120.53.53.53/dns-query#esn=cn']\n"
                   "  proxy-server-nameserver: %s\n  direct-nameserver: %s\n  nameserver: %s\n",
                local, local, use_proxy ? remote : local);
    if (!use_proxy || (!p->routing.cn_domain && !p->routing.windows_direct)) return;
    abuf_adds(b, "  nameserver-policy:\n");
    if (p->routing.windows_direct) {
        for (size_t i = 0; i < sizeof windows_endpoints / sizeof *windows_endpoints; ++i)
            abuf_printf(b, "    '%s%s': %s\n", windows_endpoints[i].kind == WIN_UPDATE_ZONE ? "+." : "",
                        windows_endpoints[i].host, local);
    }
    if (p->routing.cn_domain) {
        for (size_t i = 0; i < sizeof cn_suffixes / sizeof *cn_suffixes; ++i)
            abuf_printf(b, "    '+.%s': %s\n", cn_suffixes[i], local);
        if (geo->available & GEO_SITE) abuf_printf(b, "    'geosite:cn': %s\n", local);
    }
}

static void emit_local_rules(abuf* b)
{
    /* Remain safe even when rules.txt is missing, empty or edited. */
    abuf_adds(b, "  - DOMAIN-SUFFIX,localhost,DIRECT\n"
                 "  - DOMAIN-SUFFIX,local,DIRECT\n"
                 "  - IP-CIDR,127.0.0.0/8,DIRECT,no-resolve\n"
                 "  - IP-CIDR,10.0.0.0/8,DIRECT,no-resolve\n"
                 "  - IP-CIDR,100.64.0.0/10,DIRECT,no-resolve\n"
                 "  - IP-CIDR,169.254.0.0/16,DIRECT,no-resolve\n"
                 "  - IP-CIDR,172.16.0.0/12,DIRECT,no-resolve\n"
                 "  - IP-CIDR,192.168.0.0/16,DIRECT,no-resolve\n"
                 "  - IP-CIDR6,::1/128,DIRECT,no-resolve\n"
                 "  - IP-CIDR6,fc00::/7,DIRECT,no-resolve\n"
                 "  - IP-CIDR6,fe80::/10,DIRECT,no-resolve\n");
}

static void emit_windows_rules(abuf* b, const char* single, const char* updates)
{
    /* Discovery, link-local multicast and limited broadcast must stay on the
     * local network. Never send DHCP, mDNS or SSDP to a weighted uplink. */
    abuf_adds(b, "  - IP-CIDR,224.0.0.0/24,DIRECT,no-resolve\n"
                 "  - IP-CIDR,239.255.255.250/32,DIRECT,no-resolve\n"
                 "  - IP-CIDR,255.255.255.255/32,DIRECT,no-resolve\n"
                 "  - IP-CIDR6,ff02::/16,DIRECT,no-resolve\n");
    /* Teredo and Windows Time may arrive as plain UDP to a numeric IP.
     * Require a service process then. Known Teredo names still work when
     * process lookup is unavailable. No process-wide or port-only bypass. */
    abuf_printf(b, "  - 'AND,((NETWORK,udp),(DST-PORT,3544),(PROCESS-NAME,svchost.exe)),%s'\n"
                   "  - 'AND,((NETWORK,udp),(DST-PORT,123),(PROCESS-NAME,svchost.exe)),%s'\n",
                single, single);
    for (size_t i = 0; i < sizeof windows_endpoints / sizeof *windows_endpoints; ++i) {
        const char* host = windows_endpoints[i].host;
        switch (windows_endpoints[i].kind) {
            case WIN_SERVICE: abuf_printf(b, "  - DOMAIN,%s,%s\n", host, single); break;
            case WIN_TEREDO:
                abuf_printf(b, "  - 'AND,((NETWORK,udp),(DST-PORT,3544),(DOMAIN,%s)),%s'\n", host, single);
                break;
            case WIN_UPDATE: abuf_printf(b, "  - DOMAIN,%s,%s\n", host, updates); break;
            case WIN_UPDATE_ZONE: abuf_printf(b, "  - DOMAIN-SUFFIX,%s,%s\n", host, updates); break;
        }
    }
}

static void emit_cn_rules(abuf* b, const struct na_proxy* p, struct geo_files* geo)
{
    const char* target = p->link_aggregation && p->routing.cn_aggregate ? "dual-direct" : "DIRECT";
    if (p->routing.cn_domain) {
        /* Covers IP-only music requests in addition to the dedicated suffixes.
         * Keep explicit user rules ahead of this, including plain DIRECT bypass. */
        if (p->network_proxy) abuf_printf(b, "  - PROCESS-NAME,cloudmusic.exe,%s\n", target);
        for (size_t i = 0; i < sizeof cn_suffixes / sizeof *cn_suffixes; ++i)
            abuf_printf(b, "  - DOMAIN-SUFFIX,%s,%s\n", cn_suffixes[i], target);
        if (have_rule_data(geo, "GEOSITE", "CN")) abuf_printf(b, "  - GEOSITE,CN,%s\n", target);
    }
    /* Allow resolution so the IP check also covers names absent from GeoSite. */
    if (p->routing.cn_ip && have_rule_data(geo, "GEOIP", "CN")) abuf_printf(b, "  - GEOIP,CN,%s\n", target);
}

static char* build_config_with_nics(struct na_proxy* p, const struct nics* n, const char* sub,
                                    char* err, size_t errcap)
{
    const bool la = p->link_aggregation;
    const bool dynamic = la && n->dynamic;
    const bool np = p->network_proxy;
    const bool pin = proxy_pinned(p);
    const bool primary = !la && n->primary[0];
    const bool main_is_wifi = primary ? n->primary_type == NA_IF_TYPE_WIFI : p->app->main_nic == NA_NIC_WIFI;
    const bool need_eth = la || (primary ? n->primary_type == NA_IF_TYPE_ETHERNET : !main_is_wifi);
    const bool need_wifi = la || main_is_wifi;
    const char* main_direct = main_is_wifi ? "wifi-direct" : need_eth ? "eth-direct" : "main-direct";
    const char* pin_name = dynamic || n->primary[0] ? n->primary : (main_is_wifi ? n->wifi : n->eth);
    const bool wait_primary = pin && !pin_name[0];
    if (!dynamic && !primary && ((need_eth && n->eth[0] == '\0') || (need_wifi && n->wifi[0] == '\0'))) {
        snprintf(err, errcap, "%s",
                 la ? "需要已连接的以太网和 Wi-Fi 网卡"
                    : (main_is_wifi ? "需要已连接的 Wi-Fi 网卡" : "需要已连接的以太网网卡"));
        return NULL;
    }
    struct geo_files geo = {0};
    if (geo_readable(p, "GeoSite.dat")) geo.available |= GEO_SITE;
    if (geo_readable(p, "geoip.metadb")) geo.available |= GEO_IP;
    if (geo_readable(p, "ASN.mmdb")) geo.available |= GEO_ASN;
    abuf b = {0};
    abuf_printf(&b, "mixed-port: %d\nallow-lan: false\nbind-address: 127.0.0.1\nmode: rule\nlog-level: info\n"
                    "find-process-mode: strict\n"
                    "ipv6: false\nexternal-controller: 127.0.0.1:%d\nsecret: %s\nprofile:\n  store-selected: true\n"
                    "geodata-mode: false\ngeo-auto-update: false\n"
                    "geox-url: {mmdb: '', geosite: '', geoip: '', asn: ''}\n\n",
                PROXY_PORT, PROXY_API_PORT, p->secret);
    if (!dynamic || np) abuf_adds(&b, "proxies:");
    /* A node without UDP support must not fall through to the user's
     * DIRECT rules in global mode. Rematch into a closed two-rule list. */
    if (np) abuf_adds(&b, "\n  - name: na-global\n    type: rematch\n    target-sub-rule: na-global-only");
    if (primary) {
        abuf_printf(&b, "\n  - name: %s\n    type: direct\n    interface-name: ", main_direct);
        abuf_yaml_dq(&b, n->primary);
    } else if (!dynamic && need_eth) {
        abuf_adds(&b, "\n  - name: eth-direct\n    type: direct\n    interface-name: ");
        abuf_yaml_dq(&b, n->eth);
    }
    if (!primary && !dynamic && need_wifi) {
        abuf_adds(&b, "\n  - name: wifi-direct\n    type: direct\n    interface-name: ");
        abuf_yaml_dq(&b, n->wifi);
    }
    if (pin && la && !wait_primary) {
        /* The primary may be outside na-links, or one of several equal-type
         * cards. Never use a type selector or a round-robin slot to bind it. */
        abuf_adds(&b, "\n  - name: na-primary-direct\n    type: direct\n    interface-name: ");
        abuf_yaml_dq(&b, pin_name);
    }
    if (np || dynamic) abuf_adds(&b, "\n\nproxy-providers:\n");
    if (dynamic) {
        abuf_adds(&b, "  na-links:\n    type: file\n    path: ./" PROXY_ROUTES_FILE
                      "\n    health-check:\n      enable: false\n");
    }
    if (wait_primary) {
        /* Keep the rules and the working aggregate. With the whole sub
         * provider absent, no node can be dialled even by a background check. */
        abuf_adds(&b, "\nproxy-groups:\n"
                      "  - name: proxy-select\n    type: select\n    proxies: [REJECT]\n"
                      "  - name: proxy-auto\n    type: select\n    proxies: [REJECT]\n");
    } else if (np) {
        abuf_adds(&b, "  sub:\n    type: file\n    path: ./" PROXY_NODES_FILE "\n");
        /* These internal adapters re-enter the rule engine or DNS relay
         * without using the provider's outbound dialer. */
        if (pin) abuf_adds(&b, "    exclude-type: 'rematch|dns'\n");
        abuf_adds(&b, "    health-check:\n      enable: true\n"
                      "      url: " PROXY_HEALTH_URL "\n      interval: 600\n    override:\n      dialer-proxy: ");
        abuf_adds(&b, la ? (pin ? "na-primary-direct" : "dual-direct") : main_direct);
        if (pin) {
            /* Some node types (e.g. direct) consume interface-name directly. */
            abuf_adds(&b, "\n      interface-name: ");
            abuf_yaml_dq(&b, pin_name);
        }
        abuf_adds(&b, "\n");
        if (need_eth && !pin) {
            abuf_adds(&b, "  sub-delay-eth:\n    type: file\n    path: ./" PROXY_NODES_FILE "\n    health-check:\n"
                          "      enable: false\n    override:\n      additional-prefix: \"[E] \"\n      dialer-proxy: eth-direct\n");
        }
        if (need_wifi && !pin) {
            abuf_adds(&b, "  sub-delay-wifi:\n    type: file\n    path: ./" PROXY_NODES_FILE "\n    health-check:\n"
                          "      enable: false\n    override:\n      additional-prefix: \"[W] \"\n      dialer-proxy: wifi-direct\n");
        }
        abuf_adds(&b, "\nproxy-groups:\n"
                      "  - name: proxy-select\n    type: select\n    use: [sub]\n    proxies: [proxy-auto]\n"
                      "  - name: proxy-auto\n    type: url-test\n    use: [sub]\n");
        /* Without an explicit URL the group inherits sub's health check. */
        abuf_adds(&b, pin ? "    empty-fallback: REJECT\n    tolerance: 50\n"
                          : "    url: " PROXY_HEALTH_URL "\n    interval: 600\n    tolerance: 50\n");
        const char* checks = dynamic ? "" : "    url: " PROXY_HEALTH_URL "\n    interval: 86400\n";
        if (need_eth && !pin)
            abuf_printf(&b, "  - name: delay-eth\n    type: url-test\n    use: [sub-delay-eth]\n%s"
                            "    lazy: true\n    hidden: true\n", checks);
        if (need_wifi && !pin)
            abuf_printf(&b, "  - name: delay-wifi\n    type: url-test\n    use: [sub-delay-wifi]\n%s"
                            "    lazy: true\n    hidden: true\n", checks);
    } else if (la) {
        abuf_adds(&b, "\nproxy-groups:\n");
    }
    if (dynamic) {
        /* A file provider keeps the old group names stable across hotplug.
         * No URL/interval here: readiness comes from the per-link workers. */
        abuf_adds(&b, "  - name: dual-direct\n    type: load-balance\n    strategy: round-robin\n"
                      "    use: [na-links]\n    empty-fallback: REJECT\n"
                      "  - name: eth-direct\n    type: select\n    use: [na-links]\n"
                      "    filter: '^na-e-[0-9]+-0$'\n    empty-fallback: REJECT\n    hidden: true\n"
                      "  - name: wifi-direct\n    type: select\n    use: [na-links]\n"
                      "    filter: '^na-w-[0-9]+-0$'\n    empty-fallback: REJECT\n    hidden: true\n");
        /* Slot zero on the first eligible adapter exists at any weight.
         * Provider refresh follows hotplug without pinning the proxy node. */
        if (p->routing.windows_direct)
            abuf_adds(&b, "  - name: na-windows-direct\n    type: select\n    use: [na-links]\n"
                          "    filter: '^na-[ewo]-0-0$'\n    empty-fallback: REJECT\n    hidden: true\n");
    } else if (la) {
        abuf_adds(&b, "  - name: dual-direct\n    type: load-balance\n    strategy: round-robin\n    proxies: [eth-direct, wifi-direct]\n"
                      "    url: http://connect.rom.miui.com/generate_204\n    interval: 20\n    lazy: false\n");
    }
    if (np || la) {
        const char* global = mode_target(p, "global");
        const char* first = mode_target(p, p->mode);
        abuf_printf(&b, "  - name: na-mode\n    type: select\n    hidden: true\n    proxies: [%s, %s, %s]\n",
                    first, strcmp(first, "PASS") == 0 ? "DIRECT" : "PASS",
                    strcmp(first, global) == 0 ? "DIRECT" : global);
    }
    if (p->want_tun) {
        /* Keep the local hotspot subnet reachable via its on-link route.
         * No strict-route firewall or DNS changes to Windows ICS. */
        abuf_adds(&b, "\ntun:\n  enable: true\n  device: ESNetauth-TUN\n  stack: system\n"
                      "  auto-route: true\n  auto-detect-interface: true\n  strict-route: false\n"
                      "  dns-hijack:\n    - any:53\n");
    }
    if (np || la || p->want_tun) emit_dns(&b, p, np && !wait_primary, &geo);
    if (np) abuf_adds(&b, "\nsub-rules:\n  na-global-only:\n    - MATCH,proxy-select\n    - MATCH,REJECT\n");
    abuf_adds(&b, "\nrules:\n");
    if (np || la) {
        abuf_adds(&b, "  - NETWORK,tcp,na-mode\n"
                      "  - NETWORK,udp,na-mode\n");
    }
    struct portal_rules portals = {.out = &b};
    emit_portal(&portals, p->app->active.portal);
    portals.legacy = p->app->active.portal;
    if (p->app->links) na_links_portals(p->app, emit_portal, &portals);
    if (portals.invalid) {
        free(b.data);
        snprintf(err, errcap, "认证门户地址无效");
        return NULL;
    }
    if (np || la) emit_local_rules(&b);

    /* Parse rules.txt once. Rejects precede the process bypass, while explicit
     * routes precede Windows and domestic defaults. MATCH remains the user's fallback. */
    abuf custom = {0}, match = {0};
    emit_custom_rules(&b, &custom, &match, p, &geo, need_eth, need_wifi);
    bypass_reload_for_config(p);
    if (np) {
        for (size_t i = 0; i < p->bypass.count; ++i) {
            const char* name = p->bypass.items[i];
            if (name[0] == '\0') continue;
            const bool wildcard = strchr(name, '*') != NULL || strchr(name, '?') != NULL;
            abuf_adds(&b, "  - '");
            abuf_adds(&b, wildcard ? "PROCESS-NAME-WILDCARD," : "PROCESS-NAME,");
            for (const char* c = name; *c != '\0'; ++c) {
                if (*c == '\'') abuf_adds(&b, "''");
                else abuf_add(&b, c, 1);
            }
            abuf_adds(&b, ",DIRECT'\n");
        }
    }
    if (custom.failed || match.failed) b.failed = true;
    abuf_add(&b, custom.data, custom.len);
    free(custom.data);
    if ((np || la) && p->routing.windows_direct) {
        const char* single = dynamic ? "na-windows-direct" : main_direct;
        emit_windows_rules(&b, single, la && p->routing.windows_update_aggregate ? "dual-direct" : single);
    }
    if (np || la) emit_cn_rules(&b, p, &geo);
    bool has_match = match.len != 0;
    abuf_add(&b, match.data, match.len);
    free(match.data);
    if (np && !has_match && sub != NULL) {
        const char* direct_target = la ? "dual-direct" : "DIRECT";
        const char* proxy_target = "proxy-select";
        abuf rt = {0};
        bool sub_has_match = false;
        if (!emit_rules(&rt, &geo, sub, direct_target, proxy_target, &sub_has_match, err, errcap)) {
            free(rt.data);
            free(b.data);
            return NULL;
        }
        if (rt.len > 0) {
            abuf_add(&b, rt.data, rt.len);
            if (sub_has_match) has_match = true;
        }
        free(rt.data);
    }
    if (!has_match) {
        const char* fallback_target = np ? "proxy-select" : (la ? "dual-direct" : "DIRECT");
        abuf_printf(&b, "  - MATCH,%s\n", fallback_target);
    }
    if (geo.skipped) {
        char warning[160];
        snprintf(warning, sizeof warning, "无法读取%s%s%s，已跳过依赖这些文件的分流规则",
                 geo.skipped & GEO_SITE ? " GeoSite.dat" : "",
                 geo.skipped & GEO_IP ? " geoip.metadb" : "",
                 geo.skipped & GEO_ASN ? " ASN.mmdb" : "");
        if (p->app) na_web_log(p->app, NA_LOG_WARN, warning);
        const size_t used = strlen(p->rules_warning);
        snprintf(p->rules_warning + used, sizeof p->rules_warning - used, "%s%s", used ? "。" : "", warning);
    }
    if (b.failed) { snprintf(err, errcap, "配置生成失败（内存不足）"); free(b.data); return NULL; }
    return b.data;
}

static char* build_config(struct na_proxy* p, bool dynamic, const char* sub, char* err, size_t errcap)
{
    struct nics n = {.dynamic = dynamic};
    const bool pin = proxy_pinned(p);
    p->waiting_for_primary = false;
    if (dynamic && !pin) return build_config_with_nics(p, &n, sub, err, errcap);
    if ((!p->link_aggregation || pin) && p->app->links &&
        na_links_primary(p->app, n.primary, sizeof n.primary, &n.primary_type)) {
        if (!n.primary[0] || rule_part_has_ctrl(n.primary)) {
            snprintf(err, errcap, "主网卡名称无效");
            return NULL;
        }
        set_text(p->bound_interface, sizeof p->bound_interface, n.primary);
        p->bound_type = n.primary_type;
    } else if (pin && p->app->links) {
        p->waiting_for_primary = true;
        p->bound_interface[0] = '\0';
        p->bound_type = 0;
        if (!dynamic) {
            snprintf(err, errcap, "主网卡不可用，恢复后将自动启动网络代理");
            return NULL;
        }
    } else {
        (void)na_win32_visit_adapters(visit_nic, &n);
        const bool wifi = p->app->main_nic == NA_NIC_WIFI;
        set_text(p->bound_interface, sizeof p->bound_interface, wifi ? n.wifi : n.eth);
        p->bound_type = wifi ? NA_IF_TYPE_WIFI : NA_IF_TYPE_ETHERNET;
    }
    return build_config_with_nics(p, &n, sub, err, errcap);
}

char* na_proxy_build_config_for_test(const struct na_proxy* proxy, bool link_aggregation,
                                     bool network_proxy, bool want_tun,
                                     const char* eth_nic, const char* wifi_nic, const char* sub,
                                     char* err, size_t errcap)
{
    if (proxy == NULL) {
        if (err != NULL && errcap > 0) snprintf(err, errcap, "proxy is NULL");
        return NULL;
    }
    struct na_proxy copy = *proxy;
    copy.link_aggregation = link_aggregation;
    copy.network_proxy = network_proxy;
    copy.want_tun = want_tun;
    struct nics n = {0};
    if (eth_nic != NULL) set_text(n.eth, sizeof n.eth, eth_nic);
    if (wifi_nic != NULL) set_text(n.wifi, sizeof n.wifi, wifi_nic);
    return build_config_with_nics(&copy, &n, sub, err, errcap);
}

/* --------------------------------------------------------------- system proxy */

#define IE_SETTINGS L"Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings"

#define SYSTEM_PROXY_SERVER "127.0.0.1:7899"

/* A missing value is a valid snapshot. Unsupported types and read errors are not. */
static bool reg_read_enable(bool* present, DWORD* value)
{
    DWORD size = sizeof *value;
    const LONG rc = RegGetValueW(HKEY_CURRENT_USER, IE_SETTINGS, L"ProxyEnable",
                                 RRF_RT_REG_DWORD, NULL, value, &size);
    *present = rc == ERROR_SUCCESS;
    return *present || rc == ERROR_FILE_NOT_FOUND;
}

static bool reg_read_server(bool* present, char* out, size_t cap)
{
    wchar_t* buf = malloc(32768u * sizeof *buf);
    if (!buf) return false;
    DWORD size = 32768u * sizeof *buf;
    const LONG rc = RegGetValueW(HKEY_CURRENT_USER, IE_SETTINGS, L"ProxyServer",
                                 RRF_RT_REG_SZ | RRF_NOEXPAND, NULL, buf, &size);
    *present = rc == ERROR_SUCCESS;
    char* utf8 = *present ? na_win32_utf8(buf) : NULL;
    free(buf);
    const bool ok = rc == ERROR_FILE_NOT_FOUND || (utf8 != NULL && strlen(utf8) < cap);
    if (ok) set_text(out, cap, utf8);
    free(utf8);
    return ok;
}

static bool reg_write(const wchar_t* name, DWORD type, const void* data, DWORD size)
{
    HKEY key = NULL;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, IE_SETTINGS, 0, KEY_SET_VALUE, &key) != ERROR_SUCCESS) return false;
    const LONG rc = data ? RegSetValueExW(key, name, 0, type, (const BYTE*)data, size)
                         : RegDeleteValueW(key, name);
    RegCloseKey(key);
    return rc == ERROR_SUCCESS || (!data && rc == ERROR_FILE_NOT_FOUND);
}

static bool reg_write_server(const char* value)
{
    wchar_t* wide = value ? na_win32_wide(value) : NULL;
    if (value && !wide) return false;
    const DWORD size = wide ? (DWORD)((wcslen(wide) + 1) * sizeof *wide) : 0;
    const bool ok = reg_write(L"ProxyServer", REG_SZ, wide, size);
    free(wide);
    return ok;
}

static void notify_wininet(void)
{
    (void)InternetSetOptionW(NULL, INTERNET_OPTION_SETTINGS_CHANGED, NULL, 0);
    (void)InternetSetOptionW(NULL, INTERNET_OPTION_REFRESH, NULL, 0);
}

static bool system_proxy_disable(struct na_proxy* p)
{
    if (!p->prev_saved) return !p->system_proxy_now;
    bool have_server = false, have_enable = false;
    DWORD enabled = 0;
    char current[sizeof p->prev_server];
    if (!reg_read_server(&have_server, current, sizeof current) ||
        !reg_read_enable(&have_enable, &enabled)) return false;

    /* If another client took over, relinquish ownership without undoing its changes.
     * Never touch ProxyOverride: this client does not need to modify exclusions. */
    if (have_server && strcmp(current, SYSTEM_PROXY_SERVER) == 0) {
        if (have_enable && enabled == 1 &&
            !reg_write(L"ProxyEnable", REG_DWORD, p->prev_enable_present ? &p->prev_enable : NULL,
                       sizeof p->prev_enable)) return false;
        const bool ok = reg_write_server(p->prev_server_present ? p->prev_server : NULL);
        notify_wininet();
        if (!ok) return false;
    } else {
        /* The address was changed out of band, including during a crash.
         * Do not immediately reapply our own address when the core starts. */
        p->want_system_proxy = false;
    }
    p->system_proxy_now = false;
    p->prev_saved = false;
    if (!settings_save(p)) {
        p->prev_saved = true; /* recover on the next tick or next launch */
        return false;
    }
    return true;
}

static bool system_proxy_enable(struct na_proxy* p)
{
    if (p->system_proxy_now) return true;
    if (p->prev_saved && !system_proxy_disable(p)) return false;
    p->prev_enable = 0;
    if (!reg_read_enable(&p->prev_enable_present, &p->prev_enable) ||
        !reg_read_server(&p->prev_server_present, p->prev_server, sizeof p->prev_server)) return false;
    p->prev_saved = true;
    if (!settings_save(p)) {
        p->prev_saved = false;
        return false;
    }
    /* Save the address before enabling it, so partial writes can be identified and undone. */
    const DWORD enabled = 1;
    if (!reg_write_server(SYSTEM_PROXY_SERVER) ||
        !reg_write(L"ProxyEnable", REG_DWORD, &enabled, sizeof enabled)) {
        (void)system_proxy_disable(p);
        return false;
    }
    notify_wininet();
    p->system_proxy_now = true;
    return true;
}

static bool restore_system_proxy(struct na_proxy* p)
{
    if (!p->prev_saved && !p->system_proxy_now) return true;
    if (system_proxy_disable(p)) return true;
    set_text(p->last_error, sizeof p->last_error, "系统代理恢复未完成，已保留备份，将重试");
    p->next_restore = GetTickCount64() + 3000;
    na_web_log(p->app, NA_LOG_WARN, p->last_error);
    return false;
}

/* ----------------------------------------------------------- core lifecycle */

static bool is_elevated(void)
{
    HANDLE token = NULL;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return false;
    TOKEN_ELEVATION elevation;
    DWORD size = sizeof elevation;
    const bool result = GetTokenInformation(token, TokenElevation, &elevation, sizeof elevation, &size) != 0 &&
                        elevation.TokenIsElevated != 0;
    CloseHandle(token);
    return result;
}

static bool proxy_terminate(struct na_proxy* p);
static bool recover_provider(struct na_proxy* p);

static void set_routes(struct na_proxy* p, struct route_config routes)
{
    free(p->routes.yaml);
    p->routes = routes;
    p->routes_due = 0;
}

static bool write_routes(struct na_proxy* p, const char* yaml, char* err, size_t cap)
{
    if (!g_mihomo.validate_provider || g_mihomo.validate_provider(yaml) != 0) {
        snprintf(err, cap, "聚合线路校验失败，请检查配套版本的 mihomo.dll");
        return false;
    }
    if (!na_pf_file_replace_private(p->routes_path, yaml, strlen(yaml))) {
        snprintf(err, cap, "无法写入聚合线路配置");
        return false;
    }
    return true;
}

static bool load_routes(struct na_proxy* p)
{
    hresp response = {0};
    const bool ok = api_request(p, L"PUT", L"/providers/proxies/na-links", NULL, 0, &response)
                 && (response.status == 204 || response.status == 200);
    hresp_free(&response);
    return ok;
}

/* The switches remain enabled while waiting. Never send WinINET traffic to
 * a stopped core. A later route generation resumes startup automatically. */
static void pause_routes(struct na_proxy* p)
{
    p->api_ready = false;
    p->pause_pending = !restore_system_proxy(p) && p->system_proxy_now;
    if (!p->pause_pending && p->running) (void)proxy_terminate(p);
}

static void wait_for_links(struct na_proxy* p, uint64_t generation)
{
    p->waiting_for_links = true;
    p->waiting_for_primary = false;
    set_routes(p, (struct route_config){.generation = generation});
    set_text(p->last_error, sizeof p->last_error, "暂无可用于聚合的线路，线路恢复后将自动启动代理");
    pause_routes(p);
}

static bool proxy_start(struct na_proxy* p, char* err, size_t errcap)
{
    if (p->credentials_locked) {
        snprintf(err, errcap, "无法读取或创建代理凭据");
        return false;
    }
    if (p->stop_unconfirmed && !proxy_terminate(p)) {
        snprintf(err, errcap, "代理内核上次停止尚未确认");
        return false;
    }
    if (p->pause_pending) {
        snprintf(err, errcap, "正在还原系统代理，请稍后重试");
        return false;
    }
    if (p->running) return true;
    p->waiting_for_links = false;
    p->waiting_for_primary = false;
    p->routes_due = 0;
    if (p->mihomo_path[0] == '\0' || !file_exists(p->mihomo_path)) {
        (void)detect_mihomo(p);
    }
    if (p->mihomo_path[0] == '\0' || !file_exists(p->mihomo_path)) {
        snprintf(err, errcap, "%s",
                 is_elevated()
                     ? "未找到 mihomo.dll（管理员模式下仅允许从程序同目录加载 mihomo.dll）"
                     : "未找到 mihomo.dll（请把 mihomo.dll 放在程序或配置目录）");
        return false;
    }
    char* sub = NULL;
    size_t sub_len = 0;
    if (p->network_proxy) {
        if (p->recovery_pending && !recover_provider(p)) {
            snprintf(err, errcap, "上次订阅更新未完成，无法恢复旧文件");
            return false;
        }
        char* nodes = NULL;
        size_t nodes_len = 0;
        bool have_nodes = na_pf_file_read(p->nodes_path, PROXY_SUB_LIMIT, &nodes, &nodes_len) && nodes_len > 0;
        free(nodes);
        if (!have_nodes) {
            /* 旧版升级：只有 proxy-subscription.yaml 时，自动抽出 proxies 生成 nodes 文件 */
            char* old = NULL;
            size_t old_len = 0;
            if (na_pf_file_read(p->sub_path, PROXY_SUB_LIMIT, &old, &old_len) && old_len > 0) {
                int mc = 0;
                char* nd = extract_proxies_block(old, &mc);
                if (nd != NULL) {
                    if (na_pf_file_replace_private(p->nodes_path, nd, strlen(nd))) { have_nodes = true; p->node_count = mc; settings_save(p); }
                    free(nd);
                }
            }
            free(old);
        }
        if (!have_nodes) {
            snprintf(err, errcap, "还没有节点数据，请先导入订阅或 Clash 配置");
            return false;
        }
        if (file_exists(p->sub_path) &&
            !na_pf_file_read(p->sub_path, PROXY_SUB_LIMIT, &sub, &sub_len)) {
            snprintf(err, errcap, "已保存的订阅无法完整读取，已停止加载");
            return false;
        }
        if (sub_len == 0) { free(sub); sub = NULL; }
    }
    struct route_list list = {0};
    struct route_config routes = {0};
    const bool dynamic = p->link_aggregation && p->app->links && na_links_routes(p->app, collect_route, &list);
    if (dynamic) {
        routes.generation = na_links_generation(p->app);
        if (!list.failed && !list.count) {
            free(sub);
            free(list.items);
            wait_for_links(p, routes.generation);
            return true;
        }
        if (!render_routes(&routes, &list)) {
            free(sub);
            free(list.items);
            snprintf(err, errcap, "无法生成聚合线路配置");
            return false;
        }
    }
    free(list.items);
    char* cfg = build_config(p, dynamic, sub, err, errcap);
    free(sub);
    if (!cfg) {
        free(routes.yaml);
        if (dynamic || !p->waiting_for_primary) return false;
        set_text(p->last_error, sizeof p->last_error, err);
        set_routes(p, (struct route_config){0});
        pause_routes(p);
        return true;
    }
    if (!na_pf_file_replace_private(p->yaml_path, cfg, strlen(cfg))) {
        snprintf(err, errcap, "无法写入代理配置");
        free(cfg);
        free(routes.yaml);
        return false;
    }
    free(cfg);
    if (p->want_tun && !is_elevated()) {
        snprintf(err, errcap, "TUN 模式需要以管理员身份运行 ESNetauth_Pro.exe");
        free(routes.yaml);
        return false;
    }
    if (!ensure_mihomo_dll(p->mihomo_path, err, errcap) ||
        (dynamic && !write_routes(p, routes.yaml, err, errcap))) {
        free(routes.yaml);
        return false;
    }
    if (g_mihomo.set_log_file != NULL) {
        (void)g_mihomo.set_log_file(p->log_path);
    }
    const int start_rc = g_mihomo.start(p->dir, p->yaml_path);
    if (start_rc != 0) {
        free(routes.yaml);
        if (start_rc == 2) p->stop_unconfirmed = true;
        char dll_err[256] = {0};
        fetch_mihomo_error(dll_err, sizeof dll_err);
        if (g_mihomo.set_log_file != NULL) {
            (void)g_mihomo.set_log_file(NULL);
        }
        if (dll_err[0] != '\0') {
            snprintf(err, errcap, "启动 mihomo 内核失败：%s", dll_err);
        } else {
            snprintf(err, errcap, "启动 mihomo 内核失败");
        }
        return false;
    }
    p->running = true;
    /* ApplyConfig logs provider initialization errors without failing startup.
     * Check the specific provider before making this instance available. */
    if (dynamic && !load_routes(p)) {
        free(routes.yaml);
        snprintf(err, errcap, "代理内核无法加载聚合线路");
        (void)proxy_terminate(p);
        return false;
    }
    p->pid = GetCurrentProcessId();
    set_routes(p, routes);
    p->tun = (struct tun_watch){.generation = p->tun.generation % INT32_MAX + 1};
    p->api_ready = false;
    p->next_api_probe = (uint64_t)GetTickCount64();
    p->last_error[0] = '\0';
    const char* ver = (g_mihomo.version != NULL) ? g_mihomo.version() : NULL;
    if (ver != NULL && ver[0] != '\0') {
        char log_msg[160];
        snprintf(log_msg, sizeof log_msg, "代理内核 mihomo (DLL %s) 已启动", ver);
        na_web_log(p->app, NA_LOG_INFO, log_msg);
    } else {
        na_web_log(p->app, NA_LOG_INFO, "代理内核 mihomo (DLL) 已启动");
    }
    return true;
}

static bool proxy_terminate(struct na_proxy* p)
{
    if (p->job && !p->job->url[0]) job_detach(p, "代理内核已切换，测速已取消");
    bool stopped = true;
    bool core_stopped = true;
    if (mihomo_dll_loaded() && g_mihomo.stop != NULL) {
        const int rc = g_mihomo.stop();
        if (g_mihomo.set_log_file != NULL) {
            (void)g_mihomo.set_log_file(NULL);
        }
        core_stopped = (g_mihomo.is_running == NULL || g_mihomo.is_running() == 0);
        stopped = (rc == 0) && core_stopped;
        if (rc != 0) {
            char dll_err[220] = {0};
            fetch_mihomo_error(dll_err, sizeof dll_err);
            char msg[300];
            if (dll_err[0] != '\0') {
                snprintf(msg, sizeof msg, "停止 mihomo 内核异常：%s", dll_err);
            } else {
                snprintf(msg, sizeof msg, "停止 mihomo 内核返回错误 (%d)", rc);
            }
            na_web_log(p->app, NA_LOG_WARN, msg);
        }
    }
    if (stopped || core_stopped) {
        p->running = false;
        p->api_ready = false;
        p->pid = 0;
    }
    p->stop_unconfirmed = !stopped;
    if (!stopped) {
        p->next_retry = GetTickCount64() + 3000;
        set_text(p->last_error, sizeof p->last_error, "代理内核停止尚未确认，将继续检查");
    }
    return stopped;
}

static bool proxy_stop_for_restart(struct na_proxy* p, char* err, size_t errcap)
{
    if (p->pause_pending) {
        snprintf(err, errcap, "正在还原系统代理，请稍后重试");
        return false;
    }
    if (proxy_terminate(p)) return true;
    if (!p->running) (void)restore_system_proxy(p);
    snprintf(err, errcap, "停止旧代理内核失败，无法重启");
    return false;
}

static bool change_mode(struct na_proxy* p, const char* mode)
{
    hresp r = {0};
    char payload[64];
    snprintf(payload, sizeof payload, "{\"name\":\"%s\"}", mode_target(p, mode));
    const bool ok = api_request(p, L"PUT", L"/proxies/na-mode", payload, strlen(payload), &r)
                 && (r.status == 200 || r.status == 204);
    hresp_free(&r);
    return ok;
}

static void after_ready(struct na_proxy* p)
{
    if (!change_mode(p, p->mode)) {
        set_text(p->last_error, sizeof p->last_error, "代理模式设置失败，将重新尝试");
        (void)restore_system_proxy(p);
        p->next_api_probe = GetTickCount64() + 3000;
        return;
    }
    p->api_ready = true;
    p->last_error[0] = '\0';
    na_web_log(p->app, NA_LOG_INFO, "代理内核已就绪");
    if (p->want_system_proxy && !p->system_proxy_now && !system_proxy_enable(p)) {
        set_text(p->last_error, sizeof p->last_error, "未能启用系统代理，请检查权限后重试");
    }
}

static bool start_or_restore(struct na_proxy* p, char* err, size_t cap)
{
    if (proxy_start(p, err, cap)) return true;
    set_text(p->last_error, sizeof p->last_error, err);
    p->next_retry = GetTickCount64() + 10000;
    (void)restore_system_proxy(p);
    return false;
}

static void job_poll(struct na_proxy* p);

/* --------------------------------------------------------------------- tick */

static bool refresh_routes(struct na_proxy* p, uint64_t now)
{
    const uint64_t generation = na_links_generation(p->app);
    if (generation == p->routes.generation) return true;
    struct route_list list = {0};
    struct route_config routes = {.generation = generation};
    char err[256] = {0};
    const bool dynamic = na_links_routes(p->app, collect_route, &list);
    if (dynamic && !list.failed && !list.count) {
        free(list.items);
        wait_for_links(p, generation);
        return false;
    }
    /* Coalesce arrivals/speed changes, but never extend this window on new
     * samples. A drop in live route count bypasses the debounce. */
    if (!p->routes_due) p->routes_due = now + PROXY_ROUTES_DEBOUNCE_MS;
    if (list.count >= p->routes.count && now < p->routes_due) { free(list.items); return false; }
    const bool valid = dynamic && render_routes(&routes, &list);
    free(list.items);
    if (!valid) {
        snprintf(err, sizeof err, "无法生成聚合线路配置");
    } else if (!strcmp(p->routes.yaml, routes.yaml)) {
        set_routes(p, routes);
        return true;
    } else if (write_routes(p, routes.yaml, err, sizeof err)) {
        if (load_routes(p)) {
            set_routes(p, routes);
            return true;
        }
        /* A file watcher can have applied the replacement even if PUT failed.
         * Restore the known file and pause rather than keep stale exits live. */
        const bool restored = na_pf_file_replace_private(p->routes_path, p->routes.yaml, strlen(p->routes.yaml));
        snprintf(err, sizeof err, "%s", restored ? "更新聚合线路失败，已还原配置" : "更新和还原聚合线路配置均失败");
    }
    free(routes.yaml);
    set_text(p->last_error, sizeof p->last_error, err);
    na_web_log(p->app, NA_LOG_WARN, err);
    p->next_retry = now + 10000;
    pause_routes(p);
    return false;
}

/* Primary eligibility is independent of aggregate membership and weights. */
static bool primary_changed(const struct na_proxy* p)
{
    char name[sizeof p->bound_interface];
    unsigned type;
    if (!na_links_primary(p->app, name, sizeof name, &type))
        return proxy_pinned(p) && !p->waiting_for_primary;
    return p->waiting_for_primary || type != p->bound_type || strcmp(name, p->bound_interface);
}

static void tun_state_changed(struct na_proxy* p, enum tun_state state)
{
    if (p->tun.state == state) return;
    p->tun.state = state;
    static const char* const notes[] = {
        "正在检查桌面 TUN", "桌面 TUN 接口和路由正常", "桌面 TUN 正在等待可用上行",
        "无法确认桌面 TUN 状态，已暂停自动恢复", "桌面 TUN 接口或路由发生变化，正在复核",
        "正在重新绑定桌面 TUN", "桌面 TUN 未恢复，请检查网络或重新开启 TUN"
    };
    na_web_log(p->app, state == TUN_FAILED || state == TUN_UNKNOWN ? NA_LOG_WARN : NA_LOG_INFO, notes[state]);
}

/* The public status endpoint reads this cache only. Never promote a running
 * DLL, a saved preference or a successful start to a healthy TUN. */
static const char* tun_status(const struct na_proxy* p)
{
    static const char* const names[] = {
        "checking", "healthy", "offline", "unknown", "degraded", "recovering", "failed"
    };
    if (!p->want_tun) return "off";
    if (p->stop_unconfirmed) return "failed";
    if (p->waiting_for_links || p->waiting_for_primary || p->pause_pending) return "offline";
    if (!p->tun.retry_start && (!p->running || !p->api_ready))
        return p->tun.state == TUN_RECOVERING ? "recovering" : "checking";
    return names[p->tun.state];
}

static void tun_online_route(void* ctx, const char* id, const char* name, unsigned weight, unsigned type)
{
    (void)id; (void)name; (void)type;
    if (weight) *(bool*)ctx = true;
}

static bool tun_uplink_ready(const struct na_proxy* p)
{
    na_web_t* app = p->app;
    if (p->waiting_for_links || p->waiting_for_primary || app->manual_offline) return false;
    if (!app->links)
        return !app->active.enabled || app->engine.status == NA_ENGINE_ONLINE || app->engine.status == NA_ENGINE_OPEN;
    if (p->link_aggregation) {
        /* During a failed restart routes.count still describes the old core. */
        bool online = false;
        if (!na_links_routes(app, tun_online_route, &online) || !online) return false;
        if (!proxy_pinned(p)) return true;
    }
    char name[sizeof p->bound_interface];
    unsigned type;
    return na_links_primary(app, name, sizeof name, &type);
}

/* Run on the owner thread after current link/mode changes. A driver may
 * leave a stale packet handle even after Windows puts the route back. */
static void tun_tick(struct na_proxy* p, uint64_t now)
{
    struct tun_watch* t = &p->tun;
    na_web_t* app = p->app;
    if (!p->want_tun || !proxy_core_needed(p) || now < t->next_probe ||
        (!p->api_ready && !t->retry_start)) return;
    t->next_probe = now + TUN_PROBE_MS;
    uint64_t stamp = 0;
    enum na_tun_health sample = tun_uplink_ready(p) ? na_tun_probe(&stamp) : NA_TUN_OFFLINE;
    if (!p->running && sample == NA_TUN_OK) sample = NA_TUN_UNKNOWN;
    if (sample == NA_TUN_UNKNOWN || sample == NA_TUN_OFFLINE) {
        t->faults = 0;
        t->healthy_since = 0;
        tun_state_changed(p, sample == NA_TUN_UNKNOWN ? TUN_UNKNOWN : TUN_OFFLINE);
        return;
    }
    if (sample == NA_TUN_OK && !t->retry_start && !t->rebind && (!t->stamp || t->stamp == stamp)) {
        t->stamp = stamp;
        t->faults = 0;
        if (!t->healthy_since) t->healthy_since = now;
        if (now - t->healthy_since >= TUN_REARM_MS) t->attempts = 0;
        tun_state_changed(p, TUN_HEALTHY);
        return;
    }

    t->healthy_since = 0;
    const uint64_t links = na_links_generation(app);
    if (sample != t->last_sample || stamp != t->last_stamp || links != t->last_links) t->faults = 0;
    t->last_sample = sample;
    t->last_stamp = stamp;
    t->last_links = links;
    const bool busy = p->job || InterlockedCompareExchange(&g_worker_busy, 0, 0) ||
        p->credentials_locked || p->recovery_pending || app->session_reinit_pending ||
        app->apply_pending || app->cleanup_pending || app->force_logout_pending ||
        app->exit_requested || app->engine.pending != NA_COMMAND_NONE || na_links_busy(app);
    if (busy) t->faults = 0;
    else if (t->faults < TUN_CONFIRM_SAMPLES) ++t->faults;
    const bool confirmed = t->faults >= TUN_CONFIRM_SAMPLES;
    const bool exhausted = t->attempts >= TUN_MAX_ATTEMPTS;
    if (!confirmed || exhausted || now < t->retry_after) {
        tun_state_changed(p, t->retry_start || (exhausted && confirmed) ? TUN_FAILED : TUN_DEGRADED);
        return;
    }

    /* Use the normal stop/start path, including its system-proxy rollback.
     * A failed start must not slip into the generic unbounded retry loop. */
    const unsigned attempts = t->attempts + 1;
    char err[256] = {0};
    tun_state_changed(p, TUN_RECOVERING);
    if ((p->running && !proxy_stop_for_restart(p, err, sizeof err)) ||
        !start_or_restore(p, err, sizeof err)) {
        t->retry_start = true;
        tun_state_changed(p, TUN_FAILED);
    } else {
        t->retry_start = false;
        if (p->running) t->state = TUN_RECOVERING;
    }
    t->faults = 0;
    t->attempts = attempts;
    const uint64_t finished = GetTickCount64();
    t->next_probe = finished + TUN_PROBE_MS;
    t->retry_after = finished + TUN_RETRY_MS;
}

void na_proxy_tick(na_web_t* app)
{
    struct na_proxy* p = app->proxy;
    if (p == NULL || app->shutdown_state != NA_SHUTDOWN_NONE) return;
    job_poll(p);
    const uint64_t now = (uint64_t)GetTickCount64();
    if (p->pause_pending) {
        if (now >= p->next_restore) pause_routes(p);
        return;
    }
    if (p->prev_saved && (!p->running || !p->system_proxy_now || !p->want_system_proxy) &&
        now >= p->next_restore) (void)restore_system_proxy(p);
    if (p->stop_unconfirmed) {
        if (now < p->next_retry || !proxy_terminate(p)) return;
        p->last_error[0] = '\0';
    }
    if (p->running) {
        if (!mihomo_dll_loaded() || g_mihomo.is_running == NULL || g_mihomo.is_running() == 0) {
            char dll_err[220] = {0};
            fetch_mihomo_error(dll_err, sizeof dll_err);
            p->pid = 0;
            p->running = false;
            p->api_ready = false;
            if (dll_err[0] != '\0') {
                snprintf(p->last_error, sizeof p->last_error, "mihomo 内核已停止：%s", dll_err);
            } else {
                snprintf(p->last_error, sizeof p->last_error, "mihomo 内核已停止");
            }
            na_web_log(app, NA_LOG_WARN, p->last_error);
            (void)restore_system_proxy(p);
            if (p->want_tun && proxy_core_needed(p)) {
                p->tun.retry_start = true;
                p->tun.faults = 0;
                tun_state_changed(p, TUN_FAILED);
            } else if (proxy_core_needed(p) || p->want_system_proxy || p->want_tun) {
                p->link_aggregation = false;
                p->network_proxy = false;
                p->want_system_proxy = false;
                p->want_tun = false;
                settings_save(p);
            }
        } else if (app->links && (proxy_pinned(p) || (!p->link_aggregation && now >= p->next_primary_check))) {
            p->next_primary_check = now + 1000;
            if (primary_changed(p)) {
                char err[320] = {0};
                if (!na_proxy_on_main_nic_changed(app, err, sizeof err)) na_web_log(app, NA_LOG_WARN, err);
                return;
            }
        }
        if (p->running && p->routes.yaml && !refresh_routes(p, now)) return;
        if (p->running && !p->api_ready && now >= p->next_api_probe) {
            p->next_api_probe = now + 400;
            if (api_version_ok(p)) {
                after_ready(p);
            }
        }
        if (p->running) tun_tick(p, now);
    } else if (proxy_core_needed(p)) {
        if (p->want_tun && p->tun.retry_start) {
            tun_tick(p, now);
            return;
        }
        if (p->waiting_for_links && p->link_aggregation && app->links) {
            if (na_links_generation(app) == p->routes.generation) return;
            if (!p->routes_due) p->routes_due = now + PROXY_ROUTES_DEBOUNCE_MS;
            if (now < p->routes_due) return;
        } else if (p->waiting_for_primary && !p->link_aggregation && proxy_pinned(p)) {
            if (!primary_changed(p)) return;
        } else if (now < p->next_retry) return;
        char err[256] = {0};
        (void)start_or_restore(p, err, sizeof err);
    }
}

/* ------------------------------------------------------------------- init */

static bool detect_mihomo(struct na_proxy* p)
{
    static const char* const names[] = {"mihomo.dll", "mihomo\\mihomo.dll"};

    /* 1) Always prefer the executable's own directory (trusted even when elevated). */
    char exe_dir[1024];
    if (get_exe_dir(exe_dir, sizeof exe_dir)) {
        for (size_t i = 0; i < sizeof names / sizeof names[0]; ++i) {
            join_path(p->mihomo_path, sizeof p->mihomo_path, exe_dir, names[i]);
            if (has_dll_extension(p->mihomo_path) && file_exists(p->mihomo_path)) return true;
        }
    }

    /* 2) When running elevated (e.g. TUN mode), never load DLLs from potentially
     *    user-writable config directories or process environment variables. */
    if (!is_elevated()) {
        for (size_t i = 0; i < sizeof names / sizeof names[0]; ++i) {
            join_path(p->mihomo_path, sizeof p->mihomo_path, p->dir, names[i]);
            if (has_dll_extension(p->mihomo_path) && file_exists(p->mihomo_path)) return true;
        }
        const wchar_t* env_dll_w = _wgetenv(L"NA_MIHOMO_DLL_PATH");
        if (env_dll_w != NULL && *env_dll_w != L'\0') {
            char* env_u = na_win32_utf8(env_dll_w);
            if (env_u != NULL) {
                const bool ok = has_dll_extension(env_u) && file_exists(env_u);
                if (ok) set_text(p->mihomo_path, sizeof p->mihomo_path, env_u);
                free(env_u);
                if (ok) return true;
            }
        }
    }

    p->mihomo_path[0] = '\0';
    return false;
}

bool na_proxy_init(na_web_t* app)
{
    struct na_proxy* p = (struct na_proxy*)calloc(1, sizeof *p);
    if (p == NULL) return false;
    p->app = app;
    app->proxy = p;
    dir_of(app->config_path != NULL ? app->config_path : "config.json", p->dir, sizeof p->dir);
    join_path(p->settings_path, sizeof p->settings_path, p->dir, PROXY_SETTINGS_FILE);
    join_path(p->bypass_path, sizeof p->bypass_path, p->dir, PROXY_BYPASS_FILE);
    join_path(p->rules_path, sizeof p->rules_path, p->dir, PROXY_RULES_FILE);
    join_path(p->sub_path, sizeof p->sub_path, p->dir, PROXY_SUB_FILE);
    join_path(p->nodes_path, sizeof p->nodes_path, p->dir, PROXY_NODES_FILE);
    join_path(p->routes_path, sizeof p->routes_path, p->dir, PROXY_ROUTES_FILE);
    join_path(p->journal_path, sizeof p->journal_path, p->dir, PROXY_JOURNAL_FILE);
    join_path(p->yaml_path, sizeof p->yaml_path, p->dir, PROXY_CONFIG_FILE);
    join_path(p->log_path, sizeof p->log_path, p->dir, PROXY_LOG_FILE);
    const char* sensitive[] = {p->settings_path, p->yaml_path, p->nodes_path, p->sub_path, p->journal_path, p->routes_path};
    for (size_t i = 0; i < sizeof sensitive / sizeof sensitive[0]; ++i) {
        if (file_exists(sensitive[i]) && !na_pf_file_protect(sensitive[i]))
            na_web_log(app, NA_LOG_WARN, "无法限制旧代理配置的读取权限，请检查文件权限");
    }
    settings_load(p);
    if (!recover_provider(p)) {
        set_text(p->last_error, sizeof p->last_error, "上次订阅更新未完成，无法恢复旧文件");
        na_web_log(app, NA_LOG_WARN, p->last_error);
    }
    (void)ensure_rules_file(p);
    if (p->secret[0] == '\0') settings_make_secret(p);
    (void)detect_mihomo(p);
    if (!proxy_core_needed(p)) p->want_tun = p->want_system_proxy = false;
    if (p->prev_saved) (void)restore_system_proxy(p);
    return true;
}

void na_proxy_cleanup_for_shutdown(struct na_proxy* p, bool* sys_closed, bool* tun_closed, bool* mihomo_stopped)
{
    bool sys_ok = true;
    bool tun_ok = true;
    bool proc_ok = true;
    if (p != NULL) {
        job_detach(p, "客户端正在退出，代理操作已取消");
        /* 1) Close system proxy and restore original settings. */
        if (p->system_proxy_now || p->prev_saved) {
            sys_ok = system_proxy_disable(p);
        }

        /* 2) Stop in-process mihomo DLL core (synchronously closes TUN, listeners,
         *    ExternalController, and runs executor.Shutdown). */
        if (p->running || p->stop_unconfirmed ||
            (mihomo_dll_loaded() && g_mihomo.is_running != NULL && g_mihomo.is_running() != 0)) {
            proc_ok = proxy_terminate(p);
            if (!proc_ok && p->want_tun) tun_ok = false;
        }
    }
    if (sys_closed != NULL) *sys_closed = sys_ok;
    if (tun_closed != NULL) *tun_closed = tun_ok;
    if (mihomo_stopped != NULL) *mihomo_stopped = proc_ok;
}

static bool restart_after_change(na_web_t* app, char* err, size_t errcap)
{
    if (err != NULL && errcap > 0) err[0] = '\0';
    struct na_proxy* p = app->proxy;
    if (p == NULL || !p->running || p->pause_pending) return true;
    char stop_err[256] = {0};
    if (!proxy_stop_for_restart(p, stop_err, sizeof stop_err)) {
        snprintf(p->last_error, sizeof p->last_error, "%s", stop_err);
        if (err != NULL && errcap > 0) snprintf(err, errcap, "代理内核重启失败：%s", stop_err);
        return false;
    }
    char start_err[256] = {0};
    if (!start_or_restore(p, start_err, sizeof start_err)) {
        if (err != NULL && errcap > 0) snprintf(err, errcap, "代理内核重启失败：%s", start_err);
        return false;
    }
    return true;
}

bool na_proxy_on_main_nic_changed(na_web_t* app, char* err, size_t errcap)
{
    if (app->proxy && app->proxy->link_aggregation && app->proxy->routes.yaml && !proxy_pinned(app->proxy)) {
        if (err && errcap) err[0] = '\0';
        return true;
    }
    return restart_after_change(app, err, errcap);
}

void na_proxy_on_portal_changed(na_web_t* app)
{
    char err[320] = {0};
    if (!restart_after_change(app, err, sizeof err)) na_web_log(app, NA_LOG_WARN, err);
}

void na_proxy_shutdown(struct na_proxy* p)
{
    if (p == NULL) return;
    na_proxy_cleanup_for_shutdown(p, NULL, NULL, NULL);
    free(p->routes.yaml);
    free(p->job_result);
    free(p);
}

/* ------------------------------------------------------------- API helpers */

static char* status_json(struct na_proxy* p)
{
    if (p->mihomo_path[0] == '\0') (void)detect_mihomo(p);
    na_json_writer_t w = {0};
    na_json_write(&w, "{\"available\":%s,\"running\":%s,\"api_ready\":%s,\"pid\":%lu,",
                  jb(p->mihomo_path[0] != '\0'), jb(p->running), jb(p->api_ready), (unsigned long)p->pid);
    na_json_write(&w, "\"mode\":");
    na_json_write_string(&w, p->mode);
    write_routing_settings(&w, p->routing);
    na_json_write(&w, ",\"system_proxy\":%s,\"system_proxy_now\":%s,\"tun\":%s,\"elevated\":%s,",
                  jb(p->want_system_proxy), jb(p->system_proxy_now), jb(p->want_tun), jb(is_elevated()));
    na_json_write(&w, "\"link_aggregation\":%s,\"network_proxy\":%s,\"enabled\":%s,\"main_nic\":\"%s\",",
                  jb(p->link_aggregation), jb(p->network_proxy), jb(proxy_core_needed(p)),
                  na_web_nic_name(p->app->main_nic));
    na_json_write(&w, "\"pin_proxy\":%s,\"waiting_for_primary\":%s,",
                  jb(p->pin_proxy), jb(proxy_pinned(p) && p->waiting_for_primary));
    na_json_write(&w, "\"proxy_port\":%d,\"api_port\":%d,", PROXY_PORT, PROXY_API_PORT);
    na_json_write(&w, "\"stop_unconfirmed\":%s,", jb(p->stop_unconfirmed));
    na_json_write(&w, "\"waiting_for_links\":%s,\"aggregation_count\":%zu,",
                  jb(p->waiting_for_links && p->link_aggregation), p->running ? p->routes.count : 0);
    const char* health = tun_status(p);
    na_json_write(&w, "\"tun_now\":%s,\"tun_health\":\"%s\",\"tun_generation\":%u,\"mode_now\":",
                  jb(!strcmp(health, "healthy")), health, p->want_tun && p->running ? p->tun.generation : 0);
    na_json_write_string(&w, p->api_ready ? p->mode : "");
    na_json_write(&w, ",\"subscription_url\":\"\",\"subscription_configured\":%s,\"subscription_host\":",
                  jb(p->sub_url[0] != '\0'));
    /* Do not expose userinfo, path, query, or fragment in routine polls. */
    const char* authority = strstr(p->sub_url, "://");
    char host[256] = {0};
    if (authority) {
        authority += 3;
        size_t len = strcspn(authority, "/?#@\\");
        if (len < sizeof host && authority[len] != '@' && authority[len] != '\\')
            memcpy(host, authority, len);
    }
    na_json_write_string(&w, host);
    na_json_write(&w, ",\"updated_at\":");
    na_json_write_string(&w, p->updated_at);
    na_json_write(&w, ",\"node_count\":%d,\"upload\":%llu,\"download\":%llu,\"total\":%llu,\"expire\":%lld,",
                  p->node_count, p->upload, p->download, p->total, p->expire);
    na_json_write(&w, "\"import_name\":");
    na_json_write_string(&w, p->import_name);
    na_json_write(&w, ",\"bypass_processes\":[");
    for (size_t i = 0; i < p->bypass.count; ++i) {
        if (i > 0) na_json_write(&w, ",");
        na_json_write_string(&w, p->bypass.items[i]);
    }
    na_json_write(&w, "],\"last_error\":");
    na_json_write_string(&w, p->last_error);
    na_json_write(&w, ",\"rules_warning\":");
    na_json_write_string(&w, p->rules_warning);
    na_json_write(&w, "}");
    return na_json_finish(&w);
}

static void reply_status(struct na_proxy* p, na_http_reply_t* res)
{
    na_web_json(res, 200, status_json(p));
}

void na_proxy_api_status(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, false)) return;
    if (app->proxy == NULL) { na_web_error(res, 500); return; }
    reply_status(app->proxy, res);
}

static const char* body_string(const na_json_t* body, const char* key)
{
    return body != NULL ? na_json_str(na_json_get(body, key)) : NULL;
}

static bool proxy_mutation_allowed(const na_web_t* app, na_http_reply_t* res)
{
    if (!app->proxy) { na_web_error(res, 500); return false; }
    if (app->shutdown_state != NA_SHUTDOWN_NONE || app->session_reinit_pending) {
        na_web_error_detail(res, 409, "正在执行退出清理或会话切换，请稍后重试");
        return false;
    }
    return true;
}

/* Snapshot the files before stopping a working core. Never overwrite an
 * existing file we could not read back for rollback. */
struct proxy_backup { const char* path; char* data; size_t len; bool written; };

static bool backup_input(struct proxy_backup* b)
{
    wchar_t* w = na_win32_wide(b->path);
    if (!w) return false;
    const DWORD attrs = GetFileAttributesW(w);
    const DWORD why = GetLastError();
    free(w);
    if (attrs == INVALID_FILE_ATTRIBUTES) return why == ERROR_FILE_NOT_FOUND;
    return !(attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) &&
           na_pf_file_read(b->path, PROXY_SUB_LIMIT, &b->data, &b->len);
}

static bool rollback_input(const struct proxy_backup* b)
{
    if (!b->written) return true;
    return b->data ? na_pf_file_replace_private(b->path, b->data, b->len) : na_pf_file_delete(b->path);
}

/* A single private write-ahead image keeps the two provider files consistent
 * across power loss. The generation in proxy.json is the commit record. No
 * filenames from disk are ever used as restore destinations. */
#define JOURNAL_MAGIC UINT32_C(0x3158504e)
#define JOURNAL_ABSENT UINT32_MAX

static bool journal_begin(struct na_proxy* p, uint32_t generation,
                          const struct proxy_backup* sub, const struct proxy_backup* nodes)
{
    const uint32_t fields[4] = {
        JOURNAL_MAGIC, generation,
        sub->data ? (uint32_t)sub->len : JOURNAL_ABSENT,
        nodes->data ? (uint32_t)nodes->len : JOURNAL_ABSENT
    };
    const size_t len = sizeof fields + sub->len + nodes->len;
    char* raw = malloc(len);
    if (!raw) return false;
    memcpy(raw, fields, sizeof fields);
    if (sub->len) memcpy(raw + sizeof fields, sub->data, sub->len);
    if (nodes->len) memcpy(raw + sizeof fields + sub->len, nodes->data, nodes->len);
    const bool saved = na_pf_file_replace_private(p->journal_path, raw, len);
    free(raw);
    return saved;
}

static bool journal_end(struct na_proxy* p)
{
    p->recovery_pending = !na_pf_file_delete(p->journal_path);
    return !p->recovery_pending;
}

static bool recover_provider(struct na_proxy* p)
{
    p->recovery_pending = true;
    wchar_t* w = na_win32_wide(p->journal_path);
    if (!w) return false;
    const DWORD attrs = GetFileAttributesW(w);
    const DWORD rc = GetLastError();
    free(w);
    if (attrs == INVALID_FILE_ATTRIBUTES) {
        p->recovery_pending = rc != ERROR_FILE_NOT_FOUND && rc != ERROR_PATH_NOT_FOUND;
        return !p->recovery_pending;
    }
    if (attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) return false;
    char* raw = NULL;
    size_t len = 0;
    uint32_t fields[4];
    if (!na_pf_file_read(p->journal_path, sizeof fields + 2 * PROXY_SUB_LIMIT, &raw, &len)) return false;
    bool ok = false;
    if (len < sizeof fields) goto done;
    memcpy(fields, raw, sizeof fields);
    if (fields[0] != JOURNAL_MAGIC || !fields[1]) goto done;
    const size_t slen = fields[2] == JOURNAL_ABSENT ? 0 : fields[2];
    const size_t nlen = fields[3] == JOURNAL_ABSENT ? 0 : fields[3];
    if (slen > PROXY_SUB_LIMIT || nlen > PROXY_SUB_LIMIT || len != sizeof fields + slen + nlen) goto done;
    if (p->provider_generation != fields[1]) {
        struct proxy_backup sub = {
            p->sub_path, fields[2] == JOURNAL_ABSENT ? NULL : raw + sizeof fields, slen, true
        };
        struct proxy_backup nodes = {
            p->nodes_path, fields[3] == JOURNAL_ABSENT ? NULL : raw + sizeof fields + slen, nlen, true
        };
        if (!rollback_input(&nodes) || !rollback_input(&sub)) goto done;
    }
    ok = journal_end(p);
done:
    free(raw);
    return ok;
}

/* For a local import only the provider changes. Subscription metadata, files
 * and update time are published together, after validation and successful start. */
static bool commit_provider(struct na_proxy* p, const char* text, const char* url,
                            const char* userinfo, const char* import_name, char* err, size_t cap)
{
    int count = 0;
    char* nodes = extract_proxies_block(text, &count);
    if (!nodes || strlen(nodes) > PROXY_SUB_LIMIT) {
        free(nodes);
        snprintf(err, cap, "Clash 节点列表缺失或过大");
        return false;
    }
    struct proxy_backup sub = {.path = p->sub_path}, provider = {.path = p->nodes_path};
    struct na_proxy* candidate = malloc(sizeof *candidate);
    const bool restart = p->running && p->network_proxy;
    bool ok = false;
    if (!candidate) { snprintf(err, cap, "内存不足"); goto done; }
    if (!recover_provider(p)) { snprintf(err, cap, "未能完成上次订阅恢复"); goto done; }
    *candidate = *p;
    if (++candidate->provider_generation == 0) candidate->provider_generation = 1;
    if (!mihomo_dll_loaded() && !p->mihomo_path[0]) (void)detect_mihomo(p);
    if (!mihomo_dll_loaded() && p->mihomo_path[0] &&
        !ensure_mihomo_dll(p->mihomo_path, err, cap)) goto done;
    if (!mihomo_dll_loaded() || !g_mihomo.validate_provider) {
        snprintf(err, cap, "节点校验器不可用，请安装配套版本的 mihomo.dll");
        goto done;
    }
    if (g_mihomo.validate_provider(nodes) != 0) {
        snprintf(err, cap, "Clash 节点配置无效，请检查 YAML 格式、节点名称和类型");
        goto done;
    }
    if (url) {
        abuf rules = {0};
        const bool valid = emit_rules(&rules, NULL, text, "DIRECT", "proxy-select", NULL, err, cap);
        free(rules.data);
        if (!valid) {
            if (!*err) snprintf(err, cap, "订阅分流规则无法解析");
            goto done;
        }
        set_text(candidate->sub_url, sizeof candidate->sub_url, url);
        candidate->upload = candidate->download = candidate->total = 0;
        candidate->expire = 0;
        if (userinfo) parse_userinfo(userinfo, candidate);
    }
    if (!backup_input(&sub) || !backup_input(&provider)) {
        snprintf(err, cap, "无法备份旧订阅和节点，未更新");
        goto done;
    }
    set_text(candidate->import_name, sizeof candidate->import_name, import_name);
    candidate->node_count = count;
    set_updated_now(candidate);
    if (restart) {
        char* preview = build_config(candidate, p->routes.yaml != NULL, url ? text : sub.data, err, cap);
        if (!preview) goto done;
        free(preview);
    }
    if (!journal_begin(p, candidate->provider_generation, &sub, &provider)) {
        snprintf(err, cap, "无法创建订阅恢复文件，未更新");
        goto done;
    }
    if (restart && !proxy_stop_for_restart(p, err, cap)) {
        (void)journal_end(p);
        goto done;
    }
    if (url) sub.written = na_pf_file_replace_private(sub.path, text, strlen(text));
    if (!url || sub.written)
        provider.written = na_pf_file_replace_private(provider.path, nodes, strlen(nodes));
    if (!provider.written) {
        snprintf(err, cap, "无法写入订阅或节点文件");
        goto rollback;
    }
    if (restart && !proxy_start(p, err, cap)) goto rollback;
    /* Startup can now enter the no-routes wait and release WinINET ownership.
     * Do not write the preview's old recovery flag back over that change. */
    candidate->prev_saved = p->prev_saved;
    candidate->want_system_proxy = p->want_system_proxy;
    if (!settings_save(candidate)) {
        snprintf(err, cap, "代理配置保存失败");
        if (restart && !proxy_stop_for_restart(p, err, cap)) (void)restore_system_proxy(p);
        goto rollback;
    }
    set_text(p->sub_url, sizeof p->sub_url, candidate->sub_url);
    set_text(p->updated_at, sizeof p->updated_at, candidate->updated_at);
    set_text(p->import_name, sizeof p->import_name, candidate->import_name);
    p->node_count = count;
    p->upload = candidate->upload;
    p->download = candidate->download;
    p->total = candidate->total;
    p->expire = candidate->expire;
    p->provider_generation = candidate->provider_generation;
    if (!journal_end(p)) na_web_log(p->app, NA_LOG_WARN, "订阅已保存，待清理恢复文件");
    ok = true;
    goto done;

rollback: {
        const bool restored_nodes = rollback_input(&provider);
        const bool restored_rules = rollback_input(&sub);
        if (restored_nodes && restored_rules) (void)journal_end(p);
        else p->recovery_pending = true;
        if (!restored_nodes || !restored_rules) {
            snprintf(err, cap, "恢复旧订阅文件失败，已尝试还原系统代理，请重新导入");
            p->network_proxy = false;
            p->want_system_proxy = false;
            if (!p->link_aggregation) p->want_tun = false;
            (void)restore_system_proxy(p);
            (void)settings_save(p);
        } else if (restart && !p->running) {
            char retry[256] = {0};
            if (!start_or_restore(p, retry, sizeof retry)) {
                snprintf(err, cap, "新旧配置均未启动，已尝试恢复系统代理，请检查日志");
            }
        }
    }
done:
    free(provider.data);
    free(sub.data);
    free(candidate);
    free(nodes);
    return ok;
}

static void job_poll(struct na_proxy* p)
{
    struct proxy_job* job = p->job;
    if (!job) return;
    if (job_expired(job)) {
        job_detach(p, "代理操作超时");
        return;
    }
    if (WaitForSingleObject(job->thread, 0) != WAIT_OBJECT_0) return;
    if (job->error[0]) {
        set_text(p->job_error, sizeof p->job_error, job->error);
    } else if (job->url[0]) {
        if (!commit_provider(p, job->response.body, job->url, job->response.userinfo, NULL,
                             p->job_error, sizeof p->job_error))
            set_text(p->last_error, sizeof p->last_error, p->job_error);
    } else {
        if (job->strip_prefix) {
            p->job_result = na_proxy_remap_delay_keys(job->response.body, job->strip_prefix);
        } else {
            p->job_result = job->response.body;
            job->response.body = NULL;
        }
        if (!p->job_result || p->job_result[0] != '{') {
            free(p->job_result);
            p->job_result = NULL;
            set_text(p->job_error, sizeof p->job_error, "测速响应格式无效");
        }
    }
    job_detach(p, NULL);
}

void na_proxy_api_job(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    struct na_proxy* p = app->proxy;
    if (!p) { na_web_error(res, 500); return; }
    na_json_writer_t w = {0};
    na_json_write(&w, "{\"job_id\":%u,\"pending\":%s,\"error\":", p->job_id, jb(p->job != NULL));
    na_json_write_string(&w, p->job_error);
    na_json_write(&w, ",\"result\":%s}", p->job_result ? p->job_result : "{}");
    na_web_json(res, 200, na_json_finish(&w));
}

void na_proxy_api_job_cancel(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true)) return;
    struct na_proxy* p = app->proxy;
    na_json_t* body = na_web_parse_body(req);
    uint64_t id = 0;
    const bool valid = na_json_uint64(na_json_get(body, "job_id"), &id);
    na_json_free(body);
    if (!valid || !p || !p->job || id != p->job_id) {
        na_web_error_detail(res, 409, "代理操作不存在或已结束");
        return;
    }
    job_detach(p, "代理操作已取消");
    na_web_json(res, 200, _strdup("{}"));
}

void na_proxy_api_subscribe(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true) || !proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    na_json_t* body = na_web_parse_body(req);
    const char* url = body_string(body, "url");
    if (url == NULL || *url == '\0' || strlen(url) >= sizeof p->sub_url) {
        na_web_error_detail(res, 400, "订阅链接为空或过长");
    } else {
        job_start(p, url, NULL, NULL, res);
    }
    na_json_free(body);
}

void na_proxy_api_refresh(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true) || !proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    if (p->sub_url[0] == '\0') { na_web_error_detail(res, 400, "还没有订阅链接"); return; }
    job_start(p, p->sub_url, NULL, NULL, res);
}

void na_proxy_api_settings(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    na_json_t* body = na_web_parse_body(req);
    if (!na_json_is_object(body)) {
        na_json_free(body);
        na_web_error_detail(res, 400, "请求体必须是 JSON 对象");
        return;
    }
    const char* mode = body_string(body, "mode");
    if (mode != NULL && strcmp(mode, "rule") != 0 && strcmp(mode, "global") != 0 && strcmp(mode, "direct") != 0) {
        na_json_free(body);
        na_web_error_detail(res, 400, "mode 只能是 rule / global / direct");
        return;
    }
    const na_json_t* la_node = na_json_get(body, "link_aggregation");
    const na_json_t* np_node = na_json_get(body, "network_proxy");
    const na_json_t* pin_node = na_json_get(body, "pin_proxy");
    const na_json_t* domain_node = na_json_get(body, "cn_domain");
    const na_json_t* ip_node = na_json_get(body, "cn_ip");
    const na_json_t* aggregate_node = na_json_get(body, "cn_aggregate");
    const na_json_t* windows_node = na_json_get(body, "windows_direct");
    const na_json_t* updates_node = na_json_get(body, "windows_update_aggregate");
    const na_json_t* bp_node = na_json_get(body, "bypass_processes");
    if ((la_node && !na_json_is_bool(la_node)) || (np_node && !na_json_is_bool(np_node)) ||
        (pin_node && !na_json_is_bool(pin_node))) {
        na_json_free(body);
        na_web_error_detail(res, 400, "link_aggregation / network_proxy / pin_proxy 必须是布尔值");
        return;
    }
    if ((domain_node && !na_json_is_bool(domain_node)) || (ip_node && !na_json_is_bool(ip_node)) ||
        (aggregate_node && !na_json_is_bool(aggregate_node))) {
        na_json_free(body);
        na_web_error_detail(res, 400, "cn_domain / cn_ip / cn_aggregate 必须是布尔值");
        return;
    }
    if ((windows_node && !na_json_is_bool(windows_node)) || (updates_node && !na_json_is_bool(updates_node))) {
        na_json_free(body);
        na_web_error_detail(res, 400, "windows_direct / windows_update_aggregate 必须是布尔值");
        return;
    }
    struct bypass_list new_bypass = p->bypass;
    bool has_bypass = false;
    if (bp_node != NULL) {
        char bp_err[200] = {0};
        if (!parse_bypass_array(app, bp_node, true, &new_bypass, bp_err, sizeof bp_err)) {
            na_json_free(body);
            na_web_error_detail(res, 400, bp_err[0] != '\0' ? bp_err : "bypass_processes 无效");
            return;
        }
        has_bypass = true;
    }
    char new_mode[16];
    new_mode[0] = '\0';
    if (mode != NULL) set_text(new_mode, sizeof new_mode, mode);
    const bool new_la = la_node != NULL ? na_json_bool(la_node, false) : p->link_aggregation;
    const bool new_np = np_node != NULL ? na_json_bool(np_node, false) : p->network_proxy;
    const bool new_pin = pin_node ? na_json_bool(pin_node, false) : p->pin_proxy;
    const struct routing_settings old_rules = p->routing, new_rules = read_routing_settings(body, old_rules);
    na_json_free(body);

    char old_mode[16];
    set_text(old_mode, sizeof old_mode, p->mode);
    const bool old_la = p->link_aggregation, old_np = p->network_proxy, old_pin = p->pin_proxy;
    const bool old_system = p->want_system_proxy, old_tun = p->want_tun;
    const struct bypass_list old_bypass = p->bypass;

    const bool retry_close = !new_la && !new_np && (p->stop_unconfirmed || p->prev_saved);
    const bool pin_changed = new_pin != old_pin;
    const bool rules_changed = new_rules.cn_domain != old_rules.cn_domain || new_rules.cn_ip != old_rules.cn_ip ||
                               new_rules.cn_aggregate != old_rules.cn_aggregate ||
                               new_rules.windows_direct != old_rules.windows_direct;
    const bool updates_changed = new_rules.windows_update_aggregate != old_rules.windows_update_aggregate;
    const bool flags_changed = new_la != old_la || new_np != old_np || retry_close || (pin_changed && new_np) ||
                               (rules_changed && (new_np || new_la)) ||
                               (updates_changed && new_la && new_rules.windows_direct);
    const bool mode_changed = new_mode[0] != '\0' && strcmp(new_mode, p->mode) != 0;
    if (mode_changed && p->running && !p->api_ready) {
        na_web_error_detail(res, 409, "代理内核尚未就绪，请稍后切换模式");
        return;
    }
    const bool bypass_changed = has_bypass &&
        (!bypass_list_equal(&new_bypass, &old_bypass) || !bypass_disk_matches(p, &new_bypass));

    /* 若包含 bypass_processes：在重启 mihomo 之前先原子落盘；失败则回滚内存并返回 500，
     * 避免出现“新内存/新内核 + 旧文件”不一致。 */
    bool prev_bp_existed = false;
    char* prev_bp_raw = NULL;
    size_t prev_bp_len = 0;
    bool wrote_bypass = false;
    if (has_bypass) {
        prev_bp_existed = file_exists(p->bypass_path);
        if (prev_bp_existed) {
            (void)na_pf_file_read(p->bypass_path, PROXY_BYPASS_LIMIT, &prev_bp_raw, &prev_bp_len);
        }
        p->bypass = new_bypass;
        if (!bypass_save_ex(p, &wrote_bypass)) {
            p->bypass = old_bypass;
            free(prev_bp_raw);
            na_web_error_detail(res, 500, "无法保存直连进程名单 bypass_processes.txt");
            return;
        }
    }

    /* Persist routing changes before touching a live core. A failed save must
     * not start unpinned checks or briefly change where connections go. */
    char err[256] = {0};
    unsigned error_status = 0;
    bool restore_disk = false;
    bool restart_failed = false;
    if (new_mode[0] != '\0') set_text(p->mode, sizeof p->mode, new_mode);
    p->link_aggregation = new_la;
    p->network_proxy = new_np;
    p->pin_proxy = new_pin;
    p->routing = new_rules;
    if (flags_changed && !proxy_core_needed(p)) {
        p->want_system_proxy = false;
        p->want_tun = false;
    }
    if (pin_changed || rules_changed || updates_changed) {
        if (!settings_save(p)) {
            p->want_system_proxy = old_system;
            p->want_tun = old_tun;
            error_status = 500;
            snprintf(err, sizeof err, "代理设置未保存到磁盘，已保留原设置");
            goto rollback_settings;
        }
        restore_disk = true;
    }
    if (flags_changed && !proxy_core_needed(p)) {
        if (p->waiting_for_links || p->waiting_for_primary) p->last_error[0] = '\0';
        p->waiting_for_links = p->waiting_for_primary = false;
        const bool restored = restore_system_proxy(p);
        if (restored) p->pause_pending = false;
        if (!proxy_terminate(p) || !restored) {
            /* Never re-enable the core to roll back an incomplete shutdown. */
            p->pin_proxy = old_pin;
            p->routing = old_rules;
            free(prev_bp_raw);
            (void)settings_save(p);
            na_web_error_detail(res, 500, "关闭代理未完成，请查看日志并重试");
            return;
        }
        na_web_log(app, NA_LOG_INFO, "链路聚合/网络代理已全部关闭，内核已停止");
    } else if (flags_changed || (bypass_changed && p->running && p->network_proxy)) {
        if ((p->running && !proxy_stop_for_restart(p, err, sizeof err)) || !proxy_start(p, err, sizeof err)) {
            error_status = 400;
            restart_failed = true;
            restore_disk = flags_changed || mode_changed;
            goto rollback_settings;
        }
    } else if (mode_changed && p->api_ready && !change_mode(p, p->mode)) {
        error_status = 502;
        snprintf(err, sizeof err, "代理内核拒绝切换模式");
        goto rollback_settings;
    }
    free(prev_bp_raw);
    if (!restore_disk && (flags_changed || mode_changed) && !settings_save(p)) {
        snprintf(p->last_error, sizeof p->last_error,
                 "设置未保存到磁盘，当前内核%s，链路聚合%s，网络代理%s，生效模式 %s",
                 p->running ? "运行中" : "已停止", p->link_aggregation ? "开" : "关",
                 p->network_proxy ? "开" : "关", p->api_ready ? p->mode : "待确认");
        na_web_error_detail(res, 500, p->last_error);
        return;
    }
    reply_status(p, res);
    return;

rollback_settings:
    p->link_aggregation = old_la;
    p->network_proxy = old_np;
    p->pin_proxy = old_pin;
    p->routing = old_rules;
    set_text(p->mode, sizeof p->mode, old_mode);
    p->bypass = old_bypass;
    if (wrote_bypass && prev_bp_raw) (void)na_pf_file_replace(p->bypass_path, prev_bp_raw, prev_bp_len);
    else if (wrote_bypass && !prev_bp_existed) (void)na_pf_file_delete(p->bypass_path);
    free(prev_bp_raw);
    if (restore_disk && !settings_save(p)) {
        snprintf(err, sizeof err, "代理配置更新失败，原设置未能写回磁盘");
        error_status = 500;
    }
    set_text(p->last_error, sizeof p->last_error, err);
    if (restart_failed && proxy_core_needed(p) && !p->running) {
        char retry[256] = {0};
        (void)start_or_restore(p, retry, sizeof retry);
    }
    na_web_error_detail(res, error_status, err);
}

static bool read_enabled(const na_http_request_in_t* req, na_http_reply_t* res, bool* enabled, long* rebind)
{
    na_json_t* body = na_web_parse_body(req);
    const na_json_t* field = na_json_get(body, "enabled");
    bool valid = na_json_is_object(body) && na_json_is_bool(field);
    if (valid) *enabled = na_json_bool(field, false);
    else na_web_error_detail(res, 400, "必须提供布尔类型的 enabled");
    const na_json_t* generation = rebind ? na_json_get(body, "rebind") : NULL;
    if (valid && generation && (!*enabled || !na_json_int(generation, rebind) || *rebind <= 0)) {
        valid = false;
        na_web_error_detail(res, 400, "重绑通知必须提供 enabled=true 和正整数 rebind");
    }
    na_json_free(body);
    return valid;
}

void na_proxy_api_system_proxy(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    bool enabled;
    if (!read_enabled(req, res, &enabled, NULL)) return;
    if (enabled) {
        if (!p->api_ready) { na_web_error_detail(res, 400, "请先开启「链路聚合」或「网络代理」再开启系统代理"); return; }
        if (!system_proxy_enable(p)) { na_web_error_detail(res, 500, "写入系统代理设置失败"); return; }
        p->want_system_proxy = true;
    } else {
        p->want_system_proxy = false;
        if (!restore_system_proxy(p)) {
            na_web_error_detail(res, 500, "系统代理恢复未完成，已保留备份");
            return;
        }
    }
    if (!settings_save(p)) {
        p->want_system_proxy = false;
        (void)restore_system_proxy(p);
        na_web_error_detail(res, 500, "系统代理设置保存失败");
        return;
    }
    reply_status(p, res);
}

void na_proxy_api_tun(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    bool enabled;
    long rebind = 0;
    if (!read_enabled(req, res, &enabled, &rebind)) return;
    if (rebind) {
        /* A late driver-install notification must neither enable TUN nor
         * restart a newer core that has already recovered independently. */
        if (p->want_tun && p->running && p->tun.generation == (unsigned)rebind && !p->tun.rebind) {
            p->tun.rebind = true;
            p->tun.faults = 0;
            tun_state_changed(p, TUN_DEGRADED);
        }
        reply_status(p, res);
        return;
    }
    if (enabled && (!p->api_ready || !p->running || !proxy_core_needed(p))) {
        na_web_error_detail(res, 409, "请先启动链路聚合或网络代理，等待内核就绪");
        return;
    }
    if (enabled && !is_elevated()) {
        na_web_error_detail(res, 400, "TUN 模式需要以管理员身份运行 ESNetauth_Pro.exe");
        return;
    }
    const bool was = p->want_tun;
    if (enabled == was) { reply_status(p, res); return; }
    p->want_tun = enabled;
    if (!settings_save(p)) {
        p->want_tun = was;
        na_web_error_detail(res, 500, "TUN 设置保存失败");
        return;
    }
    if (p->running) {
        char err[256] = {0};
        if (!proxy_stop_for_restart(p, err, sizeof err) || !proxy_start(p, err, sizeof err)) {
            p->want_tun = was;
            settings_save(p);
            if (proxy_core_needed(p) && !p->running) {
                char err2[256] = {0};
                (void)start_or_restore(p, err2, sizeof err2);
            }
            na_web_error_detail(res, 500, err);
            return;
        }
    }
    reply_status(p, res);
}

static bool node_api_ready(const struct na_proxy* p, na_http_reply_t* res)
{
    if (!p) { na_web_error(res, 500); return false; }
    if (proxy_pinned(p) && (p->waiting_for_primary || (p->app->links && primary_changed(p)))) {
        na_web_error_detail(res, 409, "主网卡不可用或已切换，网络代理节点暂不可用");
        return false;
    }
    if (!p->api_ready) { na_web_error_detail(res, 409, "代理未运行"); return false; }
    return true;
}

void na_proxy_api_connections(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    /* This view belongs to the authenticated desktop host only. */
    if (!app->api_token || !app->api_token[0]) { na_web_error(res, 403); return; }
    if (!app->proxy || !app->proxy->api_ready) {
        na_web_error_detail(res, 409, "代理内核未运行或尚未就绪");
        return;
    }
    if (!g_mihomo.connections) {
        na_web_error_detail(res, 503, "当前内核不支持实时连接，请使用同版本组件");
        return;
    }
    int cap = 128 * 1024;
    for (int i=0; i<3; ++i) {
        char* json = malloc((size_t)cap);
        if (!json) { na_web_error(res, 500); return; }
        const int len = g_mihomo.connections(json, cap);
        if (len > 0 && len < cap && json[len] == 0 && json[0] == '{') {
            na_web_json(res, 200, json);
            return;
        }
        free(json);
        if (len < cap || len > 8 * 1024 * 1024) break;
        /* Allow growth between snapshots. Never return partial JSON. */
        cap = len < 4 * 1024 * 1024 ? len * 2 : 8 * 1024 * 1024 + 1;
    }
    na_web_error_detail(res, 503, "暂时无法读取完整的连接列表，请稍后刷新");
}

void na_proxy_api_nodes(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, false)) return;
    struct na_proxy* p = app->proxy;
    if (!node_api_ready(p, res)) return;
    hresp a, b;
    if (!api_request(p, L"GET", L"/proxies", NULL, 0, &a) || a.status != 200) {
        hresp_free(&a);
        na_web_error_detail(res, 502, "读取 mihomo 节点失败");
        return;
    }
    if (!api_request(p, L"GET", L"/providers/proxies", NULL, 0, &b) || b.status != 200) {
        hresp_free(&a);
        hresp_free(&b);
        na_web_error_detail(res, 502, "读取 mihomo provider 失败");
        return;
    }
    abuf out = {0};
    abuf_adds(&out, "{\"main_nic\":\"");
    abuf_adds(&out, na_web_nic_name(app->main_nic));
    abuf_adds(&out, "\",\"mihomo\":");
    abuf_add(&out, a.body, a.len);
    abuf_adds(&out, ",\"providers\":");
    abuf_add(&out, b.body, b.len);
    abuf_adds(&out, "}");
    hresp_free(&a);
    hresp_free(&b);
    if (out.failed) { free(out.data); na_web_error(res, 500); return; }
    na_web_json(res, 200, out.data);
}

static void url_encode_path(abuf* out, const char* text)
{
    static const char hex[] = "0123456789ABCDEF";
    for (const unsigned char* s = (const unsigned char*)text; *s != '\0'; ++s) {
        if ((*s >= 'a' && *s <= 'z') || (*s >= 'A' && *s <= 'Z') || (*s >= '0' && *s <= '9') ||
            *s == '-' || *s == '_' || *s == '.' || *s == '~') abuf_add(out, (const char*)s, 1);
        else {
            char e[3] = {'%', hex[*s >> 4], hex[*s & 15]};
            abuf_add(out, e, 3);
        }
    }
}

void na_proxy_api_select(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    if (!node_api_ready(p, res)) return;
    na_json_t* body = na_web_parse_body(req);
    const char* group = body_string(body, "group");
    const char* name = body_string(body, "name");
    if (group == NULL || name == NULL || group[0] == '\0' || name[0] == '\0') {
        na_json_free(body);
        na_web_error_detail(res, 400, "缺少 group 或 name");
        return;
    }
    na_json_writer_t w = {0};
    na_json_write(&w, "{\"name\":");
    na_json_write_string(&w, name);
    na_json_write(&w, "}");
    char* payload = na_json_finish(&w);
    abuf path = {0};
    abuf_adds(&path, "/proxies/");
    url_encode_path(&path, group);
    na_json_free(body);
    if (payload == NULL || path.failed) {
        free(payload); free(path.data);
        na_web_error(res, 500);
        return;
    }
    wchar_t* wp = na_win32_wide(path.data);
    hresp r;
    bool ok = false;
    if (wp != NULL) ok = api_request(p, L"PUT", wp, payload, strlen(payload), &r);
    if (ok && (r.status == 200 || r.status == 204)) {
        hresp_free(&r);
        free(wp); free(payload); free(path.data);
        reply_status(p, res);
        return;
    }
    const unsigned long st = ok ? (unsigned long)r.status : 0UL;
    if (ok) hresp_free(&r);
    free(wp); free(payload); free(path.data);
    char msg[128];
    snprintf(msg, sizeof msg, "切换节点失败（HTTP %lu）", st);
    na_web_error_detail(res, 502, msg);
}

static const char* skip_ws(const char* p)
{
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') ++p;
    return p;
}

static bool scan_json_string(const char** pp)
{
    const char* p = *pp;
    if (*p != '"') return false;
    ++p;
    while (*p != '\0') {
        const unsigned char c = (unsigned char)*p;
        if (c == '"') { *pp = p + 1; return true; }
        if (c < 0x20) return false;
        if (c == '\\') {
            ++p;
            if (*p == '\0') return false;
        }
        ++p;
    }
    return false;
}

static bool scan_json_value(const char** pp, int depth)
{
    if (depth > 32) return false;
    const char* p = skip_ws(*pp);
    if (*p == '"') {
        if (!scan_json_string(&p)) return false;
        *pp = p;
        return true;
    }
    if (*p == '-' || (*p >= '0' && *p <= '9')) {
        if (*p == '-') ++p;
        if (*p == '0') {
            ++p;
        } else if (*p >= '1' && *p <= '9') {
            while (*p >= '0' && *p <= '9') ++p;
        } else {
            return false;
        }
        if (*p == '.') {
            ++p;
            if (!(*p >= '0' && *p <= '9')) return false;
            while (*p >= '0' && *p <= '9') ++p;
        }
        if (*p == 'e' || *p == 'E') {
            ++p;
            if (*p == '+' || *p == '-') ++p;
            if (!(*p >= '0' && *p <= '9')) return false;
            while (*p >= '0' && *p <= '9') ++p;
        }
        *pp = p;
        return true;
    }
    if (strncmp(p, "true", 4) == 0) { *pp = p + 4; return true; }
    if (strncmp(p, "false", 5) == 0) { *pp = p + 5; return true; }
    if (strncmp(p, "null", 4) == 0) { *pp = p + 4; return true; }
    if (*p == '[') {
        p = skip_ws(p + 1);
        if (*p == ']') { *pp = p + 1; return true; }
        for (;;) {
            if (!scan_json_value(&p, depth + 1)) return false;
            p = skip_ws(p);
            if (*p == ',') { p = skip_ws(p + 1); continue; }
            if (*p == ']') { *pp = p + 1; return true; }
            return false;
        }
    }
    if (*p == '{') {
        p = skip_ws(p + 1);
        if (*p == '}') { *pp = p + 1; return true; }
        for (;;) {
            if (!scan_json_string(&p)) return false;
            p = skip_ws(p);
            if (*p != ':') return false;
            p = skip_ws(p + 1);
            if (!scan_json_value(&p, depth + 1)) return false;
            p = skip_ws(p);
            if (*p == ',') { p = skip_ws(p + 1); continue; }
            if (*p == '}') { *pp = p + 1; return true; }
            return false;
        }
    }
    return false;
}

char* na_proxy_remap_delay_keys(const char* raw_json, const char* prefix)
{
    if (raw_json == NULL || prefix == NULL || prefix[0] == '\0') return NULL;
    const size_t plen = strlen(prefix);
    const char* p = skip_ws(raw_json);
    if (*p != '{') return NULL;
    p = skip_ws(p + 1);

    abuf out = {0};
    abuf_add(&out, "{", 1);
    if (*p == '}') {
        p = skip_ws(p + 1);
        if (*p != '\0') { free(out.data); return NULL; }
        abuf_add(&out, "}", 1);
        if (out.failed) { free(out.data); return NULL; }
        return out.data;
    }

    bool comma = false;
    for (;;) {
        const char* key_q = p;
        if (!scan_json_string(&p)) { free(out.data); return NULL; }
        const char* key_start = key_q + 1;
        const size_t key_len = (size_t)((p - 1) - key_start);

        p = skip_ws(p);
        if (*p != ':') { free(out.data); return NULL; }
        p = skip_ws(p + 1);

        const char* val_start = p;
        if (!scan_json_value(&p, 0)) { free(out.data); return NULL; }
        const size_t val_len = (size_t)(p - val_start);

        if (comma) abuf_add(&out, ",", 1);
        abuf_add(&out, "\"", 1);
        if (key_len >= plen && memcmp(key_start, prefix, plen) == 0) {
            abuf_add(&out, key_start + plen, key_len - plen);
        } else {
            abuf_add(&out, key_start, key_len);
        }
        abuf_add(&out, "\":", 2);
        abuf_add(&out, val_start, val_len);
        if (out.failed) { free(out.data); return NULL; }
        comma = true;

        p = skip_ws(p);
        if (*p == ',') {
            p = skip_ws(p + 1);
            continue;
        }
        if (*p == '}') {
            p = skip_ws(p + 1);
            if (*p != '\0') { free(out.data); return NULL; }
            abuf_add(&out, "}", 1);
            if (out.failed) { free(out.data); return NULL; }
            return out.data;
        }
        free(out.data);
        return NULL;
    }
}

void na_proxy_api_delay(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    if (!node_api_ready(p, res)) return;
    na_json_t* body = na_web_parse_body(req);
    const char* group = body_string(body, "group");
    char gcopy[64];
    const bool main_group = !group || !*group || !strcmp(group, "proxy-auto") || !strcmp(group, "main");
    if (proxy_pinned(p)) {
        if (!main_group) {
            na_json_free(body);
            na_web_error_detail(res, 400, "已固定主网卡，请使用主卡测速");
            return;
        }
        set_text(gcopy, sizeof gcopy, "proxy-auto");
    } else if (main_group) {
        /* Exercise the same provider and actual dialer policy as auto-selection.
         * Explicit legacy delay-eth / delay-wifi requests remain supported. */
        set_text(gcopy, sizeof gcopy, "proxy-auto");
    } else {
        set_text(gcopy, sizeof gcopy, group);
    }
    na_json_free(body);

    const char* strip_prefix = NULL;
    if (strcmp(gcopy, "delay-eth") == 0) strip_prefix = "[E] ";
    else if (strcmp(gcopy, "delay-wifi") == 0) strip_prefix = "[W] ";

    abuf path = {0};
    abuf_adds(&path, "/group/");
    url_encode_path(&path, gcopy);
    abuf_adds(&path, "/delay?url=");
    url_encode_path(&path, PROXY_DELAY_URL);
    abuf_adds(&path, (!strcmp(gcopy, "proxy-auto") || strip_prefix) ? "&expected=204&timeout=180000" : "&timeout=5000");
    if (path.failed) { free(path.data); na_web_error(res, 500); return; }
    wchar_t* wp = na_win32_wide(path.data);
    free(path.data);
    if (!wp) { na_web_error(res, 500); return; }
    job_start(p, NULL, wp, strip_prefix, res);
}

void na_proxy_api_import(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    na_json_t* body = na_web_parse_body(req);
    if (!na_json_is_object(body)) {
        na_json_free(body);
        na_web_error_detail(res, 400, "请求体必须是 JSON 对象");
        return;
    }
    const char* text = body_string(body, "text");
    const char* name = body_string(body, "name");
    if (text == NULL || text[0] == '\0') {
        na_json_free(body);
        na_web_error_detail(res, 400, "缺少配置文件内容 text");
        return;
    }
    if (strlen(text) > PROXY_SUB_LIMIT) {
        na_json_free(body);
        na_web_error_detail(res, 400, "配置文件过大");
        return;
    }
    if (p->job) {
        na_json_free(body);
        na_web_error_detail(res, 409, "已有代理操作正在执行");
        return;
    }
    char nm[260];
    if (name != NULL && name[0] != '\0') {
        const char* p1 = strrchr(name, '\\');
        const char* p2 = strrchr(name, '/');
        const char* base = NULL;
        if (p1 != NULL) base = p1 + 1;
        if (p2 != NULL && (p1 == NULL || p2 > p1)) base = p2 + 1;
        if (base == NULL) base = name;
        if (base[0] == '\0') base = "imported.yaml";
        set_text(nm, sizeof nm, base);
    } else {
        set_text(nm, sizeof nm, "imported.yaml");
    }
    char err[320] = {0};
    const bool imported = commit_provider(p, text, NULL, NULL, nm, err, sizeof err);
    na_json_free(body);
    if (!imported) { na_web_error_detail(res, 400, err); return; }
    reply_status(p, res);
}
