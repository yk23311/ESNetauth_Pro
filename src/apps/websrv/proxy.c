#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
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
#define PROXY_CONFIG_FILE "proxy-mihomo.yaml"
#define PROXY_LOG_FILE "proxy-mihomo.log"
#define PROXY_SUB_LIMIT (4u * 1024u * 1024u)
#define PROXY_BYPASS_LIMIT (256u * 1024u)
#define PROXY_RULES_LIMIT (1024u * 1024u)
#define PROXY_RULES_LINE_MAX 1024u
#define PROXY_RULES_MAX 4096u
#define PROXY_SUB_UA "clash-verge/v2.2.3"
#define PROXY_DELAY_URL "http://www.gstatic.com/generate_204"
#define PROXY_HEALTH_URL "https://www.gstatic.com/generate_204"
#define PROXY_BYPASS_MAX 64u
#define PROXY_BYPASS_ITEM_LEN 128u
#define PROXY_BYPASS_ITEM_CAP (PROXY_BYPASS_ITEM_LEN + 1u)

struct bypass_list {
    char items[PROXY_BYPASS_MAX][PROXY_BYPASS_ITEM_CAP];
    size_t count;
};

struct na_proxy {
    na_web_t* app;
    char dir[1024];
    char settings_path[1100];
    char bypass_path[1100];
    char rules_path[1100];
    char sub_path[1100];
    char nodes_path[1100];
    char yaml_path[1100];
    char log_path[1100];
    char mihomo_path[1100];
    char secret[80];

    char sub_url[2048];
    char mode[16];
    bool want_system_proxy;
    bool want_tun;
    bool link_aggregation; /* 链路聚合：直连/节点流量分摊到 eth+wifi */
    bool network_proxy;    /* 网络代理：使用订阅节点 */
    struct bypass_list bypass;
    char updated_at[40];
    unsigned long long upload, download, total;
    long long expire;
    int node_count;
    char import_name[260]; /* 非空 = 节点来自导入的 Clash 配置 */
    char last_error[300];
    char rules_warning[300];

    bool prev_saved;
    unsigned long prev_enable;
    char prev_server[512];
    char prev_override[512];

    DWORD pid;
    bool running;
    bool api_ready;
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
    mihomo_start_fn start;
    mihomo_stop_fn stop;
    mihomo_is_running_fn is_running;
    mihomo_copy_last_error_fn copy_last_error;
    mihomo_last_error_fn last_error;
    mihomo_version_fn version;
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
    g_mihomo.start = p_start.fn;
    g_mihomo.stop = p_stop.fn;
    g_mihomo.is_running = p_running.fn;
    g_mihomo.copy_last_error = p_copy_err.fn;
    g_mihomo.last_error = p_last_err.fn;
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

typedef struct { char* data; size_t len, cap; bool failed; } abuf;

static void abuf_add(abuf* b, const char* s, size_t n)
{
    if (b->failed) return;
    if (b->len + n + 1 > b->cap) {
        size_t cap = b->cap ? b->cap : 256;
        while (cap < b->len + n + 1) cap *= 2;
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
                           " 自动恢复失败（本机/私网/TUN 100.64.0.0/10 流量可能失去 DIRECT 直连保护）");
            }
            set_text(p->rules_warning, sizeof p->rules_warning,
                     PROXY_RULES_FILE " 缺失且自动恢复失败（本机/私网/TUN 100.64.0.0/10 可能无 DIRECT 保护）");
            return false;
        }
        if (p->app != NULL) {
            na_web_log(p->app, NA_LOG_WARN,
                       "警告：" PROXY_RULES_FILE " 缺失，且无法读取默认模板 " PROXY_RULES_DEFAULT_FILE
                       "（本机/私网/TUN 100.64.0.0/10 流量可能失去 DIRECT 直连保护）");
        }
        set_text(p->rules_warning, sizeof p->rules_warning,
                 PROXY_RULES_FILE " 缺失且无法读取 " PROXY_RULES_DEFAULT_FILE
                 "（本机/私网/TUN 100.64.0.0/10 可能无 DIRECT 保护）");
        return false;
    }

    if (p->app != NULL) {
        na_web_log(p->app, NA_LOG_WARN,
                   "警告：未找到 " PROXY_RULES_FILE " 与默认模板 " PROXY_RULES_DEFAULT_FILE
                   "！本机/局域网/TUN (100.64.0.0/10) 流量将失去 DIRECT 直连保护，可能走代理或访问失败，"
                   "请放回 " PROXY_RULES_DEFAULT_FILE " 或编辑 " PROXY_RULES_FILE);
    }
    set_text(p->rules_warning, sizeof p->rules_warning,
             "未找到 " PROXY_RULES_FILE " 与 " PROXY_RULES_DEFAULT_FILE
             "（本机/私网/TUN 100.64.0.0/10 无 DIRECT 保护）");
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
    memset(&p->bypass, 0, sizeof(p->bypass));
}

static void settings_make_secret(struct na_proxy* p)
{
    unsigned char raw[16];
    if (!na_pf_random(raw, sizeof raw)) {
        for (size_t i = 0; i < sizeof raw; ++i) raw[i] = (unsigned char)(GetTickCount() >> (i % 16));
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
    na_json_write(&w, "{\n\"subscription_url\":");
    na_json_write_string(&w, p->sub_url);
    na_json_write(&w, ",\n\"mode\":");
    na_json_write_string(&w, p->mode);
    na_json_write(&w, ",\n\"system_proxy\":%s,\n\"tun\":%s,\n\"link_aggregation\":%s,\n\"network_proxy\":%s,\n\"enabled\":%s",
                  jb(p->want_system_proxy), jb(p->want_tun), jb(p->link_aggregation), jb(p->network_proxy),
                  jb(proxy_core_needed(p)));
    na_json_write(&w, ",\n\"updated_at\":");
    na_json_write_string(&w, p->updated_at);
    na_json_write(&w, ",\n\"upload\":%llu,\n\"download\":%llu,\n\"total\":%llu,\n\"expire\":%lld",
                  p->upload, p->download, p->total, p->expire);
    na_json_write(&w, ",\n\"node_count\":%d", p->node_count);
    na_json_write(&w, ",\n\"import_name\":");
    na_json_write_string(&w, p->import_name);
    na_json_write(&w, ",\n\"secret\":");
    na_json_write_string(&w, p->secret);
    na_json_write(&w, ",\n\"prev_saved\":%s,\n\"prev_enable\":%lu,\n\"prev_server\":", jb(p->prev_saved), p->prev_enable);
    na_json_write_string(&w, p->prev_server);
    na_json_write(&w, ",\n\"prev_override\":");
    na_json_write_string(&w, p->prev_override);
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
    const char* s = na_json_str(na_json_get(j, "subscription_url"));
    if (s != NULL) set_text(p->sub_url, sizeof p->sub_url, s);
    s = na_json_str(na_json_get(j, "mode"));
    if (s != NULL && (strcmp(s, "rule") == 0 || strcmp(s, "global") == 0 || strcmp(s, "direct") == 0))
        set_text(p->mode, sizeof p->mode, s);
    p->want_system_proxy = na_json_bool(na_json_get(j, "system_proxy"), false);
    p->want_tun = na_json_bool(na_json_get(j, "tun"), false);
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
    if (na_json_uint64(na_json_get(j, "upload"), &v)) p->upload = v;
    if (na_json_uint64(na_json_get(j, "download"), &v)) p->download = v;
    if (na_json_uint64(na_json_get(j, "total"), &v)) p->total = v;
    long lv = 0;
    if (na_json_int(na_json_get(j, "expire"), &lv)) p->expire = (long long)lv;
    if (na_json_int(na_json_get(j, "node_count"), &lv)) p->node_count = (int)lv;
    s = na_json_str(na_json_get(j, "import_name"));
    if (s != NULL) set_text(p->import_name, sizeof p->import_name, s);
    s = na_json_str(na_json_get(j, "secret"));
    if (s != NULL) set_text(p->secret, sizeof p->secret, s);
    p->prev_saved = na_json_bool(na_json_get(j, "prev_saved"), false);
    if (na_json_int(na_json_get(j, "prev_enable"), &lv)) p->prev_enable = (unsigned long)lv;
    s = na_json_str(na_json_get(j, "prev_server"));
    if (s != NULL) set_text(p->prev_server, sizeof p->prev_server, s);
    s = na_json_str(na_json_get(j, "prev_override"));
    if (s != NULL) set_text(p->prev_override, sizeof p->prev_override, s);
    na_json_free(j);
    free(raw);

    if (migrated_bypass) {
        /* 剥离 proxy.json 中旧 bypass_processes 字段，避免删除 txt 后旧名单复活。 */
        if (!settings_save(p)) {
            na_web_log(p->app, NA_LOG_WARN, "迁移直连进程名单后清理 proxy.json 旧字段失败");
        }
    } else if (!bypass_txt_exists && ensure_bypass_file(p)) {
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

static void hresp_free(hresp* r)
{
    free(r->body);
    memset(r, 0, sizeof *r);
}

static bool winhttp_call(const wchar_t* host, uint16_t port, bool tls, const wchar_t* method,
                         const wchar_t* path, const wchar_t* headers, const char* body, size_t body_len,
                         hresp* out, char* err, size_t errcap)
{
    memset(out, 0, sizeof *out);
    bool ok = false;
    HINTERNET ses = WinHttpOpen(L"ESNetauth_Pro/1.0", WINHTTP_ACCESS_TYPE_NO_PROXY,
                                WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (ses == NULL) { snprintf(err, errcap, "WinHttpOpen 失败 (%lu)", GetLastError()); return false; }
    (void)WinHttpSetTimeouts(ses, 4000, 6000, 6000, 20000);
    HINTERNET con = NULL, req = NULL;
    con = WinHttpConnect(ses, host, port, 0);
    if (con == NULL) { snprintf(err, errcap, "连接 %ls:%u 失败 (%lu)", host, (unsigned)port, GetLastError()); goto done; }
    req = WinHttpOpenRequest(con, method, path, NULL, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES,
                             tls ? WINHTTP_FLAG_SECURE : 0);
    if (req == NULL) { snprintf(err, errcap, "WinHttpOpenRequest 失败 (%lu)", GetLastError()); goto done; }
    if (headers != NULL) {
        (void)WinHttpAddRequestHeaders(req, headers, (DWORD)-1L, WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE);
    }
    if (!WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                            body != NULL ? (LPVOID)body : WINHTTP_NO_REQUEST_DATA, (DWORD)body_len, (DWORD)body_len, 0)) {
        snprintf(err, errcap, "发送请求失败 (%lu)", GetLastError());
        goto done;
    }
    if (!WinHttpReceiveResponse(req, NULL)) { snprintf(err, errcap, "接收响应失败 (%lu)", GetLastError()); goto done; }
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
    abuf b = {0};
    for (;;) {
        char chunk[16384];
        DWORD got = 0;
        if (!WinHttpReadData(req, chunk, sizeof chunk, &got)) break;
        if (got == 0) break;
        abuf_add(&b, chunk, got);
    }
    if (b.failed) { snprintf(err, errcap, "内存不足"); abuf_add(&b, "", 0); goto done; }
    if (b.data == NULL) abuf_add(&b, "", 0);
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

static bool api_request(struct na_proxy* p, const wchar_t* method, const wchar_t* path,
                        const char* body, size_t body_len, hresp* out)
{
    wchar_t* ws = na_win32_wide(p->secret);
    wchar_t hdr[200];
    swprintf(hdr, sizeof hdr / sizeof hdr[0], L"Authorization: Bearer %ls\r\nContent-Type: application/json\r\n",
             ws != NULL ? ws : L"");
    free(ws);
    char err[200] = {0};
    return winhttp_call(L"127.0.0.1", PROXY_API_PORT, false, method, path, hdr, body, body_len, out, err, sizeof err);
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

static bool subscription_fetch(struct na_proxy* p, char* err, size_t errcap)
{
    bool tls = false;
    wchar_t host[256], path[2048];
    uint16_t port = 443;
    if (!parse_sub_url(p->sub_url, &tls, host, sizeof host / sizeof host[0], &port, path,
                       sizeof path / sizeof path[0])) {
        snprintf(err, errcap, "订阅链接无效（需 http/https 地址）");
        return false;
    }
    hresp r;
    const wchar_t* hdr = L"User-Agent: " PROXY_SUB_UA L"\r\nAccept: */*\r\n";
    if (!winhttp_call(host, port, tls, L"GET", path, hdr, NULL, 0, &r, err, errcap)) return false;
    if (r.status != 200) {
        snprintf(err, errcap, "订阅请求返回 HTTP %lu", (unsigned long)r.status);
        hresp_free(&r);
        return false;
    }
    if (r.len < 64 || strstr(r.body, "proxies:") == NULL) {
        snprintf(err, errcap, "订阅返回的不是 Clash 配置（可能是 UA 不符或链接失效）");
        hresp_free(&r);
        return false;
    }
    int ncount = 0;
    char* nodes = extract_proxies_block(r.body, &ncount);
    if (nodes == NULL) {
        snprintf(err, errcap, "订阅缺少 proxies 节点列表");
        hresp_free(&r);
        return false;
    }
    const bool wrote = na_pf_file_replace_private(p->sub_path, r.body, r.len) &&
                       na_pf_file_replace_private(p->nodes_path, nodes, strlen(nodes));
    free(nodes);
    if (!wrote) {
        snprintf(err, errcap, "无法写入订阅/节点文件");
        hresp_free(&r);
        return false;
    }
    p->node_count = ncount;
    p->import_name[0] = '\0';
    if (r.userinfo[0] != '\0') parse_userinfo(r.userinfo, p);
    set_updated_now(p);
    settings_save(p);
    hresp_free(&r);
    return true;
}

/* ------------------------------------------------------------------ config */

struct nics {
    char eth[256];
    char wifi[256];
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
        return "不支持 SUB-RULE 规则（未配置 sub-rules）";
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

static void emit_custom_rules(abuf* out, struct na_proxy* p, bool la, bool np,
                              bool need_eth, bool need_wifi, bool* out_has_match)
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

        const enum rule_target_state tstate = check_rule_target(target, la, np, need_eth, need_wifi);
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

        emit_yaml_sq_rule(out, parts, nparts);
        ++emitted;
        if (is_match) {
            saw_match = true;
            if (out_has_match != NULL) *out_has_match = true;
        }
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

static bool emit_rules(abuf* out, const char* sub, const char* direct_target, const char* proxy_target,
                       bool* out_has_match, char* err, size_t errcap)
{
    if (out_has_match != NULL) *out_has_match = false;
    const char* p = strstr(sub, "\nrules:");
    if (p == NULL) p = strstr(sub, "rules:");
    if (p == NULL) { snprintf(err, errcap, "订阅里没有 rules"); return false; }
    p = strchr(p + 1, '\n');
    if (p == NULL) { snprintf(err, errcap, "订阅 rules 为空"); return false; }
    ++p;
    int count = 0;
    bool saw_match = false;
    abuf rbuf = {0};
    while (*p != '\0') {
        const char* end = strchr(p, '\n');
        size_t n = end != NULL ? (size_t)(end - p) : strlen(p);
        while (n > 0 && p[n - 1] == '\r') --n;
        if (n == 0) { p = end != NULL ? end + 1 : p + n; if (end == NULL) break; continue; }
        if (p[0] != ' ' && p[0] != '\t') break;
        if (saw_match) { p = end != NULL ? end + 1 : p + n; if (end == NULL) break; continue; }
        const char* q = p;
        const char* qe = p + n;
        while (q < qe && (*q == ' ' || *q == '\t')) ++q;
        if (qe - q < 2 || q[0] != '-' || q[1] != ' ') { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }
        q += 2;
        while (q < qe && (*q == ' ' || *q == '\t')) ++q;
        rbuf.len = 0;
        rbuf.failed = false;
        if (rbuf.data != NULL) rbuf.data[0] = '\0';
        const size_t max_sub_rule = 16384u;
        if (q < qe && (*q == '\'' || *q == '"')) {
            const char quote = *q;
            ++q;
            const char* last = qe - 1;
            while (last > q && (*last == ' ' || *last == '\t')) --last;
            if (last < q || *last != quote) { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }
            for (const char* s = q; s < last && rbuf.len < max_sub_rule; ++s) {
                if (quote == '\'' && *s == '\'' && s + 1 < last && s[1] == '\'') { abuf_add(&rbuf, "'", 1); ++s; }
                else abuf_add(&rbuf, s, 1);
            }
        } else {
            const size_t raw_len = (size_t)(qe - q);
            abuf_add(&rbuf, q, raw_len < max_sub_rule ? raw_len : max_sub_rule);
        }
        if (rbuf.failed || rbuf.data == NULL || rbuf.len == 0) {
            p = end != NULL ? end + 1 : qe;
            if (end == NULL) break;
            continue;
        }

        char* rule = rbuf.data;
        char* first_comma = strchr(rule, ',');
        if (first_comma == NULL) { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }

        /* Extract rule type (before first comma). */
        const char* ts = rule;
        const char* te = first_comma;
        while (ts < te && (*ts == ' ' || *ts == '\t')) ++ts;
        while (te > ts && (te[-1] == ' ' || te[-1] == '\t')) --te;
        const size_t tlen = (size_t)(te - ts);
        if (tlen == 0 || tlen >= 64u) { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }
        char type[64];
        memcpy(type, ts, tlen);
        type[tlen] = '\0';

        /* Skip rule types requiring providers/sub-rules that build_config never emits. */
        if (strcmp(type, "RULE-SET") == 0 || strcmp(type, "SUB-RULE") == 0) {
            p = end != NULL ? end + 1 : qe;
            if (end == NULL) break;
            continue;
        }

        const bool is_match = strcmp(type, "MATCH") == 0 || strcmp(type, "FINAL") == 0;
        char* last_comma = strrchr(rule, ',');
        if (last_comma == NULL) { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }

        const char* prefix = rule;
        size_t prefix_len = 0;
        const char* orig_target = NULL;
        size_t orig_target_len = 0;
        const char* suffix = "";
        size_t suffix_len = 0;

        if (is_match) {
            if (first_comma != last_comma) {
                p = end != NULL ? end + 1 : qe;
                if (end == NULL) break;
                continue;
            }
            /* Normalize FINAL -> MATCH so mihomo never sees duplicate or legacy FINAL rules. */
            prefix = "MATCH,";
            prefix_len = 6;
            const char* gs = last_comma + 1;
            const char* ge = rule + rbuf.len;
            while (gs < ge && (*gs == ' ' || *gs == '\t')) ++gs;
            while (ge > gs && (ge[-1] == ' ' || ge[-1] == '\t')) --ge;
            if (gs == ge) { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }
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
                for (char* c = last_comma - 1; c >= rule; --c) {
                    if (*c == ',') { prev_comma = c; break; }
                }
                if (prev_comma == NULL || prev_comma == first_comma) {
                    p = end != NULL ? end + 1 : qe;
                    if (end == NULL) break;
                    continue;
                }
                prefix = rule;
                prefix_len = (size_t)((prev_comma + 1) - rule);
                const char* gs = prev_comma + 1;
                const char* ge = last_comma;
                while (gs < ge && (*gs == ' ' || *gs == '\t')) ++gs;
                while (ge > gs && (ge[-1] == ' ' || ge[-1] == '\t')) --ge;
                if (gs == ge) { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }
                orig_target = gs;
                orig_target_len = (size_t)(ge - gs);
                suffix = last_comma;
                suffix_len = (size_t)((rule + rbuf.len) - last_comma);
            } else {
                if (last_comma == first_comma) {
                    p = end != NULL ? end + 1 : qe;
                    if (end == NULL) break;
                    continue;
                }
                prefix = rule;
                prefix_len = (size_t)((last_comma + 1) - rule);
                if (ls == le) { p = end != NULL ? end + 1 : qe; if (end == NULL) break; continue; }
                orig_target = ls;
                orig_target_len = llen;
            }
        }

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
        ++count;
        if (is_match) {
            saw_match = true;
            if (out_has_match != NULL) *out_has_match = true;
        }
        p = end != NULL ? end + 1 : qe;
        if (end == NULL) break;
    }
    free(rbuf.data);
    if (count == 0) { snprintf(err, errcap, "订阅 rules 解析失败"); return false; }
    return true;
}

static char* build_config_with_nics(struct na_proxy* p, const struct nics* n, const char* sub,
                                    char* err, size_t errcap)
{
    const bool la = p->link_aggregation;
    const bool np = p->network_proxy;
    const bool main_is_wifi = p->app->main_nic == NA_NIC_WIFI;
    const char* main_direct = main_is_wifi ? "wifi-direct" : "eth-direct";
    const bool need_eth = la || !main_is_wifi;
    const bool need_wifi = la || main_is_wifi;
    if ((need_eth && n->eth[0] == '\0') || (need_wifi && n->wifi[0] == '\0')) {
        snprintf(err, errcap, "%s",
                 la ? "需要已连接的以太网和 Wi-Fi 网卡"
                    : (main_is_wifi ? "需要已连接的 Wi-Fi 网卡" : "需要已连接的以太网网卡"));
        return NULL;
    }
    abuf b = {0};
    abuf_printf(&b, "mixed-port: %d\nallow-lan: false\nbind-address: 127.0.0.1\nmode: %s\nlog-level: info\n"
                    "find-process-mode: strict\n"
                    "ipv6: false\nexternal-controller: 127.0.0.1:%d\nsecret: %s\nprofile:\n  store-selected: true\n"
                    "geo-auto-update: false\n\n",
                PROXY_PORT, p->mode, PROXY_API_PORT, p->secret);
    abuf_adds(&b, "proxies:");
    if (need_eth) {
        abuf_adds(&b, "\n  - name: eth-direct\n    type: direct\n    interface-name: ");
        abuf_yaml_dq(&b, n->eth);
    }
    if (need_wifi) {
        abuf_adds(&b, "\n  - name: wifi-direct\n    type: direct\n    interface-name: ");
        abuf_yaml_dq(&b, n->wifi);
    }
    if (np) {
        abuf_adds(&b, "\n\nproxy-providers:\n");
        abuf_adds(&b, "  sub:\n    type: file\n    path: ./" PROXY_NODES_FILE "\n    health-check:\n      enable: true\n"
                      "      url: " PROXY_HEALTH_URL "\n      interval: 600\n    override:\n      dialer-proxy: ");
        abuf_adds(&b, la ? "dual-direct" : main_direct);
        abuf_adds(&b, "\n");
        if (need_eth) {
            abuf_adds(&b, "  sub-delay-eth:\n    type: file\n    path: ./" PROXY_NODES_FILE "\n    health-check:\n"
                          "      enable: false\n    override:\n      additional-prefix: \"[E] \"\n      dialer-proxy: eth-direct\n");
        }
        if (need_wifi) {
            abuf_adds(&b, "  sub-delay-wifi:\n    type: file\n    path: ./" PROXY_NODES_FILE "\n    health-check:\n"
                          "      enable: false\n    override:\n      additional-prefix: \"[W] \"\n      dialer-proxy: wifi-direct\n");
        }
        abuf_adds(&b, "\nproxy-groups:\n"
                      "  - name: proxy-select\n    type: select\n    use: [sub]\n    proxies: [proxy-auto]\n"
                      "  - name: proxy-auto\n    type: url-test\n    use: [sub]\n    url: " PROXY_HEALTH_URL "\n    interval: 600\n    tolerance: 50\n");
        if (need_eth) {
            abuf_adds(&b, "  - name: delay-eth\n    type: url-test\n    use: [sub-delay-eth]\n    url: " PROXY_HEALTH_URL "\n"
                          "    interval: 86400\n    lazy: true\n    hidden: true\n");
        }
        if (need_wifi) {
            abuf_adds(&b, "  - name: delay-wifi\n    type: url-test\n    use: [sub-delay-wifi]\n    url: " PROXY_HEALTH_URL "\n"
                          "    interval: 86400\n    lazy: true\n    hidden: true\n");
        }
    } else if (la) {
        abuf_adds(&b, "\nproxy-groups:\n");
    }
    if (la) {
        abuf_adds(&b, "  - name: dual-direct\n    type: load-balance\n    strategy: round-robin\n    proxies: [eth-direct, wifi-direct]\n"
                      "    url: http://connect.rom.miui.com/generate_204\n    interval: 20\n    lazy: false\n");
    }
    if (p->want_tun) {
        abuf_adds(&b, "\ntun:\n  enable: true\n  stack: system\n  auto-route: true\n  auto-detect-interface: true\n"
                      "  dns-hijack:\n    - any:53\n"
                      "dns:\n  enable: true\n  ipv6: false\n  enhanced-mode: fake-ip\n  fake-ip-range: 198.18.0.1/16\n"
                      "  default-nameserver: [223.5.5.5, 119.29.29.29]\n  nameserver: [223.5.5.5, 119.29.29.29]\n");
    }
    abuf_adds(&b, "\nrules:\n");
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
    if (p->app->active.portal[0] != '\0') {
        abuf_printf(&b, "  - IP-CIDR,%s/32,DIRECT,no-resolve\n", p->app->active.portal);
    }
    bool has_match = false;
    emit_custom_rules(&b, p, la, np, need_eth, need_wifi, &has_match);
    if (np && !has_match && sub != NULL) {
        const char* direct_target = la ? "dual-direct" : "DIRECT";
        const char* proxy_target = "proxy-select";
        abuf rt = {0};
        bool sub_has_match = false;
        char sub_err[128] = {0};
        if (emit_rules(&rt, sub, direct_target, proxy_target, &sub_has_match, sub_err, sizeof sub_err) &&
            !rt.failed && rt.len > 0) {
            abuf_add(&b, rt.data, rt.len);
            if (sub_has_match) has_match = true;
        }
        free(rt.data);
    }
    if (!has_match) {
        const char* fallback_target = np ? "proxy-select" : (la ? "dual-direct" : "DIRECT");
        abuf_printf(&b, "  - MATCH,%s\n", fallback_target);
    }
    if (b.failed) { snprintf(err, errcap, "配置生成失败（内存不足）"); free(b.data); return NULL; }
    return b.data;
}

static char* build_config(struct na_proxy* p, const char* sub, char* err, size_t errcap)
{
    struct nics n = {0};
    (void)na_win32_visit_adapters(visit_nic, &n);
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

static bool reg_dword_get(const wchar_t* name, DWORD* value)
{
    DWORD size = sizeof *value, type = 0;
    return RegGetValueW(HKEY_CURRENT_USER, IE_SETTINGS, name, RRF_RT_REG_DWORD, &type, value, &size) == ERROR_SUCCESS;
}

static bool reg_string_get(const wchar_t* name, char* out, size_t cap)
{
    wchar_t buf[512];
    DWORD size = sizeof buf, type = 0;
    if (RegGetValueW(HKEY_CURRENT_USER, IE_SETTINGS, name, RRF_RT_REG_SZ, &type, buf, &size) != ERROR_SUCCESS) return false;
    wchar_t* w = buf;
    char* u = na_win32_utf8(w);
    if (u == NULL) return false;
    set_text(out, cap, u);
    free(u);
    return true;
}

static bool reg_set_value(const wchar_t* name, DWORD type, const void* data, DWORD size)
{
    HKEY key = NULL;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, IE_SETTINGS, 0, KEY_SET_VALUE, &key) != ERROR_SUCCESS) return false;
    const LONG rc = RegSetValueExW(key, name, 0, type, (const BYTE*)data, size);
    RegCloseKey(key);
    return rc == ERROR_SUCCESS;
}

static void notify_wininet(void)
{
    (void)InternetSetOptionW(NULL, INTERNET_OPTION_SETTINGS_CHANGED, NULL, 0);
    (void)InternetSetOptionW(NULL, INTERNET_OPTION_REFRESH, NULL, 0);
}

static bool system_proxy_enable(struct na_proxy* p)
{
    if (!p->prev_saved) {
        DWORD en = 0;
        if (reg_dword_get(L"ProxyEnable", &en)) p->prev_enable = (unsigned long)en;
        if (!reg_string_get(L"ProxyServer", p->prev_server, sizeof p->prev_server)) p->prev_server[0] = '\0';
        if (!reg_string_get(L"ProxyOverride", p->prev_override, sizeof p->prev_override)) p->prev_override[0] = '\0';
        p->prev_saved = true;
        settings_save(p);
    }
    const wchar_t* server = L"127.0.0.1:7899";
    const DWORD en = 1;
    bool ok = reg_set_value(L"ProxyEnable", REG_DWORD, &en, sizeof en);
    ok = reg_set_value(L"ProxyServer", REG_SZ, server, (DWORD)((wcslen(server) + 1) * sizeof(wchar_t))) && ok;
    if (p->prev_override[0] != '\0') {
        wchar_t* wo = na_win32_wide(p->prev_override);
        if (wo != NULL) {
            ok = reg_set_value(L"ProxyOverride", REG_SZ, wo, (DWORD)((wcslen(wo) + 1) * sizeof(wchar_t))) && ok;
            free(wo);
        }
    }
    notify_wininet();
    p->system_proxy_now = ok;
    return ok;
}

static bool system_proxy_disable(struct na_proxy* p)
{
    bool ok = true;
    if (p->prev_saved) {
        const DWORD en = (DWORD)p->prev_enable;
        ok = reg_set_value(L"ProxyEnable", REG_DWORD, &en, sizeof en) && ok;
        if (p->prev_server[0] != '\0') {
            wchar_t* ws = na_win32_wide(p->prev_server);
            if (ws != NULL) {
                ok = reg_set_value(L"ProxyServer", REG_SZ, ws, (DWORD)((wcslen(ws) + 1) * sizeof(wchar_t))) && ok;
                free(ws);
            } else {
                ok = false;
            }
        }
        if (p->prev_override[0] != '\0') {
            wchar_t* wo = na_win32_wide(p->prev_override);
            if (wo != NULL) {
                ok = reg_set_value(L"ProxyOverride", REG_SZ, wo, (DWORD)((wcslen(wo) + 1) * sizeof(wchar_t))) && ok;
                free(wo);
            } else {
                ok = false;
            }
        }
        if (ok) {
            p->prev_saved = false;
            settings_save(p);
        }
    } else {
        const DWORD en = 0;
        ok = reg_set_value(L"ProxyEnable", REG_DWORD, &en, sizeof en) && ok;
    }
    notify_wininet();
    if (ok) p->system_proxy_now = false;
    return ok;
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

static bool proxy_start(struct na_proxy* p, char* err, size_t errcap)
{
    if (p->running) return true;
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
        (void)na_pf_file_read(p->sub_path, PROXY_SUB_LIMIT, &sub, &sub_len); /* 仅用作 rules 来源，可为空 */
        if (sub_len == 0) { free(sub); sub = NULL; }
    }
    char build_err[256] = {0};
    char* cfg = build_config(p, sub, build_err, sizeof build_err);
    free(sub);
    if (cfg == NULL) { snprintf(err, errcap, "%s", build_err); return false; }
    if (!na_pf_file_replace(p->yaml_path, cfg, strlen(cfg))) {
        snprintf(err, errcap, "无法写入代理配置");
        free(cfg);
        return false;
    }
    free(cfg);
    if (p->want_tun && !is_elevated()) {
        snprintf(err, errcap, "TUN 模式需要以管理员身份运行 ESNetauth_Pro.exe");
        return false;
    }
    if (!ensure_mihomo_dll(p->mihomo_path, err, errcap)) {
        return false;
    }
    if (g_mihomo.set_log_file != NULL) {
        (void)g_mihomo.set_log_file(p->log_path);
    }
    if (g_mihomo.start(p->dir, p->yaml_path) != 0) {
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
    p->pid = GetCurrentProcessId();
    p->running = true;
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
    return stopped;
}

static bool proxy_stop_for_restart(struct na_proxy* p, char* err, size_t errcap)
{
    if (proxy_terminate(p)) return true;
    if (!p->running) {
        /* Core already stopped despite stop() returning an error; warning has been logged. */
        return true;
    }
    snprintf(err, errcap, "停止旧代理内核失败，无法重启");
    return false;
}

static void set_global_selection(struct na_proxy* p)
{
    if (strcmp(p->mode, "global") == 0) {
        char body[256];
        na_json_writer_t w = {0};
        const char* pick = p->network_proxy ? "proxy-select" : (p->link_aggregation ? "dual-direct" : "DIRECT");
        na_json_write(&w, "{\"name\":");
        na_json_write_string(&w, pick);
        na_json_write(&w, "}");
        char* text = na_json_finish(&w);
        if (text != NULL) {
            hresp r;
            if (api_request(p, L"PUT", L"/proxies/GLOBAL", text, strlen(text), &r)) hresp_free(&r);
            free(text);
        }
        (void)body;
    }
}

static void patch_mode(struct na_proxy* p)
{
    char payload[64];
    snprintf(payload, sizeof payload, "{\"mode\":\"%s\"}", p->mode);
    hresp r;
    if (api_request(p, L"PATCH", L"/configs", payload, strlen(payload), &r)) hresp_free(&r);
}

static void after_ready(struct na_proxy* p)
{
    na_web_log(p->app, NA_LOG_INFO, "代理内核已就绪");
    if (p->want_system_proxy && !p->system_proxy_now) (void)system_proxy_enable(p);
    patch_mode(p);
    set_global_selection(p);
}

/* --------------------------------------------------------------------- tick */

void na_proxy_tick(na_web_t* app)
{
    struct na_proxy* p = app->proxy;
    if (p == NULL || app->shutdown_state != NA_SHUTDOWN_NONE) return;
    const uint64_t now = (uint64_t)GetTickCount64();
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
            if (p->system_proxy_now) system_proxy_disable(p);
            if (proxy_core_needed(p) || p->want_system_proxy || p->want_tun) {
                p->link_aggregation = false;
                p->network_proxy = false;
                p->want_system_proxy = false;
                p->want_tun = false;
                settings_save(p);
            }
        } else if (!p->api_ready && now >= p->next_api_probe) {
            p->next_api_probe = now + 400;
            if (api_version_ok(p)) {
                p->api_ready = true;
                after_ready(p);
            }
        }
    } else if (proxy_core_needed(p) && now >= p->next_retry) {
        char err[256] = {0};
        if (!proxy_start(p, err, sizeof err)) {
            snprintf(p->last_error, sizeof p->last_error, "%s", err);
            p->next_retry = now + 10000;
        }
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
    join_path(p->yaml_path, sizeof p->yaml_path, p->dir, PROXY_CONFIG_FILE);
    join_path(p->log_path, sizeof p->log_path, p->dir, PROXY_LOG_FILE);
    settings_load(p);
    (void)ensure_rules_file(p);
    if (p->secret[0] == '\0') settings_make_secret(p);
    (void)detect_mihomo(p);
    if (p->prev_saved && (!p->want_system_proxy || !proxy_core_needed(p))) system_proxy_disable(p);
    return true;
}

void na_proxy_cleanup_for_shutdown(struct na_proxy* p, bool* sys_closed, bool* tun_closed, bool* mihomo_stopped)
{
    bool sys_ok = true;
    bool tun_ok = true;
    bool proc_ok = true;
    if (p != NULL) {
        /* 1) Close system proxy and restore original settings. */
        if (p->system_proxy_now || p->prev_saved) {
            sys_ok = system_proxy_disable(p);
        }

        /* 2) Stop in-process mihomo DLL core (synchronously closes TUN, listeners,
         *    ExternalController, and runs executor.Shutdown). */
        if (p->running || (mihomo_dll_loaded() && g_mihomo.is_running != NULL && g_mihomo.is_running() != 0)) {
            proc_ok = proxy_terminate(p);
            if (!proc_ok && p->want_tun) tun_ok = false;
        }
    }
    if (sys_closed != NULL) *sys_closed = sys_ok;
    if (tun_closed != NULL) *tun_closed = tun_ok;
    if (mihomo_stopped != NULL) *mihomo_stopped = proc_ok;
}

bool na_proxy_on_main_nic_changed(na_web_t* app, char* err, size_t errcap)
{
    if (err != NULL && errcap > 0) err[0] = '\0';
    struct na_proxy* p = app->proxy;
    if (p == NULL || !p->running) return true;
    char stop_err[256] = {0};
    if (!proxy_stop_for_restart(p, stop_err, sizeof stop_err)) {
        snprintf(p->last_error, sizeof p->last_error, "%s", stop_err);
        if (err != NULL && errcap > 0) snprintf(err, errcap, "代理内核重启失败：%s", stop_err);
        return false;
    }
    char start_err[256] = {0};
    if (!proxy_start(p, start_err, sizeof start_err)) {
        snprintf(p->last_error, sizeof p->last_error, "%s", start_err);
        if (p->system_proxy_now) (void)system_proxy_disable(p);
        if (err != NULL && errcap > 0) snprintf(err, errcap, "代理内核重启失败：%s", start_err);
        return false;
    }
    return true;
}

void na_proxy_shutdown(struct na_proxy* p)
{
    if (p == NULL) return;
    na_proxy_cleanup_for_shutdown(p, NULL, NULL, NULL);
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
    na_json_write(&w, ",\"system_proxy\":%s,\"system_proxy_now\":%s,\"tun\":%s,\"elevated\":%s,",
                  jb(p->want_system_proxy), jb(p->system_proxy_now), jb(p->want_tun), jb(is_elevated()));
    na_json_write(&w, "\"link_aggregation\":%s,\"network_proxy\":%s,\"enabled\":%s,\"main_nic\":\"%s\",",
                  jb(p->link_aggregation), jb(p->network_proxy), jb(proxy_core_needed(p)),
                  na_web_nic_name(p->app->main_nic));
    na_json_write(&w, "\"proxy_port\":%d,\"api_port\":%d,", PROXY_PORT, PROXY_API_PORT);
    na_json_write(&w, "\"subscription_url\":");
    na_json_write_string(&w, p->sub_url);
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
    if (app->shutdown_state != NA_SHUTDOWN_NONE || app->session_reinit_pending) {
        na_web_error_detail(res, 409, "正在执行退出清理或会话切换，请稍后重试");
        return false;
    }
    return true;
}

void na_proxy_api_subscribe(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    na_json_t* body = na_web_parse_body(req);
    const char* url = body_string(body, "url");
    if (url == NULL || *url == '\0' || strlen(url) >= sizeof p->sub_url) {
        if (body != NULL) na_json_free(body);
        na_web_error_detail(res, 400, "订阅链接为空或过长");
        return;
    }
    set_text(p->sub_url, sizeof p->sub_url, url);
    char err[256] = {0};
    const bool ok = subscription_fetch(p, err, sizeof err);
    if (body != NULL) na_json_free(body);
    if (!ok) { na_web_error_detail(res, 400, err); return; }
    if (p->running && p->network_proxy) {
        char err2[256] = {0};
        if (!proxy_stop_for_restart(p, err2, sizeof err2) || !proxy_start(p, err2, sizeof err2)) {
            snprintf(p->last_error, sizeof p->last_error, "%s", err2);
            na_web_error_detail(res, 500, err2);
            return;
        }
    } else {
        settings_save(p);
    }
    reply_status(p, res);
}

void na_proxy_api_refresh(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    if (p->sub_url[0] == '\0') { na_web_error_detail(res, 400, "还没有订阅链接"); return; }
    char err[256] = {0};
    if (!subscription_fetch(p, err, sizeof err)) { na_web_error_detail(res, 400, err); return; }
    if (p->running && p->network_proxy) {
        char err2[256] = {0};
        if (!proxy_stop_for_restart(p, err2, sizeof err2) || !proxy_start(p, err2, sizeof err2)) {
            snprintf(p->last_error, sizeof p->last_error, "%s", err2);
            na_web_error_detail(res, 500, err2);
            return;
        }
    }
    reply_status(p, res);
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
    const na_json_t* bp_node = na_json_get(body, "bypass_processes");
    if ((la_node != NULL && !na_json_is_bool(la_node)) || (np_node != NULL && !na_json_is_bool(np_node))) {
        na_json_free(body);
        na_web_error_detail(res, 400, "link_aggregation / network_proxy 必须是布尔值");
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
    na_json_free(body);

    char old_mode[16];
    set_text(old_mode, sizeof old_mode, p->mode);
    const bool old_la = p->link_aggregation, old_np = p->network_proxy;
    const struct bypass_list old_bypass = p->bypass;

    const bool flags_changed = new_la != old_la || new_np != old_np;
    const bool mode_changed = new_mode[0] != '\0' && strcmp(new_mode, p->mode) != 0;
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

    /* mode 先行设置：proxy_start 会用它生成 YAML；失败时连同 bypass 文件一并回滚。 */
    if (new_mode[0] != '\0') set_text(p->mode, sizeof p->mode, new_mode);
    if (flags_changed) {
        const bool need = new_la || new_np;
        p->link_aggregation = new_la;
        p->network_proxy = new_np;
        if (need) {
            char err[256] = {0};
            bool ok_restart = true;
            if (p->running) {
                ok_restart = proxy_stop_for_restart(p, err, sizeof err);
            }
            if (!ok_restart || !proxy_start(p, err, sizeof err)) {
                p->link_aggregation = old_la;
                p->network_proxy = old_np;
                set_text(p->mode, sizeof p->mode, old_mode);
                p->bypass = old_bypass;
                if (wrote_bypass) {
                    if (prev_bp_existed && prev_bp_raw != NULL) {
                        (void)na_pf_file_replace(p->bypass_path, prev_bp_raw, prev_bp_len);
                    } else if (!prev_bp_existed) {
                        (void)na_pf_file_delete(p->bypass_path);
                    }
                }
                free(prev_bp_raw);
                settings_save(p);
                snprintf(p->last_error, sizeof p->last_error, "%s", err);
                if ((old_la || old_np) && !p->running) {
                    char e2[256] = {0};
                    if (!proxy_start(p, e2, sizeof e2) && p->system_proxy_now) (void)system_proxy_disable(p);
                }
                na_web_error_detail(res, 400, err);
                return;
            }
        } else {
            if (p->want_system_proxy) { p->want_system_proxy = false; if (p->system_proxy_now) (void)system_proxy_disable(p); }
            p->want_tun = false;
            (void)proxy_terminate(p);
            na_web_log(app, NA_LOG_INFO, "链路聚合/网络代理已全部关闭，内核已停止");
        }
        settings_save(p);
    } else if (bypass_changed) {
        if (p->running && p->network_proxy) {
            char err[256] = {0};
            if (!proxy_stop_for_restart(p, err, sizeof err) || !proxy_start(p, err, sizeof err)) {
                set_text(p->mode, sizeof p->mode, old_mode);
                p->bypass = old_bypass;
                if (wrote_bypass) {
                    if (prev_bp_existed && prev_bp_raw != NULL) {
                        (void)na_pf_file_replace(p->bypass_path, prev_bp_raw, prev_bp_len);
                    } else if (!prev_bp_existed) {
                        (void)na_pf_file_delete(p->bypass_path);
                    }
                }
                free(prev_bp_raw);
                if (mode_changed) settings_save(p);
                snprintf(p->last_error, sizeof p->last_error, "%s", err);
                if (!p->running) {
                    char e2[256] = {0};
                    if (!proxy_start(p, e2, sizeof e2) && p->system_proxy_now) (void)system_proxy_disable(p);
                }
                na_web_error_detail(res, 400, err);
                return;
            }
        } else if (mode_changed && p->api_ready) {
            patch_mode(p);
            set_global_selection(p);
        }
        if (mode_changed) settings_save(p);
    } else if (mode_changed) {
        if (p->api_ready) {
            patch_mode(p);
            set_global_selection(p);
        }
        settings_save(p);
    }
    free(prev_bp_raw);
    reply_status(p, res);
}

void na_proxy_api_system_proxy(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    na_json_t* body = na_web_parse_body(req);
    const bool enabled = na_json_bool(na_json_get(body, "enabled"), false);
    na_json_free(body);
    if (enabled) {
        if (!p->api_ready) { na_web_error_detail(res, 400, "请先开启「链路聚合」或「网络代理」再开启系统代理"); return; }
        if (!system_proxy_enable(p)) { na_web_error_detail(res, 500, "写入系统代理设置失败"); return; }
        p->want_system_proxy = true;
    } else {
        p->want_system_proxy = false;
        if (p->system_proxy_now) system_proxy_disable(p);
    }
    settings_save(p);
    reply_status(p, res);
}

void na_proxy_api_tun(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (!proxy_mutation_allowed(app, res)) return;
    struct na_proxy* p = app->proxy;
    na_json_t* body = na_web_parse_body(req);
    const bool enabled = na_json_bool(na_json_get(body, "enabled"), false);
    na_json_free(body);
    if (enabled && !is_elevated()) {
        na_web_error_detail(res, 400, "TUN 模式需要以管理员身份运行 ESNetauth_Pro.exe");
        return;
    }
    const bool was = p->want_tun;
    p->want_tun = enabled;
    settings_save(p);
    if (p->running) {
        char err[256] = {0};
        if (!proxy_stop_for_restart(p, err, sizeof err) || !proxy_start(p, err, sizeof err)) {
            p->want_tun = was;
            settings_save(p);
            if (proxy_core_needed(p) && !p->running) {
                char err2[256] = {0};
                (void)proxy_start(p, err2, sizeof err2);
            }
            na_web_error_detail(res, 500, err);
            return;
        }
    }
    reply_status(p, res);
}

void na_proxy_api_nodes(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, false)) return;
    struct na_proxy* p = app->proxy;
    if (!p->api_ready) { na_web_error_detail(res, 409, "代理未运行"); return; }
    hresp a, b;
    if (!api_request(p, L"GET", L"/proxies", NULL, 0, &a) || a.status != 200) {
        na_web_error_detail(res, 502, "读取 mihomo 节点失败");
        return;
    }
    if (!api_request(p, L"GET", L"/providers/proxies", NULL, 0, &b) || b.status != 200) {
        hresp_free(&a);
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
    if (!p->api_ready) { na_web_error_detail(res, 409, "代理未运行"); return; }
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
    if (!p->api_ready) { na_web_error_detail(res, 409, "代理未运行"); return; }
    na_json_t* body = na_web_parse_body(req);
    const char* group = body_string(body, "group");
    char gcopy[64];
    if (group == NULL || group[0] == '\0' || strcmp(group, "proxy-auto") == 0 || strcmp(group, "main") == 0) {
        set_text(gcopy, sizeof gcopy, app->main_nic == NA_NIC_WIFI ? "delay-wifi" : "delay-eth");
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
    abuf_adds(&path, "&timeout=5000");
    if (path.failed) { free(path.data); na_web_error(res, 500); return; }
    wchar_t* wp = na_win32_wide(path.data);
    free(path.data);
    hresp r;
    bool ok = false;
    if (wp != NULL) ok = api_request(p, L"GET", wp, NULL, 0, &r);
    free(wp);
    if (!ok) { na_web_error_detail(res, 502, "测速请求失败"); return; }
    if (r.status != 200) {
        char msg[128];
        snprintf(msg, sizeof msg, "测速失败（HTTP %lu）", (unsigned long)r.status);
        hresp_free(&r);
        na_web_error_detail(res, 502, msg);
        return;
    }
    if (strip_prefix != NULL && r.body != NULL) {
        char* remapped = na_proxy_remap_delay_keys(r.body, strip_prefix);
        if (remapped != NULL) {
            hresp_free(&r);
            na_web_json(res, 200, remapped);
            return;
        }
    }
    na_web_json(res, 200, r.body);
    r.body = NULL;
    hresp_free(&r);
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
    int count = 0;
    char* nodes = extract_proxies_block(text, &count);
    if (nodes == NULL) {
        na_json_free(body);
        na_web_error_detail(res, 400, "没有找到 Clash 配置的 proxies 节点（仅支持 Clash/Mihomo YAML）");
        return;
    }
    if (!na_pf_file_replace_private(p->nodes_path, nodes, strlen(nodes))) {
        free(nodes);
        na_json_free(body);
        na_web_error_detail(res, 500, "无法写入节点文件");
        return;
    }
    free(nodes);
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
    set_text(p->import_name, sizeof p->import_name, nm);
    p->node_count = count;
    set_updated_now(p);
    na_json_free(body);
    settings_save(p);
    if (p->running && p->network_proxy) {
        char err[256] = {0};
        if (!proxy_stop_for_restart(p, err, sizeof err) || !proxy_start(p, err, sizeof err)) {
            snprintf(p->last_error, sizeof p->last_error, "%s", err);
            if (p->system_proxy_now && !p->running) system_proxy_disable(p);
            na_web_error_detail(res, 400, err);
            return;
        }
    }
    reply_status(p, res);
}
