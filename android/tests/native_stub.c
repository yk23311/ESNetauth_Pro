/* All socket calls, time, file access and transport callbacks are simulated. */
#include "session/engine.h"
#include "platform_if/platform.h"
#include <assert.h>
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/types.h>

enum { AF_UNSPEC, AF_INET, IPPROTO_IP, SOCK_STREAM, SOCK_DGRAM, SOCK_CLOEXEC,
       SOCK_NONBLOCK, MSG_NOSIGNAL, POLLOUT };
#define IP_UNICAST_IF 1
struct sockaddr { int unused; };
struct sockaddr_in { int sin_family, sin_addr; };
struct addrinfo { int ai_family, ai_socktype, ai_protocol, ai_addrlen;
                  struct sockaddr *ai_addr; struct addrinfo *ai_next; };
struct na_pf_tcp { int fd; };
struct client {
    uint64_t tick_deadline;
    struct na_config config;
    na_engine_t engine;
    bool startup_cleanup;
    char *session_path;
};
typedef intptr_t jlong;
static bool source_bind_failed;
static int bind_result, closes, sends, connects, sockets;
static uint64_t tick;
static uint32_t post_budget;

uint64_t na_pf_monotonic_ms(void) { return tick; }
static uint32_t htonl(uint32_t n) { return n; }
static int setsockopt(int fd, int proto, int type, const void *v, size_t n) { return 0; }
static int inet_pton(int af, const char *p, void *v) { return 1; }
static int bind(int fd, const struct sockaddr *s, size_t n) { return bind_result; }
static void close(int fd) { ++closes; }
static int socket(int family, int flags, int protocol) { return ++sockets; }
static void na_android_log(int level, const char *text) {}
static struct addrinfo *resolve(const char *host, uint16_t port, int af, int type, uint64_t deadline)
{
    static struct addrinfo addr;
    addr.ai_socktype = type;
    return &addr;
}
static void freeaddrinfo(struct addrinfo *addr) {}
static int wait_for(int fd, int what, uint64_t deadline) { return 0; }
static bool connect_by(int fd, const struct addrinfo *addr, uint64_t deadline) { ++connects; return true; }
static int sendto(int fd, const void *p, size_t n, int flags, const struct sockaddr *a, int len)
{
    ++sends;
    return (int)n;
}
static na_http_io_t fake_post(void *ctx, const na_http_request_t *q, na_http_response_t *out)
{
    post_budget = q->timeout_ms;
    tick += post_budget;
    return NA_HTTP_RECEIVED;
}
const na_transport_t na_default_transport = {.post = fake_post};
void na_engine_command(na_engine_t *e, na_command_t command) { e->pending = command; }
bool na_pf_file_info(const char *path, uint64_t *n, uint64_t *mtime) { return true; }
bool na_pf_file_read(const char *path, size_t limit, char **out, size_t *len)
{
    /* Supply the candidate JSON from memory. */
    *len = strlen(path);
    *out = malloc(*len + 1);
    memcpy(*out, path, *len + 1);
    return true;
}
bool na_pf_random(void *data, size_t len) { return false; }
bool na_pf_file_replace_private(const char *path, const void *data, size_t len) { return false; }
na_pf_replace_t na_pf_file_replace_if(const char *p, const void *d, size_t n, const void *b, size_t bn)
{
    return NA_PF_FILE_ERROR;
}
#ifdef _WIN32
bool na_pf_file_protect(const char *path) { return true; }
#endif
bool na_engine_restore_session(na_engine_t *e, bool manual, na_session_t *s) { return true; }
bool na_exchange_term_confirmed(na_exchange_t reply) { return true; }
na_exchange_t na_engine_force_logout(na_engine_t *e, const na_session_t *s) { return (na_exchange_t){0}; }

#include "tested_functions.inc"

int main(void)
{
    struct na_config config;
    char err[192], json[512], too_long[257];
    memset(too_long, 'x', 256);
    too_long[256] = '\0';
    assert(!na_config_load("{\"portal\":\"http://invalid.test\"}", &config, err, sizeof(err)));
    assert(strstr(err, "portal") != NULL);
    snprintf(json, sizeof(json), "{\"username\":\"%s\"}", too_long);
    assert(!na_config_load(json, &config, err, sizeof(err)) && strstr(err, "username") != NULL);
    snprintf(json, sizeof(json), "{\"password\":\"%s\"}", too_long);
    assert(!na_config_load(json, &config, err, sizeof(err)) && strstr(err, "password") != NULL);
    assert(na_config_load("{\"client_id\":\"test\",\"auto_auth\":false}", &config, err, sizeof(err)));
    assert(!config.auto_auth);

    bind_result = -1;
    assert(na_pf_tcp_connect_from("test", 1, "192.0.2.1", 5, 20) == NULL);
    assert(na_android_bind_failed() && connects == 0 && closes == 1);
    source_bind_failed = false;
    assert(!na_pf_udp_send("test", 1, "192.0.2.1", 5, "x", 1, 20));
    assert(na_android_bind_failed() && sends == 0 && closes == 2);
    bind_result = 0;
    assert(!na_pf_udp_send("test", 1, "192.0.2.1", 5, "x", 1, 20) && sockets == 2);
    source_bind_failed = false;
    assert(na_pf_udp_send("test", 1, "192.0.2.2", 5, "x", 1, 20) && sends == 1);
    na_pf_tcp_t *tcp = na_pf_tcp_connect_from("test", 1, "192.0.2.2", 5, 20);
    assert(tcp && connects == 1);
    free(tcp);

    struct client client = {.tick_deadline = 100};
    na_http_request_t request = {.interface_index = 5, .source_ipv4 = "192.0.2.2",
                                 .timeout_ms = 100, .algo_id = NA_DYNAMIC_INIT_ID};
    tick = 20;
    assert(post(&client, &request, NULL) == NA_HTTP_RECEIVED);
    assert(post_budget == 40 && client.tick_deadline == 100);
    request.body_len = 1;
    assert(post(&client, &request, NULL) == NA_HTTP_RECEIVED && post_budget == 40);
    assert(post(&client, &request, NULL) == NA_HTTP_TIMEOUT && tick == 100);
    client.engine.pending = NA_COMMAND_DISCONNECT;
    client.engine.flow.timeout_ms = 300000;
    assert(tick_deadline(&client.engine) == tick + 2000);
    client.engine.flow.timeout_ms = 1000;
    assert(tick_deadline(&client.engine) == tick + 1000);

    for (int i = 0; i < 4; ++i) {
        client.config.enabled = (i & 1) != 0;
        client.config.auto_auth = (i & 2) != 0;
        startup_cleanup(&client);
        assert(client.engine.pending == (i == 3 ? NA_COMMAND_CONNECT : NA_COMMAND_NONE));
        for (int cmd = NA_COMMAND_CONNECT; cmd <= NA_COMMAND_REAUTH; ++cmd) {
            client.engine.pending = NA_COMMAND_NONE;
            command((intptr_t)&client, (na_command_t)cmd);
            const bool allowed = client.config.enabled || cmd == NA_COMMAND_DISCONNECT;
            assert(client.engine.pending == (allowed ? (na_command_t)cmd : NA_COMMAND_NONE));
        }
    }
    return 0;
}
