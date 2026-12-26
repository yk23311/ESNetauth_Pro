#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "runner.h"

#include <stdio.h>
#include <wchar.h>

static HANDLE g_stop_event;
static HANDLE g_cleanup_done_event;
static volatile LONG g_handler_closing;
static volatile LONG g_handler_inflight;

static BOOL WINAPI stop_on_signal(DWORD event)
{
    if (event != CTRL_C_EVENT && event != CTRL_BREAK_EVENT &&
        event != CTRL_CLOSE_EVENT && event != CTRL_LOGOFF_EVENT &&
        event != CTRL_SHUTDOWN_EVENT) return FALSE;
    InterlockedIncrement(&g_handler_inflight);
    if (InterlockedCompareExchange(&g_handler_closing, 0, 0) == 0) {
        HANDLE stop_ev = g_stop_event;
        if (stop_ev != NULL) SetEvent(stop_ev);
        if (event == CTRL_CLOSE_EVENT || event == CTRL_LOGOFF_EVENT ||
            event == CTRL_SHUTDOWN_EVENT) {
            HANDLE done_ev = g_cleanup_done_event;
            if (done_ev != NULL) (void)WaitForSingleObject(done_ev, 4500);
        }
    }
    InterlockedDecrement(&g_handler_inflight);
    return TRUE;
}

static void usage(FILE* out)
{
    fputs("Usage: ESNetauth_Pro_web [<config>] [--probe-url <http-url>]\n"
          "Defaults: ./config.json, http://localhost:8888 (API only). Ctrl+C stops the service.\n", out);
}

int wmain(int argc, wchar_t** argv)
{
    if (argc == 2 && wcscmp(argv[1], L"--help") == 0) {
        usage(stdout);
        return 0;
    }
    const wchar_t* config = NULL;
    const wchar_t* probe = NULL;
    for (int i = 1; i < argc; ++i) {
        if (wcscmp(argv[i], L"--probe-url") == 0 && probe == NULL && i + 1 < argc) probe = argv[++i];
        else if (config == NULL && argv[i][0] != L'-') config = argv[i];
        else {
            usage(stderr);
            return 2;
        }
    }

    InterlockedExchange(&g_handler_closing, 0);
    InterlockedExchange(&g_handler_inflight, 0);
    g_stop_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    g_cleanup_done_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (g_stop_event == NULL || g_cleanup_done_event == NULL) {
        fputs("Could not create shutdown events\n", stderr);
        if (g_stop_event != NULL) CloseHandle(g_stop_event);
        if (g_cleanup_done_event != NULL) CloseHandle(g_cleanup_done_event);
        g_stop_event = NULL;
        g_cleanup_done_event = NULL;
        return 1;
    }

    const bool handler_installed = SetConsoleCtrlHandler(stop_on_signal, TRUE) != 0;
    if (!handler_installed) {
        fputs("Could not install the console stop handler\n", stderr);
        CloseHandle(g_stop_event);
        CloseHandle(g_cleanup_done_event);
        g_stop_event = NULL;
        g_cleanup_done_event = NULL;
        return 1;
    }

    const na_websrv_run_options_t opts = {
        .config_path = config,
        .probe_url = probe,
        .stop_event = g_stop_event,
        .verbose_console = true
    };
    const int result = na_websrv_run(&opts);

    SetEvent(g_cleanup_done_event);
    InterlockedExchange(&g_handler_closing, 1);
    SetConsoleCtrlHandler(stop_on_signal, FALSE);
    while (InterlockedCompareExchange(&g_handler_inflight, 0, 0) != 0) {
        Sleep(1);
    }
    CloseHandle(g_stop_event);
    CloseHandle(g_cleanup_done_event);
    g_stop_event = NULL;
    g_cleanup_done_event = NULL;
    return result;
}
