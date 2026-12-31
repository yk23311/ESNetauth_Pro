#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "links.h"
#include "crypto/crypto.h"
#include "platform_if/platform.h"
#include "test.h"

/* Exercise the real manager, worker and engine together. The HTTP handlers
   are invoked in process. No listener, adapter discovery or proxy is started. */
static bool present, extra_address, changed_ip, expect_paused;
static long revision;
static volatile LONG now, auth_count, term_count, term_timeout;

static LONG observed(volatile LONG* value)
{
    return InterlockedCompareExchange(value,0,0);
}

static uint64_t clock_ms(void* ctx)
{
    (void)ctx;
    return (uint64_t)observed(&now);
}

static bool inventory(na_adapter_visitor visit, void* ctx)
{
    na_adapter_t adapter = {
        .name="Mock Ethernet", .id="card-42", .type=NA_IF_TYPE_ETHERNET,
        .up=true, .hardware_interface=true, .connector_present=true, .speed_mbps=100,
        .link={.ipv4="192.0.2.42",.mac="aabbccddeeff",.interface_index=42,.gateway="192.0.2.1"}
    };
    if (present) {
        if (changed_ip) strcpy(adapter.link.ipv4,"192.0.2.43");
        visit(ctx,&adapter);
        if (extra_address) {
            strcpy(adapter.link.ipv4,"192.0.2.11");
            visit(ctx,&adapter);
        }
    }
    return true;
}

static void binding(const char* ip, unsigned index)
{
    CHECK(ip && !strcmp(ip,"192.0.2.42") && index==42);
}

static na_http_io_t get_bound(void* ctx, const na_url_t* url, const char* ip, unsigned index,
                              uint32_t timeout, na_http_get_response_t* r)
{
    (void)ctx;
    binding(ip,index);
    CHECK(!strcmp(url->host,"127.0.0.1") && timeout);
    r->status=302;
    strcpy(r->location,"http://campus.invalid/index.cgi?wlanuserip=192.0.2.42");
    return NA_HTTP_RECEIVED;
}

static bool udp(void* ctx, const char* host, uint16_t port, const char* ip, unsigned index,
                const void* data, size_t length, uint32_t timeout)
{
    (void)ctx;
    binding(ip,index);
    CHECK(host && port && data && length==20 && timeout);
    return true;
}

static na_http_io_t post(void* ctx, const na_http_request_t* q, na_http_response_t* r)
{
    (void)ctx;
    binding(q->source_ipv4,q->interface_index);
    CHECK(!strcmp(q->host,"campus.invalid") && q->port==80 && !q->algo_id && q->timeout_ms);
    const char* xml=NULL;
    *r=(na_http_response_t){.status=200,.error_code_valid=true,.error_code=0};
    if (strstr(q->target,"ticket.cgi")) {
        xml="<response><ticket>00112233445566778899aabbccddeeff</ticket><expire>600</expire></response>";
    } else if (!strcmp(q->target,"/auth.cgi")) {
        InterlockedIncrement(&auth_count);
        xml="<response><keep-url>/keep.cgi</keep-url><term-url>/term.cgi</term-url></response>";
    } else if (!strcmp(q->target,"/term.cgi")) {
        InterlockedIncrement(&term_count);
        if (observed(&term_timeout)) return NA_HTTP_TIMEOUT;
    } else {
        CHECK(!strcmp(q->target,"/state.cgi") || !strcmp(q->target,"/keep.cgi"));
    }
    if (xml) {
        r->body=na_hunan_encrypt_hex(xml,strlen(xml));
        CHECK(r->body);
        r->body_len=strlen(r->body);
    }
    return NA_HTTP_RECEIVED;
}

static void wait_state(na_web_t* app, const char* expected)
{
    DWORD started=GetTickCount();
    do {
        na_links_tick(app);
        na_http_request_in_t q={.path="/api/links",.method="GET",.host="localhost",.api_token="mock-only"};
        na_http_reply_t r={0};
        na_links_get(&q,&r,app);
        CHECK(r.status==200 && r.body && !strstr(r.body,"fixture-password"));
        na_json_t* root=na_json_parse(r.body,NULL,0);
        free(r.body);
        const na_json_t* item=na_json_at(na_json_get(root,"links"),0);
        const char* state=na_json_str(na_json_get(item,"state"));
        const char* id=na_json_str(na_json_get(item,"id"));
        CHECK(state && id && !strcmp(id,"card-42"));
        if (present && extra_address) {
            const char* ip=na_json_str(na_json_get(item,"ipv4"));
            CHECK(ip && !strcmp(ip,"192.0.2.42") && !na_json_at(na_json_get(root,"links"),1));
        }
        bool done=!strcmp(state,expected) && !na_json_bool(na_json_get(item,"busy"),true);
        if (done) CHECK(na_json_bool(na_json_get(item,"online"),false)==!strcmp(expected,"online"));
        if (done && !strcmp(expected,"waiting_expiry")) {
            CHECK(na_json_int(na_json_get(root,"revision"),&revision));
            long seconds=0;
            CHECK(na_json_int(na_json_get(item,"expiry_remaining"),&seconds) && seconds>0 && seconds<=1800);
            CHECK(na_json_bool(na_json_get(item,"expiry_auto_auth"),expect_paused) == !expect_paused);
            CHECK(na_json_bool(na_json_get(item,"expiry_paused"),!expect_paused) == expect_paused);
            CHECK(na_json_int(na_json_get(item,"effective_weight"),&seconds) && seconds==0);
        }
        na_json_free(root);
        if (done) return;
        Sleep(5);
    } while (GetTickCount()-started<3000);
    fprintf(stderr,"missing link state %s\n",expected);
    CHECK(false);
}

static bool saved(void)
{
    uint64_t bytes, modified;
    return na_pf_file_info("session.json",&bytes,&modified);
}

int main(void)
{
    char dir[96];
    snprintf(dir,sizeof dir,"test-links-integration-%lu-%lu",(unsigned long)GetCurrentProcessId(),
             (unsigned long)GetTickCount());
    CHECK(CreateDirectoryA(dir,NULL) && SetCurrentDirectoryA(dir));
    na_web_t* app=calloc(1,sizeof *app);
    CHECK(app);
    app->session_path="session.json";
    app->api_token="mock-only";
    app->config_path="config.json";
    app->auth_wifi=NA_AUTH_MOBILE;
    na_config_defaults(&app->active);
    app->active.enabled=true;
    app->active.log_lv=NA_LOG_OFF;
    strcpy(app->active.client_id,"00000000-0000-0000-0000-000000000001");
    struct na_account* account=&app->active.accounts[0];
    strcpy(account->username,"fixture-user");
    strcpy(account->password,"fixture-password");
    strcpy(account->portal,"campus.invalid");
    account->portal_port=80;
    CHECK(na_config_sync_selected(&app->active));
    app->saved=app->active;
    const na_transport_t transport={.get_bound=get_bound,.post=post,.udp=udp,.clock=clock_ms};
    app->engine.flow=(na_flow_t){.transport=&transport,.clock=clock_ms,.probe_timeout_ms=1000,.timeout_ms=1000};
    app->engine.probe=(na_url_t){.host="127.0.0.1",.port=80,.target="/generate_204"};

    present=true;
    CHECK(na_links_init(app,inventory));
    /* While the owner is persisting an identity change, a racing login
       must not claim the old account. A failed save unfreezes the owner. */
    app->staged=app->active;
    strcpy(app->staged.accounts[0].username,"replacement-user");
    CHECK(na_config_sync_selected(&app->staged));
    CHECK(na_links_prepare_save(app,&app->staged));
    wait_state(app,"conflict");
    CHECK(!observed(&auth_count) && !saved());
    na_links_finish_save(app);
    const char body[]="{\"id\":\"card-42\",\"command\":\"connect\"}";
    na_http_request_in_t q={.path="/api/links/command",.method="POST",.host="localhost",.api_token="mock-only",
                            .content_type="application/json",.body=body,.body_len=sizeof(body)-1};
    na_http_reply_t r={0};
    na_links_command(&q,&r,app);
    CHECK(r.status==202);
    free(r.body);
    wait_state(app,"online");
    CHECK(!na_links_prepare_save(app,&app->staged));
    /* An alias with a smaller address must not displace an active ticket. */
    extra_address=true;
    InterlockedExchangeAdd(&now,10000);
    wait_state(app,"online");
    CHECK(observed(&auth_count)==1 && saved());
    /* Rediscovery must prefer the protected ticket address even when the
       active worker has been joined and its adapter snapshot was cleared. */
    present=false;
    InterlockedExchangeAdd(&now,10000);
    wait_state(app,"down");
    CHECK(!observed(&term_count) && saved());
    present=true;
    InterlockedExchangeAdd(&now,10000);
    wait_state(app,"online");
    CHECK(observed(&auth_count)==2 && observed(&term_count)==1 && saved());

    /* If the old address is gone, the same card must remain out of the
       aggregate and expose a countdown without sending TERM on the new IP. */
    extra_address=false;
    changed_ip=true;
    InterlockedExchangeAdd(&now,10000);
    wait_state(app,"waiting_expiry");
    CHECK(observed(&auth_count)==2 && observed(&term_count)==1 && saved());
    /* A rejected disable must not discard the original assignment. The
       user can resume waiting for automatic login on the original identity. */
    char patch[96];
    snprintf(patch,sizeof patch,"{\"id\":\"card-42\",\"revision\":%ld,\"enabled\":false}",revision);
    na_http_request_in_t edit=q;
    edit.path="/api/links";
    edit.body=patch;
    edit.body_len=strlen(patch);
    r=(na_http_reply_t){0};
    na_links_post(&edit,&r,app);
    CHECK(r.status==202);
    free(r.body);
    expect_paused=true;
    wait_state(app,"waiting_expiry");
    r=(na_http_reply_t){0};
    na_links_command(&q,&r,app);
    CHECK(r.status==202);
    free(r.body);
    expect_paused=false;
    wait_state(app,"waiting_expiry");
    CHECK(observed(&auth_count)==2 && observed(&term_count)==1 && saved());
    changed_ip=false;
    InterlockedExchangeAdd(&now,10000);
    wait_state(app,"online");
    CHECK(observed(&auth_count)==3 && observed(&term_count)==2 && saved());

    char err[256]={0};
    InterlockedExchange(&term_timeout,1);
    CHECK(!na_links_shutdown(app,err,sizeof err) && err[0] && saved());
    LONG attempts=observed(&term_count);
    CHECK(attempts>1);
    InterlockedExchange(&term_timeout,0);
    app->shutdown_started=true;
    CHECK(!app->server);
    CHECK(na_links_shutdown(app,err,sizeof err));
    CHECK(observed(&term_count)>attempts && observed(&auth_count)==3 && !saved());
    app->shutdown_started=false;
    na_links_destroy(app);
    free(app);
    CHECK(na_pf_file_delete("links.jsonl"));
    CHECK(SetCurrentDirectoryA("..") && RemoveDirectoryA(dir));
    return 0;
}
