#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <shellapi.h>

#ifndef LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR
#define LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR 0x00000100
#endif
#ifndef LOAD_LIBRARY_SEARCH_SYSTEM32
#define LOAD_LIBRARY_SEARCH_SYSTEM32 0x00000800
#endif

#include "mihomo_dll.h"
#include "test.h"

#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

struct mihomo_api {
    HMODULE dll;
    mihomo_set_log_file_fn set_log_file;
    mihomo_start_fn start;
    mihomo_stop_fn stop;
    mihomo_is_running_fn is_running;
    mihomo_copy_last_error_fn copy_last_error;
    mihomo_last_error_fn last_error;
    mihomo_version_fn version;
};

static bool file_exists_w(const wchar_t* path)
{
    if (path == NULL || path[0] == L'\0') return false;
    DWORD attrs = GetFileAttributesW(path);
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

static bool is_elevated_process(void)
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

static struct mihomo_api load_mihomo_dll_w(const wchar_t* dll_path)
{
    struct mihomo_api api = {0};
    const DWORD need = GetFullPathNameW(dll_path, 0, NULL, NULL);
    CHECK(need > 0);
    wchar_t* full_w = (wchar_t*)malloc((size_t)need * sizeof(wchar_t));
    CHECK(full_w != NULL);
    const DWORD got = GetFullPathNameW(dll_path, need, full_w, NULL);
    CHECK(got > 0 && got < need);

    api.dll = LoadLibraryExW(full_w, NULL,
                             LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    free(full_w);
    CHECK(api.dll != NULL);

    union { FARPROC raw; mihomo_set_log_file_fn fn; } p_log = { GetProcAddress(api.dll, "mihomo_set_log_file") };
    union { FARPROC raw; mihomo_start_fn fn; } p_start = { GetProcAddress(api.dll, "mihomo_start") };
    union { FARPROC raw; mihomo_stop_fn fn; } p_stop = { GetProcAddress(api.dll, "mihomo_stop") };
    union { FARPROC raw; mihomo_is_running_fn fn; } p_running = { GetProcAddress(api.dll, "mihomo_is_running") };
    union { FARPROC raw; mihomo_copy_last_error_fn fn; } p_copy_err = { GetProcAddress(api.dll, "mihomo_copy_last_error") };
    union { FARPROC raw; mihomo_last_error_fn fn; } p_last_err = { GetProcAddress(api.dll, "mihomo_last_error") };
    union { FARPROC raw; mihomo_version_fn fn; } p_ver = { GetProcAddress(api.dll, "mihomo_version") };

    api.set_log_file = p_log.fn;
    api.start = p_start.fn;
    api.stop = p_stop.fn;
    api.is_running = p_running.fn;
    api.copy_last_error = p_copy_err.fn;
    api.last_error = p_last_err.fn;
    api.version = p_ver.fn;

    CHECK(api.set_log_file != NULL);
    CHECK(api.start != NULL);
    CHECK(api.stop != NULL);
    CHECK(api.is_running != NULL);
    CHECK(api.copy_last_error != NULL);
    CHECK(api.last_error != NULL);
    CHECK(api.version != NULL);
    return api;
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

static SOCKET occupy_tcp_port(uint16_t port)
{
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(s != INVALID_SOCKET);
    const int exclusive = 1;
    setsockopt(s, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char*)&exclusive, sizeof(exclusive));
    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    CHECK(bind(s, (struct sockaddr*)&addr, sizeof(addr)) == 0);
    CHECK(listen(s, 4) == 0);
    return s;
}

static bool port_is_free(uint16_t port)
{
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) return false;
    const int exclusive = 1;
    setsockopt(s, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char*)&exclusive, sizeof(exclusive));
    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    const bool ok = (bind(s, (struct sockaddr*)&addr, sizeof(addr)) == 0);
    closesocket(s);
    return ok;
}

static bool tcp_connect_ok(uint16_t port)
{
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) return false;
    DWORD timeout = 1500;
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&timeout, sizeof(timeout));
    setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, (const char*)&timeout, sizeof(timeout));
    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    const bool ok = (connect(s, (struct sockaddr*)&addr, sizeof(addr)) == 0);
    closesocket(s);
    return ok;
}

static int http_call(uint16_t port, const char* method, const char* path, const char* secret,
                     const char* body, char* out, size_t cap)
{
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(s != INVALID_SOCKET);
    DWORD timeout = 3000;
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&timeout, sizeof(timeout));
    setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, (const char*)&timeout, sizeof(timeout));

    struct sockaddr_in addr = {0};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    CHECK(connect(s, (struct sockaddr*)&addr, sizeof(addr)) == 0);

    char req[1024];
    int n = 0;
    if (body != NULL) {
        n = snprintf(req, sizeof(req),
                     "%s %s HTTP/1.1\r\nHost: 127.0.0.1:%u\r\nAuthorization: Bearer %s\r\n"
                     "Content-Type: application/json\r\nContent-Length: %zu\r\nConnection: close\r\n\r\n%s",
                     method, path, (unsigned)port, secret, strlen(body), body);
    } else {
        n = snprintf(req, sizeof(req),
                     "%s %s HTTP/1.1\r\nHost: 127.0.0.1:%u\r\nAuthorization: Bearer %s\r\n"
                     "Connection: close\r\n\r\n",
                     method, path, (unsigned)port, secret);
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

static void make_temp_dir_utf8(char* out, size_t cap, const char* suffix)
{
    wchar_t base_w[1024];
    const DWORD n = GetTempPathW((DWORD)(sizeof base_w / sizeof base_w[0]), base_w);
    CHECK(n > 0 && n < (DWORD)(sizeof base_w / sizeof base_w[0]));
    wchar_t dir_w[1024];
    wchar_t suf_w[64];
    MultiByteToWideChar(CP_UTF8, 0, suffix, -1, suf_w, 64);
    swprintf(dir_w, sizeof dir_w / sizeof dir_w[0], L"%lsesnetauth-mihomo-test-%ls-%lu",
             base_w, suf_w, (unsigned long)GetCurrentProcessId());
    CreateDirectoryW(dir_w, NULL);
    int u = WideCharToMultiByte(CP_UTF8, 0, dir_w, -1, out, (int)cap, NULL, NULL);
    CHECK(u > 0);
}

static void write_file_utf8(const char* path, const char* content)
{
    int n = MultiByteToWideChar(CP_UTF8, 0, path, -1, NULL, 0);
    CHECK(n > 0);
    wchar_t* w = malloc((size_t)n * sizeof(wchar_t));
    CHECK(w != NULL);
    MultiByteToWideChar(CP_UTF8, 0, path, -1, w, n);
    FILE* f = _wfopen(w, L"wb");
    free(w);
    CHECK(f != NULL);
    const size_t len = strlen(content);
    CHECK(fwrite(content, 1, len, f) == len);
    fclose(f);
}

static size_t read_file_utf8(const char* path, char* out, size_t cap)
{
    int n = MultiByteToWideChar(CP_UTF8, 0, path, -1, NULL, 0);
    if (n <= 0) return 0;
    wchar_t* w = malloc((size_t)n * sizeof(wchar_t));
    if (w == NULL) return 0;
    MultiByteToWideChar(CP_UTF8, 0, path, -1, w, n);
    FILE* f = _wfopen(w, L"rb");
    free(w);
    if (f == NULL) return 0;
    const size_t got = fread(out, 1, cap - 1, f);
    out[got] = '\0';
    fclose(f);
    return got;
}

static void delete_file_utf8(const char* path)
{
    int n = MultiByteToWideChar(CP_UTF8, 0, path, -1, NULL, 0);
    if (n <= 0) return;
    wchar_t* w = malloc((size_t)n * sizeof(wchar_t));
    if (w == NULL) return;
    MultiByteToWideChar(CP_UTF8, 0, path, -1, w, n);
    DeleteFileW(w);
    free(w);
}

static void remove_dir_utf8(const char* dir)
{
    int n = MultiByteToWideChar(CP_UTF8, 0, dir, -1, NULL, 0);
    if (n <= 0) return;
    wchar_t* w = malloc((size_t)n * sizeof(wchar_t));
    if (w == NULL) return;
    MultiByteToWideChar(CP_UTF8, 0, dir, -1, w, n);
    RemoveDirectoryW(w);
    free(w);
}

static void test_lifecycle_restart(struct mihomo_api* api)
{
    const char* ver = api->version();
    CHECK(ver != NULL && strstr(ver, "v1.19.35") != NULL);
    CHECK(api->is_running() == 0);

    char dir[1024], cfg_path[1200], nodes_path[1200], log_path[1200], log_bak[1200], cache_path[1200];
    make_temp_dir_utf8(dir, sizeof dir, "restart");
    snprintf(cfg_path, sizeof(cfg_path), "%s\\proxy-mihomo.yaml", dir);
    snprintf(nodes_path, sizeof(nodes_path), "%s\\proxy-nodes.yaml", dir);
    snprintf(log_path, sizeof(log_path), "%s\\proxy-mihomo.log", dir);
    snprintf(log_bak, sizeof(log_bak), "%s\\proxy-mihomo.log.1", dir);
    snprintf(cache_path, sizeof(cache_path), "%s\\cache.db", dir);

    /* Minimal local file provider to exercise proxy-providers / proxy-groups cleanup across restarts. */
    write_file_utf8(nodes_path,
                    "proxies:\n"
                    "  - name: local-direct-node\n"
                    "    type: direct\n");

    /* Use ephemeral free ports (never 7899/9099/8888). */
    const uint16_t mixed_port = pick_free_port();
    uint16_t api_port = pick_free_port();
    while (api_port == mixed_port) api_port = pick_free_port();
    const char* secret = "test-dll-secret-1234";

    /* 3 consecutive start -> query API -> stop cycles on the SAME ports.
     * Round 1 also tests 0.0.0.0:<port> controller bind address normalization. */
    for (int round = 0; round < 3; ++round) {
        const char* mode = (round % 2 == 0) ? "rule" : "direct";
        const char* ctrl_host = (round == 1) ? "0.0.0.0" : "127.0.0.1";
        char yaml[2048];
        snprintf(yaml, sizeof(yaml),
                 "mixed-port: %u\n"
                 "allow-lan: false\n"
                 "bind-address: 127.0.0.1\n"
                 "mode: %s\n"
                 "log-level: info\n"
                 "find-process-mode: strict\n"
                 "ipv6: false\n"
                 "external-controller: %s:%u\n"
                 "secret: %s\n"
                 "profile:\n"
                 "  store-selected: true\n"
                 "geo-auto-update: false\n"
                 "proxy-providers:\n"
                 "  sub:\n"
                 "    type: file\n"
                 "    path: ./proxy-nodes.yaml\n"
                 "    health-check:\n"
                 "      enable: false\n"
                 "proxy-groups:\n"
                 "  - name: proxy-select\n"
                 "    type: select\n"
                 "    use: [sub]\n"
                 "    proxies: [DIRECT]\n"
                 "rules:\n"
                 "  - 'PROCESS-NAME,OneThingPcLite.exe,DIRECT'\n"
                 "  - 'PROCESS-NAME-WILDCARD,plugin_*.exe,DIRECT'\n"
                 "  - 'PROCESS-NAME-WILDCARD,worker?.exe,DIRECT'\n"
                 "  - 'PROCESS-NAME,a''b.exe,DIRECT'\n"
                 "  - MATCH,proxy-select\n",
                 (unsigned)mixed_port, mode, ctrl_host, (unsigned)api_port, secret);
        write_file_utf8(cfg_path, yaml);

        CHECK(api->set_log_file(log_path) == 0);
        CHECK(api->is_running() == 0);
        CHECK(api->start(dir, cfg_path) == 0);
        CHECK(api->is_running() == 1);

        /* Verify mixed port accepts TCP connections. */
        CHECK(tcp_connect_ok(mixed_port));

        /* Verify RESTful external-controller API (/version, /proxies, /configs, /rules, PATCH /configs). */
        char resp[8192];
        CHECK(http_call(api_port, "GET", "/version", secret, NULL, resp, sizeof(resp)) == 200);
        CHECK(strstr(resp, "v1.19.35") != NULL);
        CHECK(strstr(resp, "\"meta\":true") != NULL);

        CHECK(http_call(api_port, "GET", "/rules", secret, NULL, resp, sizeof(resp)) == 200);
        const char* r_ot = strstr(resp, "\"type\":\"ProcessName\",\"payload\":\"OneThingPcLite.exe\",\"proxy\":\"DIRECT\"");
        const char* r_wc = strstr(resp, "\"type\":\"ProcessNameWildcard\",\"payload\":\"plugin_*.exe\",\"proxy\":\"DIRECT\"");
        const char* r_q = strstr(resp, "\"type\":\"ProcessNameWildcard\",\"payload\":\"worker?.exe\",\"proxy\":\"DIRECT\"");
        const char* r_qt = strstr(resp, "\"type\":\"ProcessName\",\"payload\":\"a'b.exe\",\"proxy\":\"DIRECT\"");
        const char* r_match = strstr(resp, "\"type\":\"Match\"");
        if (r_ot == NULL || r_wc == NULL || r_q == NULL || r_qt == NULL || r_match == NULL) {
            fprintf(stderr, "unexpected /rules response: %s\n", resp);
        }
        CHECK(r_ot != NULL && r_wc != NULL && r_q != NULL && r_qt != NULL && r_match != NULL);
        CHECK(r_ot < r_wc && r_wc < r_q && r_q < r_qt && r_qt < r_match);

        /* Unauthorized request must be rejected with 401. */
        CHECK(http_call(api_port, "GET", "/version", "wrong-secret", NULL, resp, sizeof(resp)) == 401);

        /* Dangerous host-process endpoints must be blocked (403) in in-process DLL mode. */
        CHECK(http_call(api_port, "POST", "/restart", secret, "{}", resp, sizeof(resp)) == 403);
        CHECK(http_call(api_port, "POST", "/upgrade", secret, "{}", resp, sizeof(resp)) == 403);
        CHECK(http_call(api_port, "POST", "/upgrade/geo", secret, "{}", resp, sizeof(resp)) == 403);

        CHECK(http_call(api_port, "GET", "/proxies", secret, NULL, resp, sizeof(resp)) == 200);
        CHECK(strstr(resp, "\"DIRECT\"") != NULL);
        CHECK(strstr(resp, "\"proxy-select\"") != NULL);

        CHECK(http_call(api_port, "GET", "/configs", secret, NULL, resp, sizeof(resp)) == 200);
        CHECK(strstr(resp, mode) != NULL);

        const int patch_rc = http_call(api_port, "PATCH", "/configs", secret, "{\"mode\":\"global\"}",
                                       resp, sizeof(resp));
        CHECK(patch_rc == 204 || patch_rc == 200);
        CHECK(http_call(api_port, "GET", "/configs", secret, NULL, resp, sizeof(resp)) == 200);
        CHECK(strstr(resp, "\"global\"") != NULL);

        /* Stop must succeed, release both ports, and clear running flag. */
        CHECK(api->stop() == 0);
        CHECK(api->is_running() == 0);
        CHECK(api->set_log_file(NULL) == 0);

        CHECK(port_is_free(api_port));
        CHECK(port_is_free(mixed_port));
    }

    /* Idempotent extra stop must succeed cleanly. */
    CHECK(api->stop() == 0);
    CHECK(api->is_running() == 0);

    /* Verify redirected log file actually received mihomo log output. */
    char log_buf[16384] = {0};
    const size_t log_len = read_file_utf8(log_path, log_buf, sizeof(log_buf));
    CHECK(log_len > 0);
    CHECK(strstr(log_buf, "Mihomo") != NULL);

    delete_file_utf8(cfg_path);
    delete_file_utf8(nodes_path);
    delete_file_utf8(log_path);
    delete_file_utf8(log_bak);
    delete_file_utf8(cache_path);
    remove_dir_utf8(dir);
}

static void test_error_handling(struct mihomo_api* api)
{
    char dir[1024], bad_cfg[1200], ok_cfg[1200], conflict_cfg[1200], tun_cfg[1200];
    make_temp_dir_utf8(dir, sizeof dir, "err");
    snprintf(bad_cfg, sizeof(bad_cfg), "%s\\bad.yaml", dir);
    snprintf(ok_cfg, sizeof(ok_cfg), "%s\\ok.yaml", dir);
    snprintf(conflict_cfg, sizeof(conflict_cfg), "%s\\conflict.yaml", dir);
    snprintf(tun_cfg, sizeof(tun_cfg), "%s\\tun.yaml", dir);

    /* 1) Missing config file -> returns non-zero & populates last error. */
    CHECK(api->start(dir, bad_cfg) != 0);
    CHECK(api->is_running() == 0);
    char err_buf[512] = {0};
    const int full_len = api->copy_last_error(NULL, 0);
    CHECK(full_len > 0);
    CHECK(api->copy_last_error(err_buf, (int)sizeof(err_buf)) == full_len);
    CHECK(err_buf[0] != '\0');
    CHECK(strcmp(err_buf, api->last_error()) == 0);

    /* Small capacity truncation must NUL-terminate safely. */
    char tiny[8];
    memset(tiny, 'X', sizeof(tiny));
    CHECK(api->copy_last_error(tiny, (int)sizeof(tiny)) == full_len);
    CHECK(tiny[sizeof(tiny) - 1] == '\0');
    CHECK(strlen(tiny) < sizeof(tiny));

    /* 2) Invalid YAML syntax -> returns non-zero & populates last error. */
    write_file_utf8(bad_cfg, "mixed-port: [not-a-valid-int\n");
    CHECK(api->start(dir, bad_cfg) != 0);
    CHECK(api->is_running() == 0);
    err_buf[0] = '\0';
    CHECK(api->copy_last_error(err_buf, (int)sizeof(err_buf)) > 0);
    CHECK(err_buf[0] != '\0');

    /* 3) Occupied external-controller port -> must fail cleanly (no false positive),
     *    never leave mixed-port bound, and keep is_running() == 0. */
    const uint16_t mixed_port = pick_free_port();
    uint16_t api_port = pick_free_port();
    while (api_port == mixed_port) api_port = pick_free_port();
    char yaml[1024];
    snprintf(yaml, sizeof(yaml),
             "mixed-port: %u\nallow-lan: false\nbind-address: 127.0.0.1\nmode: rule\n"
             "external-controller: 127.0.0.1:%u\nsecret: s1\nprofile:\n  store-selected: false\n"
             "rules:\n  - MATCH,DIRECT\n",
             (unsigned)mixed_port, (unsigned)api_port);
    write_file_utf8(conflict_cfg, yaml);

    SOCKET blocker_api = occupy_tcp_port(api_port);
    CHECK(api->start(dir, conflict_cfg) != 0);
    CHECK(api->is_running() == 0);
    CHECK(port_is_free(mixed_port));
    closesocket(blocker_api);
    CHECK(port_is_free(api_port));

    /* 4) Occupied mixed-port -> must fail cleanly and NOT leak external-controller listener. */
    SOCKET blocker_mixed = occupy_tcp_port(mixed_port);
    CHECK(api->start(dir, conflict_cfg) != 0);
    CHECK(api->is_running() == 0);
    CHECK(port_is_free(api_port));
    closesocket(blocker_mixed);
    CHECK(port_is_free(mixed_port));

    /* 5) TUN requested without elevation -> must fail cleanly instead of returning 0 silently. */
    if (!is_elevated_process()) {
        snprintf(yaml, sizeof(yaml),
                 "mixed-port: %u\nallow-lan: false\nbind-address: 127.0.0.1\nmode: rule\n"
                 "external-controller: 127.0.0.1:%u\nsecret: s1\n"
                 "tun:\n  enable: true\n  stack: system\n"
                 "profile:\n  store-selected: false\n"
                 "rules:\n  - MATCH,DIRECT\n",
                 (unsigned)mixed_port, (unsigned)api_port);
        write_file_utf8(tun_cfg, yaml);
        CHECK(api->start(dir, tun_cfg) != 0);
        CHECK(api->is_running() == 0);
        err_buf[0] = '\0';
        CHECK(api->copy_last_error(err_buf, (int)sizeof(err_buf)) > 0);
        CHECK(strstr(err_buf, "TUN") != NULL);
        CHECK(port_is_free(mixed_port));
        CHECK(port_is_free(api_port));
    }

    /* 6) Double start while running -> fails cleanly without disturbing running instance. */
    snprintf(yaml, sizeof(yaml),
             "mixed-port: %u\nallow-lan: false\nbind-address: 127.0.0.1\nmode: rule\n"
             "external-controller: 127.0.0.1:%u\nsecret: s1\nprofile:\n  store-selected: false\n"
             "rules:\n  - MATCH,DIRECT\n",
             (unsigned)mixed_port, (unsigned)api_port);
    write_file_utf8(ok_cfg, yaml);

    CHECK(api->start(dir, ok_cfg) == 0);
    CHECK(api->is_running() == 1);

    CHECK(api->start(dir, ok_cfg) != 0);
    CHECK(api->is_running() == 1);
    err_buf[0] = '\0';
    CHECK(api->copy_last_error(err_buf, (int)sizeof(err_buf)) > 0);
    CHECK(strstr(err_buf, "already running") != NULL);

    /* Running instance still serves /version after rejected double-start. */
    char resp[4096];
    CHECK(http_call(api_port, "GET", "/version", "s1", NULL, resp, sizeof(resp)) == 200);

    CHECK(api->stop() == 0);
    CHECK(api->is_running() == 0);
    CHECK(port_is_free(mixed_port));
    CHECK(port_is_free(api_port));

    delete_file_utf8(bad_cfg);
    delete_file_utf8(ok_cfg);
    delete_file_utf8(conflict_cfg);
    delete_file_utf8(tun_cfg);
    remove_dir_utf8(dir);
}

int main(int argc, char** argv)
{
    CHECK(argc >= 2);
    int wargc = 0;
    wchar_t** wargv = CommandLineToArgvW(GetCommandLineW(), &wargc);
    CHECK(wargv != NULL && wargc >= 2);

    /* Prefer NA_MIHOMO_DLL_PATH env override when set; otherwise fall back to CLI argv[2]. */
    const wchar_t* env_dll_w = _wgetenv(L"NA_MIHOMO_DLL_PATH");
    const wchar_t* dll_path_w = NULL;
    if (env_dll_w != NULL && env_dll_w[0] != L'\0') {
        dll_path_w = env_dll_w;
    } else if (wargc >= 3 && wargv[2][0] != L'\0') {
        dll_path_w = wargv[2];
    }
    if (dll_path_w == NULL || !file_exists_w(dll_path_w)) {
        fprintf(stderr, "mihomo.dll not found; skipping\n");
        LocalFree(wargv);
        return 77;
    }

    WSADATA wsa;
    CHECK(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    struct mihomo_api api = load_mihomo_dll_w(dll_path_w);
    LocalFree(wargv);

    if (strcmp(argv[1], "lifecycle_restart") == 0) test_lifecycle_restart(&api);
    else if (strcmp(argv[1], "error_handling") == 0) test_error_handling(&api);
    else CHECK(0);

    /* Do not call FreeLibrary on a Go c-shared DLL on Windows; process exit reclaims it cleanly. */
    WSACleanup();
    return EXIT_SUCCESS;
}
