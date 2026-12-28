#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#define ESNETAUTH_HOST_EXPORTS
#include "host.h"
#include "runner.h"
#include "console_cli.h"

#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#define HOST_ERROR_CAP 600u

typedef struct {
    INIT_ONCE init_once;
    CRITICAL_SECTION lock;
    HANDLE thread;
    HANDLE stop_event;
    HANDLE ready_event;
    volatile LONG running;
    volatile LONG exit_requested;
    volatile LONG port;
    bool start_ok;
    char api_token[65];
    wchar_t* config_copy;
    wchar_t* probe_copy;
    char last_error[HOST_ERROR_CAP];
} host_state_t;

static host_state_t g_host = {.init_once = INIT_ONCE_STATIC_INIT};
static _Thread_local char g_tls_last_error[HOST_ERROR_CAP];

static BOOL CALLBACK init_host_lock(PINIT_ONCE once, PVOID param, PVOID* ctx)
{
    (void)once;
    (void)param;
    (void)ctx;
    InitializeCriticalSection(&g_host.lock);
    return TRUE;
}

static void ensure_lock(void)
{
    (void)InitOnceExecuteOnce(&g_host.init_once, init_host_lock, NULL, NULL);
}

/* Copies UTF-8 src into dst[0..cap-1] without splitting a multibyte UTF-8 sequence. */
static void copy_utf8_trunc(char* dst, size_t cap, const char* src)
{
    if (dst == NULL || cap == 0) return;
    if (src == NULL) {
        dst[0] = '\0';
        return;
    }
    const size_t src_len = strlen(src);
    if (src_len < cap) {
        memcpy(dst, src, src_len + 1);
        return;
    }
    size_t n = cap - 1;
    while (n > 0 && (((unsigned char)src[n] & 0xC0u) == 0x80u)) {
        --n;
    }
    memcpy(dst, src, n);
    dst[n] = '\0';
}

/* Caller must hold g_host.lock (or be host_on_ready while start() holds g_host.lock). */
static void set_error_locked(const char* message)
{
    copy_utf8_trunc(g_host.last_error, sizeof(g_host.last_error), message != NULL ? message : "");
}

static wchar_t* dup_wide(const wchar_t* s)
{
    if (s == NULL) return NULL;
    const size_t n = wcslen(s) + 1;
    wchar_t* copy = malloc(n * sizeof(wchar_t));
    if (copy != NULL) memcpy(copy, s, n * sizeof(wchar_t));
    return copy;
}

static void host_on_ready(void* ctx, bool ok, uint16_t port, const char* error_message)
{
    (void)ctx;
    g_host.start_ok = ok;
    if (ok) {
        InterlockedExchange(&g_host.port, (LONG)port);
        InterlockedExchange(&g_host.running, 1);
    } else {
        set_error_locked(error_message != NULL && error_message[0] != '\0'
                             ? error_message
                             : "无法启动本地核心服务");
        InterlockedExchange(&g_host.port, 0);
        InterlockedExchange(&g_host.running, 0);
    }
    if (g_host.ready_event != NULL) SetEvent(g_host.ready_event);
}

static void host_on_port_changed(void* ctx, uint16_t port)
{
    (void)ctx;
    InterlockedExchange(&g_host.port, (LONG)port);
}

static void host_on_exit_requested(void* ctx)
{
    (void)ctx;
    InterlockedExchange(&g_host.exit_requested, 1);
}

static DWORD WINAPI host_thread_proc(LPVOID param)
{
    (void)param;
    const na_websrv_run_options_t opts = {
        .config_path = g_host.config_copy,
        .probe_url = g_host.probe_copy,
        .stop_event = g_host.stop_event,
        .verbose_console = false,
        .api_token = g_host.api_token,
        .on_ready = host_on_ready,
        .on_port_changed = host_on_port_changed,
        .on_exit_requested = host_on_exit_requested,
        .cb_ctx = NULL
    };
    (void)na_websrv_run(&opts);
    InterlockedExchange(&g_host.port, 0);
    InterlockedExchange(&g_host.running, 0);
    return 0;
}

static void reap_finished_locked(void)
{
    if (g_host.thread != NULL && InterlockedCompareExchange(&g_host.running, 0, 0) == 0) {
        WaitForSingleObject(g_host.thread, INFINITE);
        CloseHandle(g_host.thread);
        g_host.thread = NULL;
    }
    if (g_host.thread == NULL) {
        if (g_host.stop_event != NULL) {
            CloseHandle(g_host.stop_event);
            g_host.stop_event = NULL;
        }
        free(g_host.config_copy);
        g_host.config_copy = NULL;
        free(g_host.probe_copy);
        g_host.probe_copy = NULL;
    }
}

ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_start(const wchar_t* config_path,
                                                                const wchar_t* probe_url)
{
    ensure_lock();
    EnterCriticalSection(&g_host.lock);

    reap_finished_locked();
    if (g_host.thread != NULL) {
        set_error_locked("本地核心服务已在运行");
        LeaveCriticalSection(&g_host.lock);
        return 1;
    }

    set_error_locked("");
    g_host.start_ok = false;
    InterlockedExchange(&g_host.exit_requested, 0);
    InterlockedExchange(&g_host.port, 0);

    const wchar_t* effective_cfg = (config_path != NULL && config_path[0] != L'\0') ? config_path : L"config.json";
    g_host.config_copy = dup_wide(effective_cfg);
    g_host.probe_copy = (probe_url != NULL && probe_url[0] != L'\0') ? dup_wide(probe_url) : NULL;
    if (g_host.config_copy == NULL || (probe_url != NULL && probe_url[0] != L'\0' && g_host.probe_copy == NULL)) {
        set_error_locked("内存分配失败");
        reap_finished_locked();
        LeaveCriticalSection(&g_host.lock);
        return 1;
    }

    g_host.stop_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    g_host.ready_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (g_host.stop_event == NULL || g_host.ready_event == NULL) {
        set_error_locked("无法创建核心服务同步事件");
        if (g_host.ready_event != NULL) { CloseHandle(g_host.ready_event); g_host.ready_event = NULL; }
        reap_finished_locked();
        LeaveCriticalSection(&g_host.lock);
        return 1;
    }

    g_host.thread = CreateThread(NULL, 0, host_thread_proc, NULL, 0, NULL);
    if (g_host.thread == NULL) {
        set_error_locked("无法创建核心服务后台线程");
        CloseHandle(g_host.ready_event);
        g_host.ready_event = NULL;
        reap_finished_locked();
        LeaveCriticalSection(&g_host.lock);
        return 1;
    }

    HANDLE waits[2] = {g_host.ready_event, g_host.thread};
    (void)WaitForMultipleObjects(2, waits, FALSE, INFINITE);
    CloseHandle(g_host.ready_event);
    g_host.ready_event = NULL;

    if (!g_host.start_ok) {
        WaitForSingleObject(g_host.thread, INFINITE);
        CloseHandle(g_host.thread);
        g_host.thread = NULL;
        reap_finished_locked();
        if (g_host.last_error[0] == '\0') set_error_locked("核心服务初始化失败");
        LeaveCriticalSection(&g_host.lock);
        return 1;
    }

    LeaveCriticalSection(&g_host.lock);
    return 0;
}

ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_stop_timeout(uint32_t timeout_ms)
{
    ensure_lock();
    EnterCriticalSection(&g_host.lock);

    if (g_host.stop_event != NULL) SetEvent(g_host.stop_event);
    if (g_host.thread != NULL) {
        const DWORD wait_rc = WaitForSingleObject(g_host.thread, (DWORD)timeout_ms);
        if (wait_rc != WAIT_OBJECT_0) {
            /* Keep thread/event/string buffers intact while the worker is still unwinding. */
            LeaveCriticalSection(&g_host.lock);
            return 0;
        }
        CloseHandle(g_host.thread);
        g_host.thread = NULL;
    }
    if (g_host.stop_event != NULL) {
        CloseHandle(g_host.stop_event);
        g_host.stop_event = NULL;
    }
    free(g_host.config_copy);
    g_host.config_copy = NULL;
    free(g_host.probe_copy);
    g_host.probe_copy = NULL;
    InterlockedExchange(&g_host.port, 0);
    InterlockedExchange(&g_host.running, 0);
    InterlockedExchange(&g_host.exit_requested, 0);

    LeaveCriticalSection(&g_host.lock);
    return 1;
}

ESNETAUTH_HOST_API void ESNETAUTH_HOST_CALL esnetauth_host_stop(void)
{
    (void)esnetauth_host_stop_timeout(INFINITE);
}

ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_is_running(void)
{
    return InterlockedCompareExchange(&g_host.running, 0, 0) != 0 ? 1 : 0;
}

ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_exit_requested(void)
{
    return InterlockedCompareExchange(&g_host.exit_requested, 0, 0) != 0 ? 1 : 0;
}

ESNETAUTH_HOST_API const char* ESNETAUTH_HOST_CALL esnetauth_host_token(void)
{
    static _Thread_local char token[65];
    ensure_lock();
    EnterCriticalSection(&g_host.lock);
    if (esnetauth_host_is_running()) memcpy(token, g_host.api_token, sizeof token);
    else token[0] = '\0';
    LeaveCriticalSection(&g_host.lock);
    return token;
}

ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_port(void)
{
    return (int)InterlockedCompareExchange(&g_host.port, 0, 0);
}

ESNETAUTH_HOST_API size_t ESNETAUTH_HOST_CALL esnetauth_host_copy_last_error(char* buf, size_t cap)
{
    ensure_lock();
    EnterCriticalSection(&g_host.lock);
    const size_t len = strlen(g_host.last_error);
    if (buf != NULL && cap > 0) {
        copy_utf8_trunc(buf, cap, g_host.last_error);
    }
    LeaveCriticalSection(&g_host.lock);
    return len;
}

ESNETAUTH_HOST_API const char* ESNETAUTH_HOST_CALL esnetauth_host_last_error(void)
{
    (void)esnetauth_host_copy_last_error(g_tls_last_error, sizeof(g_tls_last_error));
    return g_tls_last_error;
}

/* Rebinds standard streams to the attached console when hosted inside a WinExe.
 * Redirected pipes/files are left untouched so output capture continues to work.
 */
static void bind_console_stream(DWORD std_id, FILE* stream, const char* con_path, const char* mode)
{
    HANDLE h = GetStdHandle(std_id);
    if (h == NULL || h == INVALID_HANDLE_VALUE) return;
    DWORD console_mode = 0;
    if (GetConsoleMode(h, &console_mode)) {
        (void)freopen(con_path, mode, stream);
    }
}

ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_headless_main(int argc, wchar_t** argv)
{
    bind_console_stream(STD_INPUT_HANDLE, stdin, "CONIN$", "r");
    bind_console_stream(STD_OUTPUT_HANDLE, stdout, "CONOUT$", "w");
    bind_console_stream(STD_ERROR_HANDLE, stderr, "CONOUT$", "w");

    if (argc <= 0 || argv == NULL) {
        static wchar_t default_prog[] = L"ESNetauth_Pro";
        wchar_t* fallback[2] = {default_prog, NULL};
        return na_console_main(1, fallback);
    }

    if (argc >= 2 && argv[1] != NULL && _wcsicmp(argv[1], L"--headless") == 0) {
        wchar_t** forwarded = malloc((size_t)argc * sizeof(wchar_t*));
        if (forwarded == NULL) return 1;
        forwarded[0] = argv[0];
        for (int i = 2; i < argc; ++i) forwarded[i - 1] = argv[i];
        forwarded[argc - 1] = NULL;
        const int rc = na_console_main(argc - 1, forwarded);
        free(forwarded);
        return rc;
    }

    return na_console_main(argc, argv);
}
