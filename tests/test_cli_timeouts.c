/* Exercise the real argument parser and probe path with an in-memory transport. */
#include "session/engine.h"
#include "test.h"

static uint32_t observed;
static na_http_io_t mock_get(void* ctx, const na_url_t* url, uint32_t timeout, na_http_get_response_t* r)
{
    (void)ctx;
    CHECK(!strcmp(url->host, "127.0.0.1"));
    observed = timeout;
    r->status = 204;
    return NA_HTTP_RECEIVED;
}
static const na_transport_t mock_transport = {.get = mock_get};
#define na_default_transport mock_transport
#include "../src/apps/console/console_cli.c"

int main(void)
{
    wchar_t* argv[] = {L"console", L"once", L"--probe-url", L"http://127.0.0.1/", NULL};
    CHECK(na_console_main(4, argv) == 0 && observed == 7000);
    struct na_config cfg;
    na_config_defaults(&cfg);
    na_flow_t flow = console_flow(&cfg);
    CHECK(flow.probe_timeout_ms == 7000 && flow.timeout_ms == 10000);
    cfg.conn_timeout = 2;
    cfg.op_timeout = 17;
    const na_url_t url = {.host = "127.0.0.1", .port = 80, .target = "/"};
    CHECK(probe_once(&cfg, &url) == 0 && observed == 2000);
    flow = console_flow(&cfg);
    CHECK(flow.probe_timeout_ms == observed && flow.timeout_ms == 17000);
    return 0;
}
