#include "p3_http_client.h"
#include "test.h"

static void echo(const na_http_request_in_t* q, na_http_reply_t* r, void* ctx)
{
    (void)ctx;
    na_http_reply_copy(r, 200, "text/plain", q->body, q->body_len);
}

static void empty(const na_http_request_in_t* q, na_http_reply_t* r, void* ctx)
{
    (void)q;
    (void)ctx;
    na_http_reply_copy(r, 204, "text/plain", "ignored", 7);
}

int main(int argc, char** argv)
{
    CHECK(argc == 2);
    na_http_server_t* server = na_http_server_open(0);
    CHECK(server != NULL && na_http_server_port(server) != 0);
    CHECK(na_http_server_route(server, "POST", "/echo", echo, NULL));
    CHECK(na_http_server_route(server, "GET", "/empty", empty, NULL));
    struct response r;
    const char* name = argv[1];
    if (strcmp(name, "port_commit") == 0) {
        na_http_server_t* owner = na_http_server_open(0);
        CHECK(owner != NULL);
        const uint16_t busy = na_http_server_port(owner);
        const uint16_t original = na_http_server_port(server);
        CHECK(na_http_server_prepare_port(server, busy));
        CHECK(!na_http_server_prepare_port(server, busy));
        na_http_server_cancel_port(server);
        CHECK(na_http_server_port(server) == original && !na_http_server_using_fallback(server));
        CHECK(na_http_server_prepare_port(server, busy));
        na_http_server_commit_port(server);
        const uint16_t actual = na_http_server_port(server);
        CHECK(actual && actual != busy && actual != original && na_http_server_using_fallback(server));
        CHECK(na_http_server_prepare_port(server, actual));
        na_http_server_cancel_port(server);
        CHECK(na_http_server_using_fallback(server));
        CHECK(na_http_server_prepare_port(server, actual));
        na_http_server_commit_port(server);
        CHECK(na_http_server_port(server) == actual && !na_http_server_using_fallback(server));
        p3_exchange(server, "GET /empty HTTP/1.1\r\nHost: localhost\r\n\r\n", &r);
        CHECK(r.status == 204);
        na_http_server_close(owner);
    } else if (strcmp(name, "body") == 0) {
        SOCKET client = p3_client(server);
        p3_send(client, "POST /echo HTTP/1.1\r\nHost: localhost\r\ncontent-len");
        na_http_server_poll(server);
        p3_send(client, "gth: 5\r\n\r\nhe");
        na_http_server_poll(server);
        p3_exchange(server, "GET /empty HTTP/1.1\r\nHost: localhost\r\n\r\n", &r);
        CHECK(r.status == 204);
        p3_send(client, "llo");
        for (unsigned i = 0; i < 8; ++i) na_http_server_poll(server);
        p3_read(client, &r);
        CHECK(r.status == 200 && r.body_len == 5 && memcmp(r.body, "hello", 5) == 0);
    } else if (strcmp(name, "framing") == 0) {
        p3_exchange(server, "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 0\r\ncontent-length: 1\r\n\r\nx", &r);
        CHECK(r.status == 400);
        p3_exchange(server, "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 9999999\r\n\r\n", &r);
        CHECK(r.status == 413);
        p3_exchange(server, "POST /echo HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n", &r);
        CHECK(r.status == 400);
    } else {
        CHECK(strcmp(name, "empty") == 0);
        p3_exchange(server, "GET /empty HTTP/1.1\r\nHost: localhost\r\n\r\n", &r);
        CHECK(r.status == 204 && r.body_len == 0 && strstr(r.wire, "\r\nContent-Length:") == NULL);
        p3_exchange(server, "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n", &r);
        CHECK(r.status == 404);
    }
    na_http_server_close(server);
    return EXIT_SUCCESS;
}
