#ifndef NA_WEBSRV_RUNNER_H
#define NA_WEBSRV_RUNNER_H

#include <stdbool.h>
#include <stdint.h>
#include <wchar.h>

typedef struct {
    const wchar_t* config_path;
    const wchar_t* probe_url;
    /* Optional host-owned 65-byte output buffer, published at on_ready. */
    char* api_token;
    /* Optional manual-reset Win32 HANDLE signaled when the runner should stop. */
    void* stop_event;
    /* Print startup banner, self-check, and bound address to stdout/console. */
    bool verbose_console;
    /* Invoked once initialization succeeds or fails (before entering the main loop). */
    void (*on_ready)(void* ctx, bool ok, uint16_t port, const char* error_message);
    /* Invoked if the bound HTTP port changes after applying config. */
    void (*on_port_changed)(void* ctx, uint16_t port);
    /* Invoked when POST /api/shutdown {exit:true} sets exit_requested. */
    void (*on_exit_requested)(void* ctx);
    void* cb_ctx;
} na_websrv_run_options_t;

/* Runs the full websrv lifecycle (init, self-check, 50ms tick loop, teardown) on the
 * current thread. Never calls ExitProcess. Returns 0 on clean exit, 1 on runtime/init
 * error or unconfirmed logout, 2 on invalid arguments/URL.
 */
int na_websrv_run(const na_websrv_run_options_t* opts);

#endif
