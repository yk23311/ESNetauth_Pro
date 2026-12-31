#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <process.h>

#include "link_worker.h"
#include "platform_if/platform.h"
#include "session/persist.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef struct {
    bool enabled, auto_auth;
    unsigned conn_timeout, op_timeout;
} policy_t;

struct na_link_worker {
    HANDLE thread, wake;
    /* Only the mailbox and published snapshot are shared. No callbacks, file
       operations or transport waits run with the mailbox lock held. */
    SRWLOCK lock;
    na_link_status_t status;
    na_link_action_t action;
    policy_t policy;
    bool pending, policy_changed, stopping, lost;

    na_link_options_t options;
    struct na_config config;
    na_engine_t engine;
    na_transport_t bound;
    char *path, *rn_host;
    bool paused, claimed, conflict, clearing, logout_failed;
    uint64_t online_probe_due;
    uint64_t activity_at;
    unsigned expiry_remaining;
    bool ip_changed;
    char waiting_ticket[sizeof(((na_session_t*)0)->ticket)];
};

static uint64_t now_ms(const na_link_worker_t* w)
{
    return w->engine.flow.clock(w->engine.flow.clock_ctx);
}

static void publish(na_link_worker_t* w, const char* state, const char* error, bool busy)
{
    na_link_status_t s = {
        .online = !strcmp(state,"open") || !strcmp(state,"online"),
        .no_auth = !strcmp(state,"open"), .busy = busy, .paused = w->paused,
        .logout_failed = w->logout_failed,
        .probe_seen = w->engine.probe_seen, .probe = w->engine.last_probe,
        .term = w->engine.term_status, .delete_failed = w->engine.logout_store_delete_failed
    };
    if (!strcmp(state,"waiting_expiry")) {
        s.expiry_remaining = w->expiry_remaining;
        s.expiry_auto_auth = !w->paused && w->config.enabled && w->config.auto_auth &&
            na_config_has_credentials(&w->config);
    }
    snprintf(s.state,sizeof s.state,"%s",state);
    if (error) snprintf(s.error,sizeof s.error,"%s",error);
    AcquireSRWLockExclusive(&w->lock);
    w->status = s;
    ReleaseSRWLockExclusive(&w->lock);
}

static bool permitted(na_link_worker_t* w, const char* source, unsigned index)
{
    const na_link_t* link = &w->options.link;
    if (!source || index != link->interface_index || strcmp(source,link->ipv4)) return false;
    AcquireSRWLockShared(&w->lock);
    bool cancelling = w->stopping || (w->policy_changed && !w->policy.enabled) || (w->pending &&
        (w->action == NA_LINK_DISCONNECT || w->action == NA_LINK_FORCE_LOGOUT));
    bool ok = !w->lost && (w->clearing || !cancelling);
    ReleaseSRWLockShared(&w->lock);
    return ok;
}

/* Check each exchange, including IP-literal fallback probes and dynamic
   module retrieval. A hot-unplug during a wait must prevent the next send. */
static na_http_io_t get_bound(void* ctx, const na_url_t* url, const char* source,
                              unsigned index, uint32_t timeout, na_http_get_response_t* out)
{
    na_link_worker_t* w = ctx;
    const na_transport_t* t = w->options.flow.transport;
    if (!permitted(w,source,index)) return NA_HTTP_FAILED;
    return t->get_bound(t->ctx,url,source,index,timeout,out);
}

static bool remaining_seconds(const na_link_worker_t* w, unsigned* seconds);

static na_http_io_t post(void* ctx, const na_http_request_t* q, na_http_response_t* out)
{
    na_link_worker_t* w = ctx;
    const na_transport_t* t = w->options.flow.transport;
    if (!w->claimed || w->options.mode == NA_LINK_DIRECT || !t->post ||
        !permitted(w,q->source_ipv4,q->interface_index)) return NA_HTTP_FAILED;
    /* A TERM retry or Android module fetch may have crossed the deadline.
       Preserve the worker's countdown so its next wake can recheck ownership. */
    unsigned remaining;
    if (w->clearing && (!remaining_seconds(w,&remaining) || !remaining)) return NA_HTTP_FAILED;
    return t->post(t->ctx,q,out);
}

static bool udp(void* ctx, const char* host, uint16_t port, const char* source, unsigned index,
                const void* data, size_t len, uint32_t timeout)
{
    na_link_worker_t* w = ctx;
    const na_transport_t* t = w->options.flow.transport;
    return w->claimed && !w->options.mobile && w->options.mode != NA_LINK_DIRECT && t->udp &&
        permitted(w,source,index) && t->udp(t->ctx,host,port,source,index,data,len,timeout);
}

static uint64_t transport_clock(void* ctx)
{
    na_link_worker_t* w = ctx;
    const na_transport_t* t = w->options.flow.transport;
    return t->clock ? t->clock(t->ctx) : now_ms(w);
}

static bool mobile(void) { return true; }
static bool desktop(void) { return false; }

static bool stored(const na_link_worker_t* w)
{
    uint64_t size, modified;
    return w->path && na_pf_file_info(w->path,&size,&modified);
}

static bool claim(na_link_worker_t* w)
{
    if (!w->claimed && w->options.claim && w->options.release)
        w->claimed = w->options.claim(w->options.owner);
    return w->claimed;
}

static void release_if_clear(na_link_worker_t* w)
{
    if (!w->claimed || w->logout_failed || w->engine.session.ticket[0] || stored(w)) return;
    w->options.release(w->options.owner);
    w->claimed = false;
}

static bool trusted(const na_link_worker_t* w, const na_portal_t* portal)
{
    return portal->from_redirect &&
        na_url_has_authority(&portal->base,w->config.portal,w->config.portal_port) &&
        (!portal->wlanuserip[0] || !strcmp(portal->wlanuserip,w->options.link.ipv4));
}

static bool allow_login(void* ctx, const na_portal_t* portal)
{
    na_link_worker_t* w = ctx;
    const na_link_t* link = &w->options.link;
    if (w->options.mode == NA_LINK_DIRECT || !w->config.enabled || !trusted(w,portal) ||
        !permitted(w,link->ipv4,link->interface_index)) return false;
    if (stored(w)) {
        w->logout_failed = true;
        return false;
    }
    if (!claim(w)) {
        w->conflict = true;
        return false;
    }
    publish(w,"authenticating",NULL,true);
    return true;
}

/* For an in-memory ticket use the engine's monotonic AUTH/KEEP clock. A
   previous process only leaves wall time. Never expire a future timestamp. */
static bool remaining_seconds(const na_link_worker_t* w, unsigned* seconds)
{
    *seconds = 0;
    if (w->engine.session.ticket[0]) {
        uint32_t ms = na_engine_expire_remaining_ms(&w->engine);
        if (ms == UINT32_MAX) return false;
        *seconds = (ms + 999u) / 1000u;
    } else {
        time_t now;
        bool ok = w->options.wall_time ? w->options.wall_time(w->options.flow.clock_ctx,&now) :
                                       na_pf_wall_time(&now);
        if (!ok || now < 0 || !w->activity_at || (uint64_t)now < w->activity_at) return false;
        if (!na_session_is_expired(w->activity_at,(uint64_t)now))
            *seconds = NA_SESSION_MAX_AGE_SECONDS - (unsigned)((uint64_t)now - w->activity_at);
    }
    return true;
}

static bool refresh_expiry(na_link_worker_t* w)
{
    return remaining_seconds(w,&w->expiry_remaining);
}

/* A changed address never inherits a ticket. At expiry re-read the record
   and check ownership again; a passive wake must never send a logout. */
static bool clean_session(na_link_worker_t* w, bool force, bool local_only)
{
    na_engine_t* e = &w->engine;
    const na_link_t* link = &w->options.link;
    na_session_record_t disk;
    na_session_t* session = &e->session;
    w->expiry_remaining = 0;
    w->ip_changed = false;
    if (session->ticket[0]) {
        if (refresh_expiry(w) && !w->expiry_remaining)
            return na_engine_expire_local(e);
    } else {
        if (!stored(w)) return !w->logout_failed;
        if (w->options.mode == NA_LINK_DIRECT || !claim(w) ||
            !na_session_store_read(w->path,&w->config,&disk) ||
            strlen(link->mac) != 12 || strcmp(disk.session.link.mac,link->mac) ||
            (disk.session.module_digest[0] != 0) != w->options.mobile ||
            (w->waiting_ticket[0] && strcmp(w->waiting_ticket,disk.session.ticket))) return false;
        session = &disk.session;
        w->activity_at = na_session_activity_at(&disk);
        if (!refresh_expiry(w)) return false;
        if (!w->expiry_remaining) {
            e->logout_store_delete_failed = !na_session_store_delete_matching(w->path,session,&w->config);
            if (e->logout_store_delete_failed) return false;
            e->term_status = NA_TERM_LOCAL_EXPIRED;
            if (e->log) e->log(e->log_ctx,NA_LOG_INFO,"本卡旧会话已满 30 分钟无保活，已清理本地记录");
            return true;
        }
        strcpy(w->waiting_ticket,session->ticket);
        w->ip_changed = strcmp(session->link.ipv4,link->ipv4) != 0;
        if (w->ip_changed) return false;
        session->link.interface_index = link->interface_index;
    }
    if (local_only) return false;
    w->clearing = true;
    bool ok = permitted(w,session->link.ipv4,session->link.interface_index);
    if (ok) {
        if (force) {
            ok = na_exchange_term_confirmed(na_engine_force_logout(e,session));
            /* The engine may have crossed its deadline before sending TERM.
               Local expiry clears the slot without a confirmed portal reply. */
            if (session == &e->session && !session->ticket[0] && e->term_status == NA_TERM_LOCAL_EXPIRED)
                ok = true;
        } else {
            na_exchange_t reply = na_flow_session_request(&e->flow,session,NA_EP_TERM,e->flow.timeout_ms);
            if (reply.http_status >= 400 && reply.http_status < 500)
                reply = na_flow_session_request(&e->flow,session,NA_EP_TERM,e->flow.timeout_ms);
            na_engine_finish_force_logout(e,session,reply);
            ok = na_exchange_term_confirmed(reply);
        }
    }
    w->clearing = false;
    return ok && !e->logout_store_delete_failed && !stored(w);
}

static void cleanup(na_link_worker_t* w, bool force, bool local_only)
{
    w->logout_failed = !clean_session(w,force,local_only);
    if (!w->logout_failed) {
        SecureZeroMemory(w->waiting_ticket,sizeof w->waiting_ticket);
        w->expiry_remaining = 0;
        w->engine.status = NA_ENGINE_IDLE;
        w->engine.pending = NA_COMMAND_NONE;
        w->engine.probe_seen = false;
        release_if_clear(w);
    }
}

static uint64_t report_cleanup_error(na_link_worker_t* w)
{
    if (w->engine.logout_store_delete_failed) {
        publish(w,"error","本地会话记录清理失败，请检查文件权限或记录是否已更改",false);
    } else if (w->expiry_remaining) {
        publish(w,"waiting_expiry",w->ip_changed ? "网卡 IP 已变化" : "原会话注销未确认",false);
        return now_ms(w) + 1000;
    } else {
        publish(w,"error","无法核对旧会话，请检查原网卡、账号、认证方式和系统时间",false);
    }
    return UINT64_MAX;
}

static uint64_t probe(na_link_worker_t* w, uint32_t timeout)
{
    na_engine_t* e = &w->engine;
    na_portal_t portal = {0};
    na_portal_state_t state = na_engine_probe(e,timeout,&portal);
    e->probe_seen = true;
    e->probe_at_ms = now_ms(w);
    e->last_portal = portal;
    na_engine_report_probe_result(e,state,&portal,e->probe_at_ms);
    return e->probe_at_ms + na_engine_probe_retry_delay_ms(e,state);
}

static void report_probe(na_link_worker_t* w)
{
    const na_engine_t* e = &w->engine;
    if (e->last_probe == NA_PORTAL_OPEN) publish(w,"open",NULL,false);
    else if (e->status == NA_ENGINE_MANUAL && e->login_failure_reported &&
             e->last_probe == NA_PORTAL_AUTH && trusted(w,&e->last_portal))
        publish(w,"error","认证失败，请检查账号和网络后重试",false);
    else if (e->last_probe == NA_PORTAL_AUTH) {
        const char* why = w->options.mode == NA_LINK_DIRECT ? "此线路只检测联网状态" :
            !trusted(w,&e->last_portal) ? "未识别为本卡的校园门户，已跳过认证" :
            !w->config.enabled ? "校园认证已关闭" :
            !na_config_has_credentials(&w->config) ? "请为该网卡选择有效账号" : "请手动连接";
        publish(w,"auth_required",why,false);
    } else {
        publish(w,"retry",e->last_probe == NA_PORTAL_TIMEOUT ? "联网探测超时" : "联网探测失败",false);
    }
}

static uint64_t tick(na_link_worker_t* w, bool manual)
{
    na_engine_t* e = &w->engine;
    bool online = e->status == NA_ENGINE_ONLINE;
    bool capable = w->options.mode != NA_LINK_DIRECT && w->config.enabled &&
        na_config_has_credentials(&w->config) && (manual || w->config.auto_auth);
    /* Keep detecting open networks after permanent authentication errors,
       without issuing another login until the owner requests one. */
    if (!online && (!capable || (!manual && e->status == NA_ENGINE_MANUAL))) {
        uint64_t due = probe(w,e->flow.probe_timeout_ms);
        report_probe(w);
        return due;
    }
    if (!online && (manual || e->status == NA_ENGINE_IDLE))
        na_engine_command(e,NA_COMMAND_CONNECT);
    w->conflict = false;
    uint64_t due = na_engine_step(e);
    if (e->status == NA_ENGINE_ONLINE) {
        uint64_t now = now_ms(w);
        if (!online) w->online_probe_due = now + NA_STATE_INTERVAL_MS;
        if (now >= w->online_probe_due && now < e->keep_due_ms) {
            uint32_t timeout = e->flow.probe_timeout_ms;
            if (timeout > e->keep_due_ms-now) timeout = (uint32_t)(e->keep_due_ms-now);
            w->online_probe_due = probe(w,timeout);
        }
        if (na_engine_session_live(e) || e->last_probe == NA_PORTAL_OPEN)
            publish(w,"online",NULL,false);
        else publish(w,"retry","会话和联网状态暂时无法确认",false);
        return due < w->online_probe_due ? due : w->online_probe_due;
    }
    /* A lost AUTH reply can leave only the provisional disk record. Keep
       ownership and refuse to overwrite it on the next connect. */
    if (stored(w) || e->session.ticket[0]) w->logout_failed = true;
    release_if_clear(w);
    if (w->logout_failed) {
        if (!e->logout_store_delete_failed) cleanup(w,false,true);
        return w->logout_failed ? report_cleanup_error(w) : now_ms(w);
    }
    if (online) {
        /* A confirmed expiry has no fresh reachability information. Probe
           again even when the user has disabled automatic authentication. */
        publish(w,"probing",NULL,true);
        return now_ms(w);
    } else if (w->conflict) {
        publish(w,"conflict","此账号的同一端位已被其他网卡占用",false);
    } else if (e->status == NA_ENGINE_RETRY) {
        publish(w,"retry","校园认证暂时失败，稍后重试",false);
    } else {
        report_probe(w);
    }
    if (due == UINT64_MAX && (!w->config.auto_auth || e->status == NA_ENGINE_MANUAL))
        return now_ms(w) + na_engine_probe_retry_delay_ms(e,e->last_probe);
    return due;
}

static unsigned __stdcall run(void* ctx)
{
    na_link_worker_t* w = ctx;
    na_engine_t* e = &w->engine;
    bool first = true;
    uint64_t due = 0;
    for (;;) {
        AcquireSRWLockExclusive(&w->lock);
        bool stop = w->stopping, lost = w->lost, command = w->pending, changed = w->policy_changed;
        na_link_action_t action = w->action;
        policy_t policy = w->policy;
        w->pending = w->policy_changed = false;
        ReleaseSRWLockExclusive(&w->lock);
        if (stop) {
            if (lost) w->logout_failed = w->logout_failed || e->session.ticket[0] || stored(w);
            else cleanup(w,true,false);
            if (w->logout_failed) report_cleanup_error(w);
            else publish(w,"idle",NULL,false);
            na_flow_session_release(&e->flow,&e->session);
            return 0;
        }
        bool disable = changed && w->config.enabled && !policy.enabled;
        if (changed) {
            if (policy.enabled != w->config.enabled || policy.auto_auth != w->config.auto_auth) {
                if (e->status != NA_ENGINE_ONLINE) e->status = NA_ENGINE_IDLE;
                due = 0;
            }
            w->config.enabled = policy.enabled;
            w->config.auto_auth = policy.auto_auth;
            e->flow.probe_timeout_ms = policy.conn_timeout * 1000u;
            e->flow.timeout_ms = policy.op_timeout * 1000u;
        }
        bool manual = command && (action == NA_LINK_CONNECT || action == NA_LINK_REAUTH);
        if (command) {
            w->paused = !manual;
            due = 0;
        }
        if (first || disable || (command && (action != NA_LINK_CONNECT || w->logout_failed))) {
            if (e->session.ticket[0] || stored(w)) publish(w,"stopping",NULL,true);
            cleanup(w,command && action == NA_LINK_FORCE_LOGOUT,false);
            first = false;
        } else if (w->logout_failed && w->expiry_remaining && !e->logout_store_delete_failed &&
                   refresh_expiry(w) && !w->expiry_remaining) {
            cleanup(w,false,true);
            due = 0;
        }
        if (w->logout_failed) {
            due = report_cleanup_error(w);
        } else if (w->paused) {
            publish(w,"idle",NULL,false);
            due = UINT64_MAX;
        } else if (now_ms(w) >= due) {
            if (e->status == NA_ENGINE_IDLE) publish(w,"probing",NULL,true);
            due = tick(w,manual);
        }
        uint64_t now = now_ms(w);
        if (due <= now) continue;
        DWORD timeout = due-now >= INFINITE ? INFINITE : (DWORD)(due-now);
        WaitForSingleObject(w->wake,timeout);
    }
}

static void destroy(na_link_worker_t* w)
{
    if (w->thread) CloseHandle(w->thread);
    if (w->wake) CloseHandle(w->wake);
    free(w->path);
    free(w->rn_host);
    SecureZeroMemory(w,sizeof *w);
    free(w);
}

na_link_worker_t* na_link_worker_start(const na_link_options_t* o)
{
    if (!o || !o->config || !o->flow.clock || !o->flow.transport || !o->flow.transport->get_bound ||
        !o->link.interface_index || !na_ipv4_valid(o->link.ipv4) ||
        !strncmp(o->link.ipv4,"0.",2) || !strncmp(o->link.ipv4,"169.254.",8) ||
        o->mode < NA_LINK_AUTO || o->mode > NA_LINK_DIRECT) return NULL;
    na_link_worker_t* w = calloc(1,sizeof *w);
    if (!w) return NULL;
    InitializeSRWLock(&w->lock);
    w->wake = CreateEventW(NULL,FALSE,FALSE,NULL);
    if (o->flow.session_path) w->path = _strdup(o->flow.session_path);
    if (o->flow.rn_host) w->rn_host = _strdup(o->flow.rn_host);
    if (!w->wake || (o->flow.session_path && !w->path) || (o->flow.rn_host && !w->rn_host)) {
        destroy(w);
        return NULL;
    }
    w->options = *o;
    w->config = *o->config;
    w->options.config = &w->config;
    w->paused = o->paused;
    w->bound = (na_transport_t){.ctx=w,.get_bound=get_bound,.post=post,.udp=udp,.clock=transport_clock};
    na_flow_t flow = o->flow;
    flow.config = &w->config;
    flow.link = &w->options.link;
    flow.select_link = NULL;
    flow.resolve_interface = NULL;
    flow.link_ctx = NULL;
    flow.transport = &w->bound;
    flow.session_path = w->path;
    flow.rn_host = w->rn_host;
    flow.platform_uses_dynamic = o->mobile ? mobile : desktop;
    flow.require_dynamic = o->mobile;
    if (!flow.timeout_ms) flow.timeout_ms = (w->config.op_timeout ? w->config.op_timeout : 10u) * 1000u;
    if (!flow.probe_timeout_ms) flow.probe_timeout_ms = w->config.conn_timeout ?
        w->config.conn_timeout * 1000u : flow.timeout_ms;
    na_engine_init(&w->engine,&flow,&o->probe,o->log,o->owner);
    w->engine.allow_login = allow_login;
    w->engine.allow_login_ctx = w;
    publish(w,"probing",NULL,true);
    w->thread = (HANDLE)_beginthreadex(NULL,0,run,w,0,NULL);
    if (!w->thread) {
        destroy(w);
        return NULL;
    }
    return w;
}

bool na_link_worker_command(na_link_worker_t* w, na_link_action_t action)
{
    if (!w || action < NA_LINK_CONNECT || action > NA_LINK_FORCE_LOGOUT ||
        (w->options.mode == NA_LINK_DIRECT &&
         (action == NA_LINK_REAUTH || action == NA_LINK_FORCE_LOGOUT))) return false;
    AcquireSRWLockExclusive(&w->lock);
    bool accepted = !w->stopping && !w->pending;
    if (accepted) {
        w->pending = true;
        w->action = action;
        w->status.busy = true;
        SetEvent(w->wake);
    }
    ReleaseSRWLockExclusive(&w->lock);
    return accepted;
}

void na_link_worker_status(na_link_worker_t* w, na_link_status_t* out)
{
    if (!w || !out) return;
    AcquireSRWLockShared(&w->lock);
    *out = w->status;
    out->busy |= w->pending;
    ReleaseSRWLockShared(&w->lock);
}

void na_link_worker_policy(na_link_worker_t* w, bool enabled, bool auto_auth,
                           unsigned conn_timeout, unsigned op_timeout)
{
    if (!w) return;
    AcquireSRWLockExclusive(&w->lock);
    w->policy_changed = true;
    w->policy = (policy_t){enabled,auto_auth,conn_timeout,op_timeout};
    SetEvent(w->wake);
    ReleaseSRWLockExclusive(&w->lock);
}

void na_link_worker_stop(na_link_worker_t* w, bool interface_lost)
{
    if (!w) return;
    AcquireSRWLockExclusive(&w->lock);
    w->stopping = true;
    w->lost |= interface_lost;
    SetEvent(w->wake);
    ReleaseSRWLockExclusive(&w->lock);
}

bool na_link_worker_join(na_link_worker_t* w, unsigned timeout_ms, na_link_status_t* out)
{
    if (!w || WaitForSingleObject(w->thread,timeout_ms) != WAIT_OBJECT_0) return false;
    na_link_worker_status(w,out);
    destroy(w);
    return true;
}
