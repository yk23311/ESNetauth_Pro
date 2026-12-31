#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include "link_worker.h"
#include "crypto/crypto.h"
#include "platform_if/platform.h"
#include "session/persist.h"
#include "test.h"

enum { OPEN, CAMPUS, FOREIGN, TIMEOUT, WRONG_IP };
#define MOCK_ALGO "01234567-89AB-CDEF-0123-456789ABCDEF"
struct na_dynamic { int unused; };
static na_dynamic_t* load_module(const uint8_t* bytes, size_t len)
{
    CHECK(len == 7 && !memcmp(bytes,"001mock",7));
    return calloc(1,sizeof(na_dynamic_t));
}
static char* copy_text(na_dynamic_t* handle, const char* text)
{
    CHECK(handle && text);
    return _strdup(text);
}
static const char* module_id(const na_dynamic_t* handle) { CHECK(handle); return MOCK_ALGO; }
static void release_module(na_dynamic_t* handle) { free(handle); }
static const na_dynamic_ops_t mock_ops = {
    .load=load_module,.encrypt=copy_text,.decrypt=copy_text,.id=module_id,.release=release_module
};

typedef struct {
    struct na_config cfg;
    na_transport_t io;
    na_link_options_t opts;
    char path[160];
    HANDLE gate;
    volatile LONG clock, wall, expire_on_read, probe, claims, releases, occupied, blocked, gets, posts, udp;
    volatile LONG auth, state, keep, term, term_fail, expire_during, auth_lost, retry, modules;
} fixture_t;

static LONG read_count(volatile LONG *n) { return InterlockedCompareExchange(n,0,0); }
static uint64_t clock_ms(void* ctx)
{
    fixture_t* f=ctx;
    return InterlockedExchange(&f->expire_on_read,0)
        ? (uint64_t)InterlockedExchange(&f->clock,1800000)
        : (uint64_t)read_count(&f->clock);
}
static bool claim(void* ctx)
{
    fixture_t* f = ctx;
    InterlockedIncrement(&f->claims);
    if (read_count(&f->blocked)) return false;
    InterlockedExchange(&f->occupied,1);
    return true;
}
static void release(void* ctx)
{
    fixture_t* f = ctx;
    CHECK(InterlockedExchange(&f->occupied,0) == 1);
    InterlockedIncrement(&f->releases);
}

static void binding(const char* source, unsigned index)
{
    CHECK(source && ((!strcmp(source,"192.0.2.42") && index == 42) ||
                     (!strcmp(source,"192.0.2.43") && index == 51)));
}

static na_http_io_t get_bound(void* ctx, const na_url_t* url, const char* source,
                              unsigned index, uint32_t timeout, na_http_get_response_t* out)
{
    fixture_t* f = ctx;
    binding(source,index);
    CHECK(!strcmp(url->host,"127.0.0.1") && timeout);
    InterlockedIncrement(&f->gets);
    if (f->gate) CHECK(WaitForSingleObject(f->gate,5000) == WAIT_OBJECT_0);
    LONG probe = read_count(&f->probe);
    if (probe == TIMEOUT) return NA_HTTP_TIMEOUT;
    out->status = probe == OPEN ? 204 : 302;
    strcpy(out->location,probe == FOREIGN ? "http://foreign.invalid/index.cgi" :
          index == 51 ? "http://campus.invalid/index.cgi?wlanuserip=192.0.2.43" :
          probe == WRONG_IP ? "http://campus.invalid/index.cgi?wlanuserip=192.0.2.43" :
                              "http://campus.invalid/index.cgi?wlanuserip=192.0.2.42");
    return NA_HTTP_RECEIVED;
}

static bool udp(void* ctx, const char* host, uint16_t port, const char* source, unsigned index,
                const void* data, size_t length, uint32_t timeout)
{
    fixture_t* f = ctx;
    binding(source,index);
    CHECK(read_count(&f->occupied) && host && port && data && length == 20 && timeout);
    InterlockedIncrement(&f->udp);
    return true;
}

static na_http_io_t post(void* ctx, const na_http_request_t* q, na_http_response_t* r)
{
    fixture_t* f = ctx;
    binding(q->source_ipv4,q->interface_index);
    CHECK(read_count(&f->occupied) && !strcmp(q->host,"campus.invalid") && q->port == 80);
    InterlockedIncrement(&f->posts);
    const char* xml = NULL;
    r->status = 200;
    r->error_code = 0;
    r->error_code_valid = true;
    if (q->algo_id && !strcmp(q->algo_id,NA_DYNAMIC_INIT_ID)) {
        InterlockedIncrement(&f->modules);
        if (InterlockedExchange(&f->expire_during,0)) InterlockedIncrement(&f->wall);
        if (!f->opts.flow.dynamic_ops) return NA_HTTP_FAILED;
        r->body = _strdup("001mock");
        r->body_len = 7;
        r->error_code = 200;
        return NA_HTTP_RECEIVED;
    }
    if (f->opts.mobile) CHECK(q->algo_id && !strcmp(q->algo_id,MOCK_ALGO));
    if (strstr(q->target,"ticket.cgi")) {
        xml = "<response><ticket>00112233445566778899aabbccddeeff</ticket><expire>600</expire></response>";
    } else if (strstr(q->target,"auth.cgi")) {
        InterlockedIncrement(&f->auth);
        if (read_count(&f->auth_lost)) return NA_HTTP_TIMEOUT;
        if (InterlockedExchange(&f->retry,0)) r->error_code = NA_AUTH_TRANSIENT;
        xml = "<response><keep-url>/keep.cgi</keep-url><term-url>/term.cgi</term-url></response>";
    } else if (strstr(q->target,"state.cgi")) InterlockedIncrement(&f->state);
    else if (strstr(q->target,"keep.cgi")) InterlockedIncrement(&f->keep);
    else {
        CHECK(strstr(q->target,"term.cgi"));
        InterlockedIncrement(&f->term);
        if (InterlockedExchange(&f->expire_during,0)) {
            InterlockedIncrement(&f->wall);
            r->status = 409;
        }
        if (read_count(&f->term_fail)) return NA_HTTP_TIMEOUT;
    }
    if (xml) {
        r->body = q->algo_id ? _strdup(xml) : na_hunan_encrypt_hex(xml,strlen(xml));
        CHECK(r->body);
        r->body_len = strlen(r->body);
    }
    return NA_HTTP_RECEIVED;
}

static bool saved(fixture_t* f)
{
    uint64_t size, modified;
    return na_pf_file_info(f->path,&size,&modified);
}

static void setup(fixture_t* f, na_link_mode_t mode, int probe)
{
    static unsigned serial;
    *f = (fixture_t){.probe=probe};
    snprintf(f->path,sizeof f->path,"worker-test-%lu-%lu-%u.json",
             (unsigned long)GetCurrentProcessId(),(unsigned long)GetTickCount(),++serial);
    CHECK(!saved(f));
    na_config_defaults(&f->cfg);
    f->cfg.enabled = true;
    strcpy(f->cfg.username,"fake-user");
    strcpy(f->cfg.password,"fake-pass");
    strcpy(f->cfg.client_id,"00000000-0000-0000-0000-000000000001");
    strcpy(f->cfg.portal,"campus.invalid");
    f->cfg.portal_port = 80;
    f->io = (na_transport_t){.ctx=f,.get_bound=get_bound,.udp=udp,.post=post,.clock=clock_ms};
    f->opts = (na_link_options_t){
        .config=&f->cfg,.mode=mode,.claim=claim,.release=release,.owner=f,
        .flow={.transport=&f->io,.clock=clock_ms,.clock_ctx=f,.session_path=f->path,
               .probe_timeout_ms=1000,.timeout_ms=1000},
        .link={.ipv4="192.0.2.42",.mac="aabbccddeeff",.interface_index=42,.gateway="192.0.2.1"},
        .probe={.host="127.0.0.1",.port=80,.target="/generate_204"}
    };
}

static na_link_worker_t* start(fixture_t* f)
{
    na_link_worker_t* w = na_link_worker_start(&f->opts);
    CHECK(w);
    return w;
}

static na_link_status_t wait_state(na_link_worker_t* w, const char* name)
{
    na_link_status_t s = {0};
    DWORD began = GetTickCount();
    do {
        na_link_worker_status(w,&s);
        if (!s.busy && !strcmp(s.state,name)) return s;
        Sleep(2);
    } while (GetTickCount()-began < 3000);
    fprintf(stderr,"wanted %s, got %s: %s\n",name,s.state,s.error);
    CHECK(false);
    return s;
}

static void await_count(volatile LONG* n, LONG min)
{
    DWORD began = GetTickCount();
    while (read_count(n) < min && GetTickCount()-began < 3000) Sleep(2);
    CHECK(read_count(n) >= min);
}

static void advance(fixture_t* f, na_link_worker_t* w, LONG ms)
{
    InterlockedExchangeAdd(&f->clock,ms);
    na_link_worker_policy(w,true,true,1,1);
}

static void stop(na_link_worker_t* w, bool lost, bool failed)
{
    na_link_status_t s;
    na_link_worker_stop(w,lost);
    CHECK(na_link_worker_join(w,3000,&s));
    CHECK(!s.busy && !s.online && s.logout_failed == failed);
}

static void probes(void)
{
    fixture_t f;
    setup(&f,NA_LINK_AUTO,OPEN);
    f.cfg.enabled = false;
    f.cfg.username[0] = f.cfg.password[0] = 0;
    na_link_worker_t* w = start(&f);
    na_link_status_t s = wait_state(w,"open");
    CHECK(s.online && s.no_auth);
    stop(w,false,false);
    CHECK(!f.claims && !f.posts);
    setup(&f,NA_LINK_DIRECT,CAMPUS);
    w = start(&f);
    CHECK(!wait_state(w,"auth_required").online);
    CHECK(!na_link_worker_command(w,NA_LINK_REAUTH));
    InterlockedExchange(&f.probe,OPEN);
    advance(&f,w,10000);
    CHECK(wait_state(w,"open").online);
    stop(w,false,false);
    CHECK(!f.claims && !f.posts && !f.udp);
    for (int i=FOREIGN; i<=WRONG_IP; ++i) {
        setup(&f,NA_LINK_CAMPUS,i);
        w = start(&f);
        wait_state(w,i == TIMEOUT ? "retry" : "auth_required");
        stop(w,false,false);
        CHECK(!f.claims && !f.posts && !f.udp);
    }
    f.opts.link.interface_index = 0;
    CHECK(!na_link_worker_start(&f.opts));
    f.opts.link.interface_index = 42;
    f.io.get_bound = NULL;
    CHECK(!na_link_worker_start(&f.opts));
}

static void auth(void)
{
    fixture_t f;
    setup(&f,NA_LINK_AUTO,CAMPUS);
    f.blocked = 1;
    na_link_worker_t* w = start(&f);
    CHECK(!wait_state(w,"conflict").online);
    CHECK(!read_count(&f.posts));
    InterlockedExchange(&f.blocked,0);
    InterlockedExchange(&f.retry,1);
    advance(&f,w,10000);
    wait_state(w,"retry");
    advance(&f,w,5000);
    CHECK(wait_state(w,"online").online && saved(&f));
    advance(&f,w,NA_KEEP_INTERVAL_MS);
    await_count(&f.keep,1);
    await_count(&f.state,1);
    InterlockedExchange(&f.term_fail,1);
    CHECK(na_link_worker_command(w,NA_LINK_DISCONNECT));
    CHECK(wait_state(w,"waiting_expiry").logout_failed);
    CHECK(read_count(&f.occupied) && saved(&f));
    InterlockedExchange(&f.term_fail,0);
    CHECK(na_link_worker_command(w,NA_LINK_FORCE_LOGOUT));
    CHECK(wait_state(w,"idle").paused);
    stop(w,false,false);
    CHECK(!f.occupied && !saved(&f) && f.auth == 2 && f.udp == 2);

    setup(&f,NA_LINK_CAMPUS,CAMPUS);
    f.opts.mobile = true;
    w = start(&f);
    wait_state(w,"error");
    InterlockedExchange(&f.probe,OPEN);
    advance(&f,w,10000);
    wait_state(w,"open");
    InterlockedExchange(&f.probe,CAMPUS);
    advance(&f,w,10000);
    wait_state(w,"error");
    stop(w,false,false);
    CHECK(f.modules == 1 && f.posts == 1 && !f.auth && !f.udp && !f.occupied);

    setup(&f,NA_LINK_CAMPUS,CAMPUS);
    f.opts.mobile = true;
    f.opts.flow.dynamic_ops = &mock_ops;
    w = start(&f);
    wait_state(w,"online");
    stop(w,true,true);
    CHECK(f.modules == 1 && f.auth == 1 && !f.udp && f.occupied && saved(&f));
    f.opts.paused = true;
    w = start(&f);
    wait_state(w,"idle");
    stop(w,false,false);
    CHECK(f.modules == 2 && f.term == 1 && !f.occupied && !saved(&f));

    setup(&f,NA_LINK_AUTO,CAMPUS);
    f.cfg.auto_auth = false;
    w = start(&f);
    wait_state(w,"auth_required");
    CHECK(!read_count(&f.posts));
    CHECK(na_link_worker_command(w,NA_LINK_CONNECT));
    wait_state(w,"online");
    stop(w,false,false);
    CHECK(f.term == 1 && !saved(&f));
}

static void policies(void)
{
    fixture_t f;
    setup(&f,NA_LINK_AUTO,CAMPUS);
    na_link_worker_t* w = start(&f);
    wait_state(w,"online");
    CHECK(na_link_worker_command(w,NA_LINK_REAUTH));
    await_count(&f.auth,2);
    wait_state(w,"online");
    na_link_worker_policy(w,false,true,1,1);
    wait_state(w,"auth_required");
    CHECK(!saved(&f) && !read_count(&f.occupied));
    InterlockedExchange(&f.probe,OPEN);
    InterlockedExchangeAdd(&f.clock,10000);
    na_link_worker_policy(w,false,true,1,1);
    CHECK(wait_state(w,"open").online);
    stop(w,false,false);
    CHECK(f.term == 2 && f.auth == 2);

    setup(&f,NA_LINK_AUTO,OPEN);
    f.cfg.auto_auth = false;
    w = start(&f);
    wait_state(w,"open");
    CHECK(na_link_worker_command(w,NA_LINK_CONNECT));
    await_count(&f.gets,2);
    wait_state(w,"open");
    InterlockedExchange(&f.probe,CAMPUS);
    InterlockedExchangeAdd(&f.clock,10000);
    na_link_worker_policy(w,true,false,1,1);
    wait_state(w,"auth_required");
    stop(w,false,false);
    CHECK(!f.posts && !f.claims);
}

static void residual(void)
{
    fixture_t f;
    setup(&f,NA_LINK_CAMPUS,CAMPUS);
    na_link_worker_t* w = start(&f);
    wait_state(w,"online");
    stop(w,true,true);
    CHECK(saved(&f) && f.occupied && !f.term);
    strcpy(f.opts.link.ipv4,"192.0.2.43");
    w = start(&f);
    CHECK(wait_state(w,"waiting_expiry").logout_failed);
    CHECK(na_link_worker_command(w,NA_LINK_CONNECT));
    CHECK(wait_state(w,"waiting_expiry").logout_failed);
    CHECK(na_link_worker_command(w,NA_LINK_FORCE_LOGOUT));
    CHECK(wait_state(w,"waiting_expiry").paused);
    CHECK(f.auth==1 && !f.term);
    stop(w,false,true);
    CHECK(saved(&f) && !f.term);
    strcpy(f.opts.link.ipv4,"192.0.2.42");
    f.opts.paused = true;
    w = start(&f);
    wait_state(w,"idle");
    stop(w,false,false);
    CHECK(!saved(&f) && !f.occupied && f.term == 1);

    setup(&f,NA_LINK_AUTO,CAMPUS);
    f.auth_lost = 1;
    w = start(&f);
    CHECK(wait_state(w,"waiting_expiry").logout_failed && saved(&f));
    CHECK(read_count(&f.occupied));
    CHECK(na_link_worker_command(w,NA_LINK_FORCE_LOGOUT));
    wait_state(w,"idle");
    stop(w,false,false);
    CHECK(!saved(&f) && !f.occupied);

    setup(&f,NA_LINK_AUTO,CAMPUS);
    w = start(&f);
    wait_state(w,"online");
    stop(w,true,true);
    char* json = NULL;
    size_t length = 0;
    CHECK(na_pf_file_read(f.path,32768,&json,&length));
    char* stamp = strstr(json,"\"saved_at\":");
    CHECK(stamp);
    strcpy(stamp,"\"saved_at\":1}\n");
    CHECK(na_pf_file_replace_private(f.path,json,strlen(json)));
    free(json);
    f.opts.paused = true;
    strcpy(f.opts.link.ipv4,"192.0.2.43");
    strcpy(f.cfg.username,"another-user");
    w = start(&f);
    CHECK(wait_state(w,"error").logout_failed);
    stop(w,false,true);
    CHECK(saved(&f) && f.occupied && !f.term);
    strcpy(f.cfg.username,"fake-user");
    w = start(&f);
    wait_state(w,"idle");
    stop(w,false,false);
    CHECK(!saved(&f) && !f.occupied && !f.term);
}

/* Advance only this worker's wall clock. No system clock or real adapter access. */
static bool fake_wall(void* ctx, time_t* out)
{
    fixture_t* f = ctx;
    *out = (time_t)read_count(&f->wall);
    return true;
}

static void prepare_restart(fixture_t* f, bool mobile, int elapsed)
{
    setup(f,NA_LINK_AUTO,CAMPUS);
    f->opts.mobile = mobile;
    f->opts.flow.dynamic_ops = mobile ? &mock_ops : NULL;
    na_link_worker_t* w = start(f);
    wait_state(w,"online");
    stop(w,true,true);
    na_session_record_t disk;
    CHECK(saved(f) && f->auth == 1 && !f->term && na_session_store_read(f->path,&f->cfg,&disk));
    f->opts.wall_time = fake_wall;
    f->wall = (LONG)disk.saved_at + elapsed;
    strcpy(f->opts.link.ipv4,"192.0.2.43");
    f->opts.link.interface_index=51;
}

static void expiry(void)
{
    fixture_t f;
    prepare_restart(&f,true,1799);
    LONG posts=f.posts;
    na_link_worker_t* w = start(&f);
    na_link_status_t status = wait_state(w,"waiting_expiry");
    CHECK(status.expiry_remaining == 1 && status.expiry_auto_auth && !status.online);
    CHECK(f.posts == posts && !f.term && f.occupied);
    /* No command or policy wake. At exactly 30 min the timer must recover. */
    InterlockedIncrement(&f.wall);
    CHECK(wait_state(w,"online").online);
    CHECK(f.auth == 2 && !f.term && f.modules == 2 && saved(&f));
    stop(w,false,false);

    prepare_restart(&f,false,1800);
    w=start(&f);
    CHECK(wait_state(w,"online").online);
    CHECK(f.auth == 2 && !f.term);
    stop(w,false,false);

    for (int i=0;i<3;i++) {
        prepare_restart(&f,true,900);
        f.opts.paused = i==0;
        f.cfg.auto_auth = i!=1;
        f.cfg.enabled = i!=2;
        w=start(&f);
        status=wait_state(w,"waiting_expiry");
        CHECK(status.expiry_remaining == 900 && !status.expiry_auto_auth && f.occupied);
        InterlockedExchangeAdd(&f.wall,900);
        na_link_worker_policy(w,f.cfg.enabled,f.cfg.auto_auth,1,1);
        wait_state(w,i==0?"idle":"auth_required");
        CHECK(!f.term && f.auth==1 && !saved(&f) && !f.occupied);
        stop(w,false,false);
    }

    /* A previous day's login may still have a very recent KEEP. The
       login time alone must not authorize discarding the active slot. */
    prepare_restart(&f,true,10);
    char* data=NULL;
    size_t len=0;
    CHECK(na_pf_file_read(f.path,32768,&data,&len));
    char* stamp=strstr(data,"\"saved_at\":");
    CHECK(stamp);
    char suffix[100];
    int size=snprintf(suffix,sizeof suffix,"\"saved_at\":1,\"last_keep_at\":%ld}\n",f.wall-10);
    CHECK(size>0 && (size_t)size<=strlen(stamp));
    strcpy(stamp,suffix);
    CHECK(na_pf_file_replace_private(f.path,data,strlen(data)));
    free(data);
    w=start(&f);
    CHECK(wait_state(w,"waiting_expiry").expiry_remaining==1790);
    CHECK(f.auth==1 && !f.term && saved(&f));
    /* The timer must not delete a ticket replaced while it was waiting. */
    na_session_record_t replacement;
    CHECK(na_session_store_read(f.path,&f.cfg,&replacement));
    replacement.session.ticket[0]='b';
    CHECK(na_session_store_write(f.path,&replacement.session,&f.cfg));
    InterlockedExchangeAdd(&f.wall,3600);
    advance(&f,w,3600000);
    CHECK(wait_state(w,"error").logout_failed);
    stop(w,false,true);
    CHECK(f.auth==1 && !f.term && saved(&f));
    CHECK(na_session_store_delete(f.path));

    /* A live in-memory ticket with a failed TERM must also expire, without
       a timer-induced logout storm or overriding an explicit disconnect. */
    setup(&f,NA_LINK_AUTO,CAMPUS);
    w=start(&f);
    wait_state(w,"online");
    f.term_fail=1;
    CHECK(na_link_worker_command(w,NA_LINK_DISCONNECT));
    status=wait_state(w,"waiting_expiry");
    CHECK(status.expiry_remaining==1800 && status.paused && !status.expiry_auto_auth);
    CHECK(f.term==1 && saved(&f));
    advance(&f,w,1800000);
    wait_state(w,"idle");
    CHECK(f.term==1 && f.auth==1 && !f.occupied && !saved(&f));
    stop(w,false,false);

    /* The 30-minute boundary can also fall between the worker's first
       deadline check and the engine's final preflight of a forced logout. */
    setup(&f,NA_LINK_AUTO,CAMPUS);
    w=start(&f);
    wait_state(w,"online");
    InterlockedExchange(&f.clock,1799999);
    InterlockedExchange(&f.expire_on_read,1);
    CHECK(na_link_worker_command(w,NA_LINK_FORCE_LOGOUT));
    status=wait_state(w,"idle");
    CHECK(status.term==NA_TERM_LOCAL_EXPIRED && !f.term && !saved(&f));
    stop(w,false,false);

    /* A response to TERM (4xx) or Android module loading can arrive exactly
       at expiry. Neither path may transmit a ticket past the deadline. */
    for (int mobile=0; mobile<=1; ++mobile) {
        prepare_restart(&f,mobile!=0,1799);
        strcpy(f.opts.link.ipv4,"192.0.2.42");
        f.opts.link.interface_index=42;
        f.expire_during=1;
        w=start(&f);
        wait_state(w,"online");
        CHECK(f.auth==2 && !f.expire_during && f.term==(mobile ? 0 : 1));
        stop(w,false,false);
    }

    /* Same address, but the portal never acknowledges the original logout. */
    prepare_restart(&f,false,1799);
    strcpy(f.opts.link.ipv4,"192.0.2.42");
    f.opts.link.interface_index=42;
    f.term_fail=1;
    w=start(&f);
    status=wait_state(w,"waiting_expiry");
    CHECK(status.expiry_remaining==1 && f.term==1);
    InterlockedIncrement(&f.wall);
    advance(&f,w,1000);
    wait_state(w,"online");
    CHECK(f.auth==2 && f.term==1);
    f.term_fail=0;
    stop(w,false,false);

    for(int i=0;i<3;i++) {
        prepare_restart(&f,true, i==0?-1:1801);
        if(i==1) f.opts.mobile=false;
        if(i==2) strcpy(f.opts.link.mac,"bbccddee0011");
        w=start(&f);
        CHECK(wait_state(w,"error").logout_failed);
        stop(w,false,true);
        CHECK(f.auth==1 && !f.term && saved(&f));
        CHECK(na_session_store_delete(f.path));
    }
    puts("PASS 30-minute residuals, mobile readdress, timer wake, pause, failed TERM and owner guards");
}

static void concurrent(void)
{
    fixture_t slow, fast;
    setup(&slow,NA_LINK_AUTO,CAMPUS);
    slow.gate = CreateEventW(NULL,TRUE,FALSE,NULL);
    CHECK(slow.gate);
    na_link_worker_t* a = start(&slow);
    await_count(&slow.gets,1);
    setup(&fast,NA_LINK_DIRECT,OPEN);
    na_link_worker_t* b = start(&fast);
    CHECK(wait_state(b,"open").online);
    stop(b,false,false);
    na_link_worker_stop(a,true);
    CHECK(!na_link_worker_join(a,0,NULL));
    SetEvent(slow.gate);
    CHECK(na_link_worker_join(a,3000,NULL));
    CHECK(!slow.posts && !slow.claims);
    CloseHandle(slow.gate);
}

int main(void)
{
    probes();
    auth();
    policies();
    residual();
    expiry();
    concurrent();
    return 0;
}
