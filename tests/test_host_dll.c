#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <io.h>
#include <fcntl.h>

#include "test.h"

#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

typedef int (__cdecl *fn_host_start)(const wchar_t*, const wchar_t*);
typedef void (__cdecl *fn_host_stop)(void);
typedef int (__cdecl *fn_host_stop_timeout)(uint32_t);
typedef int (__cdecl *fn_host_int)(void);
typedef size_t (__cdecl *fn_host_copy_err)(char*, size_t);
typedef const char* (__cdecl *fn_host_str)(void);
typedef int (__cdecl *fn_headless_main)(int, wchar_t**);

static fn_host_str get_token;
static const char* override_token;

struct host_api {
    HMODULE dll;
    fn_host_start start;
    fn_host_stop stop;
    fn_host_stop_timeout stop_timeout;
    fn_host_int is_running;
    fn_host_int exit_requested;
    fn_host_int port;
    fn_host_copy_err copy_last_error;
    fn_host_str last_error;
    fn_headless_main headless_main;
};

static struct host_api load_host_dll(void)
{
    struct host_api api = {0};
    api.dll = LoadLibraryW(L"ESNetauthProHost.dll");
    CHECK(api.dll != NULL);
    union { FARPROC raw; fn_host_start fn; } p_start = { GetProcAddress(api.dll, "esnetauth_host_start") };
    union { FARPROC raw; fn_host_stop fn; } p_stop = { GetProcAddress(api.dll, "esnetauth_host_stop") };
    union { FARPROC raw; fn_host_stop_timeout fn; } p_stop_to = { GetProcAddress(api.dll, "esnetauth_host_stop_timeout") };
    union { FARPROC raw; fn_host_int fn; } p_running = { GetProcAddress(api.dll, "esnetauth_host_is_running") };
    union { FARPROC raw; fn_host_int fn; } p_exit = { GetProcAddress(api.dll, "esnetauth_host_exit_requested") };
    union { FARPROC raw; fn_host_int fn; } p_port = { GetProcAddress(api.dll, "esnetauth_host_port") };
    union { FARPROC raw; fn_host_copy_err fn; } p_copy_err = { GetProcAddress(api.dll, "esnetauth_host_copy_last_error") };
    union { FARPROC raw; fn_host_str fn; } p_err = { GetProcAddress(api.dll, "esnetauth_host_last_error") };
    union { FARPROC raw; fn_headless_main fn; } p_headless = { GetProcAddress(api.dll, "esnetauth_headless_main") };
    api.start = p_start.fn;
    api.stop = p_stop.fn;
    api.stop_timeout = p_stop_to.fn;
    api.is_running = p_running.fn;
    api.exit_requested = p_exit.fn;
    api.port = p_port.fn;
    union { FARPROC raw; fn_host_str fn; } p_token = { GetProcAddress(api.dll, "esnetauth_host_token") };
    get_token = p_token.fn;
    api.copy_last_error = p_copy_err.fn;
    api.last_error = p_err.fn;
    api.headless_main = p_headless.fn;
    CHECK(api.start != NULL);
    CHECK(api.stop != NULL);
    CHECK(api.stop_timeout != NULL);
    CHECK(api.is_running != NULL);
    CHECK(api.exit_requested != NULL);
    CHECK(api.port != NULL);
    CHECK(api.copy_last_error != NULL);
    CHECK(api.last_error != NULL);
    CHECK(api.headless_main != NULL);
    return api;
}

static bool is_valid_utf8(const char* s)
{
    const unsigned char* p = (const unsigned char*)s;
    while (*p != '\0') {
        if (*p < 0x80u) {
            ++p;
        } else if ((*p & 0xE0u) == 0xC0u) {
            if ((p[1] & 0xC0u) != 0x80u) return false;
            p += 2;
        } else if ((*p & 0xF0u) == 0xE0u) {
            if ((p[1] & 0xC0u) != 0x80u || (p[2] & 0xC0u) != 0x80u) return false;
            p += 3;
        } else if ((*p & 0xF8u) == 0xF0u) {
            if ((p[1] & 0xC0u) != 0x80u || (p[2] & 0xC0u) != 0x80u || (p[3] & 0xC0u) != 0x80u) return false;
            p += 4;
        } else {
            return false;
        }
    }
    return true;
}

static int http_call(int port, const char* method, const char* path, const char* body, char* out, size_t cap)
{
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(s != INVALID_SOCKET);
    DWORD timeout = 3000;
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&timeout, sizeof(timeout));
    setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, (const char*)&timeout, sizeof(timeout));

    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = htons((uint16_t)port);
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    CHECK(connect(s, (struct sockaddr*)&addr, sizeof(addr)) == 0);

    char req[1024], header[128] = "";
    const char* token = override_token != NULL ? override_token : (get_token ? get_token() : "");
    if (token[0]) snprintf(header, sizeof header, "X-ESNetauth-Token: %s\r\n", token);
    int n = 0;
    if (body != NULL) {
        n = snprintf(req, sizeof(req),
                     "%s %s HTTP/1.1\r\nHost: 127.0.0.1:%d\r\n%sContent-Type: application/json\r\n"
                     "Content-Length: %zu\r\nConnection: close\r\n\r\n%s",
                     method, path, port, header, strlen(body), body);
    } else {
        n = snprintf(req, sizeof(req),
                     "%s %s HTTP/1.1\r\nHost: 127.0.0.1:%d\r\n%sConnection: close\r\n\r\n",
                     method, path, port, header);
    }
    CHECK(n > 0 && n < (int)sizeof(req));
    CHECK(send(s, req, n, 0) == n);

    size_t total = 0;
    while (total + 1 < cap) {
        const int r = recv(s, out + total, (int)(cap - total - 1), 0);
        if (r <= 0) break;
        total += (size_t)r;
    }
    out[total] = '\0';
    closesocket(s);

    int status = 0;
    CHECK(sscanf(out, "HTTP/1.%*d %d", &status) == 1);
    return status;
}

static uint16_t pick_free_port(void)
{
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(s != INVALID_SOCKET);
    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = 0;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    CHECK(bind(s, (struct sockaddr*)&addr, sizeof(addr)) == 0);
    int len = sizeof(addr);
    CHECK(getsockname(s, (struct sockaddr*)&addr, &len) == 0);
    const uint16_t port = ntohs(addr.sin_port);
    closesocket(s);
    CHECK(port > 0);
    return port;
}

static void write_file_utf8(const wchar_t* path, const char* content)
{
    FILE* f = _wfopen(path, L"wb");
    CHECK(f != NULL);
    const size_t len = strlen(content);
    CHECK(fwrite(content, 1, len, f) == len);
    fclose(f);
}

static void read_file_utf8(const wchar_t* path, char* out, size_t cap)
{
    CHECK(cap > 0);
    out[0] = '\0';
    FILE* f = _wfopen(path, L"rb");
    if (f == NULL) return;
    const size_t n = fread(out, 1, cap - 1, f);
    out[n] = '\0';
    fclose(f);
}

static void make_temp_dir(wchar_t out[MAX_PATH], const wchar_t* suffix)
{
    wchar_t base[MAX_PATH];
    const DWORD n = GetTempPathW(MAX_PATH, base);
    CHECK(n > 0 && n < MAX_PATH);
    swprintf(out, MAX_PATH, L"%lsesnetauth-host-test-%ls-%lu", base, suffix, (unsigned long)GetCurrentProcessId());
    CreateDirectoryW(out, NULL);
}

static void cleanup_temp_dir(const wchar_t* dir)
{
    static const wchar_t* const files[] = {
        L"config.json", L"sessions.json", L"proxy.json", L"bypass_processes.txt", L"rules.txt", L"wifi.json",
        L"session.json", L"session-wifi.json", L"netauth.log", L"netauth.log.1",
        L"stdout.txt", L"stderr.txt"
    };
    wchar_t p[MAX_PATH];
    for (size_t i = 0; i < sizeof(files) / sizeof(*files); ++i) {
        swprintf(p, MAX_PATH, L"%ls\\%ls", dir, files[i]);
        DeleteFileW(p);
    }
    RemoveDirectoryW(dir);
}

static int run_headless_captured(struct host_api* api, const wchar_t* dir,
                                 int argc, wchar_t** argv,
                                 char* out_buf, size_t out_cap,
                                 char* err_buf, size_t err_cap)
{
    wchar_t out_path[MAX_PATH], err_path[MAX_PATH];
    swprintf(out_path, MAX_PATH, L"%ls\\stdout.txt", dir);
    swprintf(err_path, MAX_PATH, L"%ls\\stderr.txt", dir);

    fflush(stdout);
    fflush(stderr);

    const int saved_out_fd = _dup(1);
    const int saved_err_fd = _dup(2);
    const HANDLE saved_out_h = GetStdHandle(STD_OUTPUT_HANDLE);
    const HANDLE saved_err_h = GetStdHandle(STD_ERROR_HANDLE);

    FILE* fout = _wfopen(out_path, L"wb");
    FILE* ferr = _wfopen(err_path, L"wb");
    CHECK(fout != NULL && ferr != NULL);

    CHECK(_dup2(_fileno(fout), 1) == 0);
    CHECK(_dup2(_fileno(ferr), 2) == 0);
    SetStdHandle(STD_OUTPUT_HANDLE, (HANDLE)_get_osfhandle(1));
    SetStdHandle(STD_ERROR_HANDLE, (HANDLE)_get_osfhandle(2));
    fclose(fout);
    fclose(ferr);

    const int rc = api->headless_main(argc, argv);
    fflush(stdout);
    fflush(stderr);

    CHECK(_dup2(saved_out_fd, 1) == 0);
    CHECK(_dup2(saved_err_fd, 2) == 0);
    SetStdHandle(STD_OUTPUT_HANDLE, saved_out_h);
    SetStdHandle(STD_ERROR_HANDLE, saved_err_h);
    _close(saved_out_fd);
    _close(saved_err_fd);

    read_file_utf8(out_path, out_buf, out_cap);
    read_file_utf8(err_path, err_buf, err_cap);
    return rc;
}

static DWORD WINAPI serve_single_204(LPVOID param)
{
    SOCKET listener = (SOCKET)(uintptr_t)param;
    SOCKET client = accept(listener, NULL, NULL);
    if (client != INVALID_SOCKET) {
        char req[512];
        (void)recv(client, req, sizeof(req), 0);
        static const char resp[] = "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        (void)send(client, resp, (int)(sizeof(resp) - 1), 0);
        closesocket(client);
    }
    closesocket(listener);
    return 0;
}

static void check_last_error_copy(struct host_api* api)
{
    const size_t full_len = api->copy_last_error(NULL, 0);
    CHECK(full_len > 0);
    char err_buf[600] = {0};
    CHECK(api->copy_last_error(err_buf, sizeof(err_buf)) == full_len);
    CHECK(strlen(err_buf) == full_len && strcmp(err_buf, api->last_error()) == 0);
    CHECK(is_valid_utf8(err_buf));

    /* Truncated copies must always stay NUL-terminated and valid UTF-8. */
    static const size_t caps[] = {1, 2, 5, 16, 17, 32};
    for (size_t i = 0; i < sizeof(caps) / sizeof(*caps); ++i) {
        char small[64];
        memset(small, 0x7F, sizeof(small));
        CHECK(api->copy_last_error(small, caps[i]) == full_len);
        CHECK(memchr(small, '\0', caps[i]) != NULL);
        CHECK(is_valid_utf8(small));
    }
}

static void test_lifecycle_restart(struct host_api* api)
{
    wchar_t dir[MAX_PATH], cfg_path[MAX_PATH];
    make_temp_dir(dir, L"restart");
    swprintf(cfg_path, MAX_PATH, L"%ls\\config.json", dir);

    char previous[65] = "";
    for (int round = 0; round < 2; ++round) {
        const uint16_t port = pick_free_port();
        char cfg[160];
        snprintf(cfg, sizeof(cfg), "{\"web_port\":%u,\"enabled\":false,\"log_lv\":0}\n", (unsigned)port);
        write_file_utf8(cfg_path, cfg);

        CHECK(api->is_running() == 0);
        CHECK(api->start(cfg_path, L"http://127.0.0.1:1/") == 0);
        CHECK(api->is_running() == 1);
        CHECK(api->port() == (int)port);
        CHECK(api->exit_requested() == 0);

        /* Starting twice while running must fail cleanly without disturbing the running host. */
        CHECK(api->start(cfg_path, L"http://127.0.0.1:1/") != 0);
        check_last_error_copy(api);
        CHECK(api->is_running() == 1);

        char resp[4096];
        override_token = previous;
        CHECK(http_call((int)port, "GET", "/api/status/sys", NULL, resp, sizeof(resp)) == 403);
        CHECK(http_call((int)port, "POST", "/api/shutdown", "{}", resp, sizeof(resp)) == 403);
        override_token = NULL;
        CHECK(get_token && strlen(get_token()) == 64 && strcmp(get_token(), previous) != 0);
        strcpy(previous, get_token());
        CHECK(http_call((int)port, "GET", "/api/status/sys", NULL, resp, sizeof(resp)) == 200);
        CHECK(strstr(resp, "\"version\"") != NULL);
        CHECK(http_call((int)port, "GET", "/api/links", NULL, resp, sizeof(resp)) == 200);
        CHECK(strstr(resp, "\"links\":[]") && strstr(resp, "\"weight_mode\":\"auto\""));
        CHECK(http_call((int)port, "POST", "/api/links/command", "{\"id\":\"absent\",\"command\":\"connect\"}", resp, sizeof(resp)) == 404);

        if (round == 0) {
            CHECK(api->stop_timeout(5000) == 1);
        } else {
            api->stop();
        }
        CHECK(api->is_running() == 0);
        CHECK(api->port() == 0 && !get_token()[0]);
        CHECK(api->exit_requested() == 0);
    }

    /* Idempotent extra stop / stop_timeout must be safe. */
    CHECK(api->stop_timeout(100) == 1);
    api->stop();
    cleanup_temp_dir(dir);
}

static void test_shutdown_no_exit(struct host_api* api)
{
    wchar_t dir[MAX_PATH], cfg_path[MAX_PATH];
    make_temp_dir(dir, L"shutdown");
    swprintf(cfg_path, MAX_PATH, L"%ls\\config.json", dir);

    const uint16_t port = pick_free_port();
    char cfg[160];
    snprintf(cfg, sizeof(cfg), "{\"web_port\":%u,\"enabled\":false,\"log_lv\":0}\n", (unsigned)port);
    write_file_utf8(cfg_path, cfg);

    CHECK(api->start(cfg_path, L"http://127.0.0.1:1/") == 0);
    CHECK(api->is_running() == 1);

    char resp[4096];
    CHECK(http_call((int)port, "POST", "/api/shutdown", "{\"exit\":false}", resp, sizeof(resp)) == 202);

    bool done = false;
    for (int i = 0; i < 40; ++i) {
        Sleep(50);
        CHECK(http_call((int)port, "GET", "/api/shutdown/status", NULL, resp, sizeof(resp)) == 200);
        if (strstr(resp, "\"state\":\"done\"") != NULL) {
            done = true;
            break;
        }
    }
    CHECK(done);
    CHECK(api->exit_requested() == 0);

    /* Confirm exit: must set exit_requested and stop worker thread WITHOUT calling ExitProcess. */
    CHECK(http_call((int)port, "POST", "/api/shutdown", "{\"exit\":true}", resp, sizeof(resp)) == 200);
    CHECK(strstr(resp, "\"exit_requested\":true") != NULL);

    for (int i = 0; i < 40 && api->is_running() != 0; ++i) {
        Sleep(50);
    }
    CHECK(api->exit_requested() == 1);
    CHECK(api->is_running() == 0);
    CHECK(api->port() == 0);

    /* Restarting directly after exit_requested without calling stop() must reap finished thread and reset state. */
    CHECK(api->start(cfg_path, L"http://127.0.0.1:1/") == 0);
    CHECK(api->is_running() == 1);
    CHECK(api->exit_requested() == 0);
    CHECK(api->port() == (int)port);
    CHECK(http_call((int)port, "GET", "/api/status/sys", NULL, resp, sizeof(resp)) == 200);

    api->stop();
    CHECK(api->is_running() == 0);
    CHECK(api->port() == 0);
    CHECK(api->exit_requested() == 0);
    cleanup_temp_dir(dir);
}

static void test_headless_cli(struct host_api* api)
{
    wchar_t dir[MAX_PATH], cfg_path[MAX_PATH];
    make_temp_dir(dir, L"headless");
    swprintf(cfg_path, MAX_PATH, L"%ls\\config.json", dir);
    write_file_utf8(cfg_path, "{}\n");

    wchar_t prog[] = L"ESNetauth_Pro";
    wchar_t flag_headless[] = L"--headless";
    wchar_t flag_help[] = L"--help";
    wchar_t flag_help_upper[] = L"--HELP";
    wchar_t flag_check[] = L"--check-config";
    wchar_t flag_check_upper[] = L"--CHECK-CONFIG";
    wchar_t cmd_once_upper[] = L"ONCE";
    wchar_t flag_probe[] = L"--probe-url";

    char out_buf[4096], err_buf[4096];

    wchar_t* argv_help[] = {prog, flag_headless, flag_help, NULL};
    CHECK(run_headless_captured(api, dir, 3, argv_help, out_buf, sizeof(out_buf), err_buf, sizeof(err_buf)) == 0);
    CHECK(strstr(out_buf, "Usage:") != NULL);
    CHECK(strstr(out_buf, "--headless") != NULL);

    wchar_t* argv_help_upper[] = {prog, flag_headless, flag_help_upper, NULL};
    CHECK(run_headless_captured(api, dir, 3, argv_help_upper, out_buf, sizeof(out_buf), err_buf, sizeof(err_buf)) == 0);
    CHECK(strstr(out_buf, "Usage:") != NULL);

    wchar_t* argv_check[] = {prog, flag_headless, flag_check_upper, cfg_path, NULL};
    CHECK(run_headless_captured(api, dir, 4, argv_check, out_buf, sizeof(out_buf), err_buf, sizeof(err_buf)) == 0);
    CHECK(strstr(out_buf, "Configuration OK") != NULL);

    wchar_t* argv_bad[] = {prog, flag_headless, flag_check, NULL};
    CHECK(run_headless_captured(api, dir, 3, argv_bad, out_buf, sizeof(out_buf), err_buf, sizeof(err_buf)) == 2);
    CHECK(strstr(err_buf, "Usage:") != NULL);

    /* Test `once` (uppercase) against a local loopback HTTP 204 responder. */
    SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(listener != INVALID_SOCKET);
    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = 0;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    CHECK(bind(listener, (struct sockaddr*)&addr, sizeof(addr)) == 0);
    CHECK(listen(listener, 1) == 0);
    int len = sizeof(addr);
    CHECK(getsockname(listener, (struct sockaddr*)&addr, &len) == 0);
    const uint16_t stub_port = ntohs(addr.sin_port);

    HANDLE stub_thread = CreateThread(NULL, 0, serve_single_204, (LPVOID)(uintptr_t)listener, 0, NULL);
    CHECK(stub_thread != NULL);

    wchar_t probe_url[128];
    swprintf(probe_url, sizeof(probe_url) / sizeof(probe_url[0]), L"http://127.0.0.1:%u/generate_204", (unsigned)stub_port);
    wchar_t* argv_once[] = {prog, flag_headless, cmd_once_upper, flag_probe, probe_url, NULL};
    CHECK(run_headless_captured(api, dir, 5, argv_once, out_buf, sizeof(out_buf), err_buf, sizeof(err_buf)) == 0);
    CHECK(strstr(out_buf, "Internet available (HTTP 204)") != NULL);

    WaitForSingleObject(stub_thread, 3000);
    CloseHandle(stub_thread);

    cleanup_temp_dir(dir);
}

static void test_port_fallback(struct host_api* api)
{
    SOCKET blocker = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(blocker != INVALID_SOCKET);
    const int exclusive = 1;
    CHECK(setsockopt(blocker, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char*)&exclusive, sizeof(exclusive)) == 0);
    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = 0;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    CHECK(bind(blocker, (struct sockaddr*)&addr, sizeof(addr)) == 0);
    CHECK(listen(blocker, 1) == 0);
    int len = sizeof(addr);
    CHECK(getsockname(blocker, (struct sockaddr*)&addr, &len) == 0);
    const uint16_t occupied = ntohs(addr.sin_port);

    wchar_t dir[MAX_PATH], cfg_path[MAX_PATH];
    make_temp_dir(dir, L"fallback");
    swprintf(cfg_path, MAX_PATH, L"%ls\\config.json", dir);
    char cfg[160];
    snprintf(cfg, sizeof(cfg), "{\"revision\":4,\"web_port\":%u,\"enabled\":false,\"log_lv\":0}\n", (unsigned)occupied);
    write_file_utf8(cfg_path, cfg);

    CHECK(api->start(cfg_path, L"http://127.0.0.1:1/") == 0);
    CHECK(api->is_running() == 1 && api->copy_last_error(NULL, 0) == 0);
    const int actual = api->port();
    CHECK(actual > 0 && actual <= UINT16_MAX && actual != (int)occupied);
    CHECK(get_token && strlen(get_token()) == 64);
    char resp[4096];
    override_token = "";
    CHECK(http_call(actual, "GET", "/api/status/sys", NULL, resp, sizeof(resp)) == 403);
    override_token = NULL;
    CHECK(http_call(actual, "GET", "/api/status/sys", NULL, resp, sizeof(resp)) == 200);
    CHECK(api->stop_timeout(5000) == 1);
    CHECK(!api->is_running() && api->port() == 0 && !get_token()[0]);

    /* Neither the startup self-check nor the API requests may reach the existing listener. */
    int listening = 0;
    len = sizeof(listening);
    CHECK(getsockopt(blocker, SOL_SOCKET, SO_ACCEPTCONN, (char*)&listening, &len) == 0 && listening);
    fd_set pending;
    FD_ZERO(&pending);
    FD_SET(blocker, &pending);
    struct timeval immediate = {0};
    CHECK(select(0, &pending, NULL, NULL, &immediate) == 0);
    CHECK(closesocket(blocker) == 0);

    /* The temporary fallback must not overwrite the configured preference. */
    CHECK(api->start(cfg_path, L"http://127.0.0.1:1/") == 0);
    CHECK(api->is_running() == 1);
    CHECK(api->port() == (int)occupied);
    CHECK(http_call(api->port(), "GET", "/api/status/sys", NULL, resp, sizeof(resp)) == 200);

    /* Match the GUI-only port patch on a fresh profile with no credentials. */
    const uint16_t target = pick_free_port();
    char patch[180];
    snprintf(patch, sizeof(patch), "{\"revision\":4,\"account_id\":\"acc-1\","
             "\"set\":{\"web_port\":%u},\"password_action\":\"keep\"}", (unsigned)target);
    CHECK(http_call(api->port(), "POST", "/api/v2/config", patch, resp, sizeof(resp)) == 200);
    CHECK(api->port() == (int)occupied);
    CHECK(http_call(api->port(), "POST", "/api/applyConfigs", "{\"apply\":true}", resp, sizeof(resp)) == 204);
    for (int i = 0; i < 100 && api->port() == (int)occupied; ++i) Sleep(20);
    CHECK(api->port() == (int)target);
    CHECK(http_call(api->port(), "GET", "/api/status/sys", NULL, resp, sizeof(resp)) == 200);
    CHECK(strstr(resp, "\"active_revision\":5") != NULL);
    api->stop();
    CHECK(api->is_running() == 0);

    cleanup_temp_dir(dir);
}

int main(int argc, char** argv)
{
    CHECK(argc == 2);
    WSADATA wsa;
    CHECK(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    struct host_api api = load_host_dll();

    if (strcmp(argv[1], "lifecycle_restart") == 0) test_lifecycle_restart(&api);
    else if (strcmp(argv[1], "shutdown_no_exit") == 0) test_shutdown_no_exit(&api);
    else if (strcmp(argv[1], "headless_cli") == 0) test_headless_cli(&api);
    else if (strcmp(argv[1], "port_fallback") == 0) test_port_fallback(&api);
    else CHECK(0);

    FreeLibrary(api.dll);
    WSACleanup();
    return EXIT_SUCCESS;
}
