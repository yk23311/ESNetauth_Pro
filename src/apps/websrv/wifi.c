#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <windows.h>
#include <iphlpapi.h>

#include "websrv.h"
#include "wifi.h"
#include "adapter_win32.h"
#include "platform_if/platform.h"
#include "session/persist.h"
#include "config/json.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

struct na_wifi {
    na_web_t* app;
    na_engine_t engine;
    struct na_config cfg; /* per-wifi copy: legacy console client_id */
    char client_id[64];
    bool inited;
    bool enabled;
    bool link_up;
    bool manual_offline; /* disconnect / force_logout 后，链路抖动不自动重登 */
    bool cleanup_pending;
    bool force_logout_pending;
    bool stop_pending;
    uint64_t next_check_ms;
    char session_path[1100];
    char settings_path[1100];
    char last_error[256];
};

static bool secondary_uses_dynamic(void) { return true; }
static bool secondary_uses_static(void) { return false; }

static unsigned secondary_if_type(const na_web_t* app)
{
    return na_web_secondary_nic(app) == NA_NIC_WIFI ? IF_TYPE_IEEE80211 : IF_TYPE_ETHERNET_CSMACD;
}

static const char* secondary_nic_cn(const na_web_t* app)
{
    return na_web_secondary_nic(app) == NA_NIC_WIFI ? "Wi-Fi" : "以太网";
}

static void wifi_log(void* ctx, na_log_level_t level, const char* message)
{
    na_web_t* app = (na_web_t*)ctx;
    const char* prefix = na_web_secondary_nic(app) == NA_NIC_WIFI ? "[Wi-Fi] " : "[副会话/以太网] ";
    const size_t plen = strlen(prefix);
    char buf[900];
    size_t n = message != NULL ? strlen(message) : 0;
    if (n > sizeof buf - plen - 1) n = sizeof buf - plen - 1;
    memcpy(buf, prefix, plen);
    if (n) memcpy(buf + plen, message, n);
    buf[plen + n] = '\0';
    na_web_log(app, level, buf);
}

/* --------------------------------------------------------- adapter select */

static bool wifi_select_link(void* ctx, const char* advertised_ipv4, na_link_t* out)
{
    const na_web_t* app = (const na_web_t*)ctx;
    if (app != NULL && app->wifi_select_link != NULL) {
        return app->wifi_select_link(app->wifi_link_ctx, advertised_ipv4, out);
    }
    const unsigned if_type = app != NULL ? secondary_if_type(app) : IF_TYPE_IEEE80211;
    return na_win32_select_adapter_by_type(if_type, advertised_ipv4, out);
}

static bool wifi_link_now(const na_web_t* app, na_link_t* out)
{
    return wifi_select_link((void*)app, NULL, out);
}

/* ------------------------------------------------------------- settings */

static void dir_of(const char* path, char* out, size_t cap)
{
    snprintf(out, cap, "%s", path);
    char* slash = strrchr(out, '\\');
    char* alt = strrchr(out, '/');
    if (alt != NULL && (slash == NULL || alt > slash)) slash = alt;
    if (slash != NULL) *slash = '\0';
    else snprintf(out, cap, ".");
}

static void make_paths(struct na_wifi* w, const char* config_path)
{
    char dir[900];
    dir_of(config_path, dir, sizeof dir);
    snprintf(w->settings_path, sizeof w->settings_path, "%s\\wifi.json", dir);
    if (w->app->session_path != NULL) {
        snprintf(w->session_path, sizeof w->session_path, "%s", w->app->session_path);
        char* slash = strrchr(w->session_path, '\\');
        if (slash != NULL) snprintf(slash + 1, sizeof w->session_path - (size_t)(slash + 1 - w->session_path), "session-wifi.json");
        else snprintf(w->session_path, sizeof w->session_path, "session-wifi.json");
    } else {
        snprintf(w->session_path, sizeof w->session_path, "%s\\session-wifi.json", dir);
    }
}

static void wifi_settings_save(struct na_wifi* w)
{
    na_json_writer_t jw = {0};
    na_json_write(&jw, "{\"enabled\":%s,\"client_id\":", w->enabled ? "true" : "false");
    na_json_write_string(&jw, w->client_id);
    na_json_write(&jw, "}\n");
    char* text = na_json_finish(&jw);
    if (text != NULL) {
        if (!na_pf_file_replace_private(w->settings_path, text, strlen(text)))
            na_web_log(w->app, NA_LOG_WARN, "无法保存 wifi.json");
        free(text);
    }
}

static void wifi_settings_load(struct na_wifi* w)
{
    char* raw = NULL;
    size_t len = 0;
    if (!na_pf_file_read(w->settings_path, 65536, &raw, &len)) return;
    na_json_t* j = na_json_parse(raw, NULL, 0);
    if (j != NULL) {
        w->enabled = na_json_bool(na_json_get(j, "enabled"), false);
        const char* cid = na_json_str(na_json_get(j, "client_id"));
        if (cid != NULL && strlen(cid) < sizeof w->client_id) {
            memcpy(w->client_id, cid, strlen(cid) + 1);
        }
        na_json_free(j);
    }
    free(raw);
}

/* ------------------------------------------------------------- lifecycle */

static void wifi_setup_engine(struct na_wifi* w)
{
    na_web_t* app = w->app;
    if (w->inited) {
        na_flow_session_release(&w->engine.flow, &w->engine.session);
    }
    na_flow_t flow = app->engine.flow; /* copies transport, clock, timeouts, resolve_interface */
    w->cfg = app->active;
    if (w->client_id[0] != '\0' && strlen(w->client_id) < sizeof w->cfg.client_id)
        memcpy(w->cfg.client_id, w->client_id, strlen(w->client_id) + 1);
    flow.config = &w->cfg;
    flow.link = NULL;
    flow.select_link = wifi_select_link;
    flow.link_ctx = app;
    const bool use_dynamic = na_web_secondary_auth(app) == NA_AUTH_MOBILE;
    flow.platform_uses_dynamic = use_dynamic ? secondary_uses_dynamic : secondary_uses_static;
    flow.session_path = w->session_path;
    na_engine_init(&w->engine, &flow, &app->engine.probe, wifi_log, app);
    w->inited = true;
    w->last_error[0] = '\0';
}

static void wifi_cleanup_step(struct na_wifi* w)
{
    w->cleanup_pending = false;
    if (!w->inited) return;
    na_web_t* app = w->app;
    bool ready = true;
    uint64_t size = 0, modified = 0;
    if (na_pf_file_info(w->session_path, &size, &modified)) {
        na_session_inspect_t info;
        time_t wall = 0;
        if (na_session_store_inspect(w->session_path, &info) && info.has_saved_at &&
            na_pf_wall_time(&wall) && wall >= 0 && na_session_is_expired(info.saved_at, (uint64_t)wall)) {
            if (!na_session_store_delete(w->session_path)) {
                snprintf(w->last_error, sizeof w->last_error, "无法清理过期的本地副会话记录");
                wifi_log(app, NA_LOG_WARN, w->last_error);
                return;
            }
            w->engine.term_status = NA_TERM_LOCAL_EXPIRED;
            wifi_log(app, NA_LOG_INFO, "已清理过期的本地副会话记录，门户状态未知");
        } else {
            na_session_t restored;
            ready = na_engine_restore_session(&w->engine, false, &restored) &&
                    na_exchange_term_confirmed(na_engine_force_logout(&w->engine, &restored)) &&
                    !w->engine.logout_store_delete_failed;
        }
    }
    if (ready) {
        w->last_error[0] = '\0';
        if (!w->manual_offline && app->active.enabled) na_engine_command(&w->engine, NA_COMMAND_CONNECT);
    } else {
        snprintf(w->last_error, sizeof w->last_error, "残留副会话清理未确认");
    }
}

static void wifi_begin(struct na_wifi* w, bool sync_cleanup)
{
    na_web_t* app = w->app;
    const bool use_dynamic = na_web_secondary_auth(app) == NA_AUTH_MOBILE;
    wifi_setup_engine(w);
    w->cleanup_pending = false;
    {
        char msg[160];
        snprintf(msg, sizeof msg, "副会话引擎初始化（%s，绑定 %s）",
                 use_dynamic ? "移动端动态通道" : "Windows 静态通道", secondary_nic_cn(app));
        wifi_log(app, NA_LOG_INFO, msg);
    }

    uint64_t size = 0, modified = 0;
    if (na_pf_file_info(w->session_path, &size, &modified)) {
        na_session_inspect_t info;
        time_t wall = 0;
        if (na_session_store_inspect(w->session_path, &info) && info.has_saved_at &&
            na_pf_wall_time(&wall) && wall >= 0 && na_session_is_expired(info.saved_at, (uint64_t)wall)) {
            if (!na_session_store_delete(w->session_path)) {
                snprintf(w->last_error, sizeof w->last_error, "无法清理过期的本地副会话记录");
                wifi_log(app, NA_LOG_WARN, w->last_error);
                return;
            }
            w->engine.term_status = NA_TERM_LOCAL_EXPIRED;
            wifi_log(app, NA_LOG_INFO, "已清理过期的本地副会话记录，门户状态未知");
            na_engine_command(&w->engine, NA_COMMAND_CONNECT);
        } else {
            w->cleanup_pending = true;
            if (sync_cleanup) wifi_cleanup_step(w);
        }
    } else {
        na_engine_command(&w->engine, NA_COMMAND_CONNECT);
    }
}

static void wifi_sync_config(struct na_wifi* w)
{
    w->cfg = w->app->active;
    if (w->client_id[0] != '\0' && strlen(w->client_id) < sizeof w->cfg.client_id)
        memcpy(w->cfg.client_id, w->client_id, strlen(w->client_id) + 1);
    if (w->inited) {
        w->engine.flow.probe_timeout_ms = w->app->active.conn_timeout * 1000u;
        w->engine.flow.timeout_ms = w->app->active.op_timeout * 1000u;
    }
}

static void wifi_stop(struct na_wifi* w)
{
    w->cleanup_pending = false;
    if (!w->inited) return;
    na_engine_command(&w->engine, NA_COMMAND_STOP);
    na_engine_step(&w->engine);
    na_flow_session_release(&w->engine.flow, &w->engine.session);
    w->inited = false;
}

void na_wifi_on_config_applied(na_web_t* app)
{
    struct na_wifi* w = app->wifi;
    if (w == NULL) return;
    if (!app->active.enabled) {
        wifi_stop(w);
        wifi_sync_config(w);
        return;
    }
    wifi_sync_config(w);
    if (app->active.auto_auth && w->enabled && !w->inited && !w->manual_offline) {
        na_link_t link;
        w->link_up = wifi_link_now(app, &link);
        if (w->link_up) wifi_begin(w, false);
    }
}

bool na_wifi_init(na_web_t* app)
{
    struct na_wifi* w = (struct na_wifi*)calloc(1, sizeof *w);
    if (w == NULL) return false;
    w->app = app;
    app->wifi = w;
    make_paths(w, app->config_path != NULL ? app->config_path : "config.json");
    wifi_settings_load(w);
    na_link_t link;
    w->link_up = wifi_link_now(app, &link);
    if (w->enabled && w->link_up && app->active.enabled && app->active.auto_auth) wifi_begin(w, false);
    return true;
}

static void wifi_logout_current_best_effort(struct na_wifi* w, bool stop_on_failure,
                                            bool* logout_ok, char* err, size_t errcap)
{
    if (logout_ok != NULL) *logout_ok = true;
    if (err != NULL && errcap > 0) err[0] = '\0';
    w->cleanup_pending = false;

    if (!w->inited) {
        uint64_t size = 0, modified = 0;
        if (!na_pf_file_info(w->session_path, &size, &modified)) return;
        wifi_setup_engine(w);
    }

    na_engine_t* e = &w->engine;
    if (e->session.ticket[0] != '\0') {
        const na_exchange_t reply = na_engine_force_logout(e, &e->session);
        const bool ok = na_exchange_term_confirmed(reply) && !e->logout_store_delete_failed;
        if (!ok) {
            if (logout_ok != NULL) *logout_ok = false;
            if (err != NULL && errcap > 0) {
                snprintf(err, errcap, "%s",
                         !na_exchange_term_confirmed(reply)
                             ? "副会话注销未确认"
                             : "副会话已注销，但残留文件删除失败");
            }
            if (stop_on_failure) {
                na_flow_session_release(&e->flow, &e->session);
                e->status = NA_ENGINE_STOPPED;
                w->inited = false;
            } else {
                e->pending = NA_COMMAND_NONE;
                if (e->status != NA_ENGINE_STOPPED) e->status = NA_ENGINE_MANUAL;
            }
            return;
        }
        e->status = NA_ENGINE_STOPPED;
        w->inited = false;
        return;
    }

    uint64_t size = 0, modified = 0;
    if (na_pf_file_info(w->session_path, &size, &modified)) {
        na_session_t restored;
        if (!na_engine_restore_session(e, true, &restored) ||
            !na_exchange_term_confirmed(na_engine_force_logout(e, &restored)) ||
            e->logout_store_delete_failed) {
            if (logout_ok) *logout_ok = false;
            if (err && errcap) snprintf(err, errcap, "副会话残留注销未确认，已保留记录");
            e->pending = NA_COMMAND_NONE;
            e->status = stop_on_failure ? NA_ENGINE_STOPPED : NA_ENGINE_MANUAL;
            w->inited = !stop_on_failure;
            return;
        }
    }
    na_engine_command(e, NA_COMMAND_STOP);
    na_engine_step(e);
    na_flow_session_release(&e->flow, &e->session);
    w->inited = false;
}

bool na_wifi_prepare_config(na_web_t* app, bool* was_online)
{
    struct na_wifi* w = app->wifi;
    *was_online = false;
    if (!w) return true;
    const struct na_config *old = &app->active, *next = &app->staged;
    if (next->enabled && !strcmp(old->selected_account_id, next->selected_account_id) &&
        !strcmp(old->username, next->username) && !strcmp(old->password, next->password) &&
        !strcmp(old->portal, next->portal) && old->portal_port == next->portal_port &&
        !strcmp(old->province, next->province) && !strcmp(old->mscgip, next->mscgip) &&
        !strcmp(old->client_id, next->client_id)) return true;
    if (w->force_logout_pending || w->stop_pending) return false;
    *was_online = w->inited && w->engine.status == NA_ENGINE_ONLINE;
    bool ok;
    /* The old cfg must remain in place until clear_record checks its owner. */
    wifi_logout_current_best_effort(w, false, &ok, w->last_error, sizeof w->last_error);
    if (!ok && *was_online && w->engine.session.ticket[0]) w->engine.status = NA_ENGINE_ONLINE;
    return ok;
}

void na_wifi_resume_config(na_web_t* app)
{
    struct na_wifi* w = app->wifi;
    if (w && !w->inited && w->enabled && !w->manual_offline && app->active.enabled)
        wifi_begin(w, false);
}

void na_wifi_reinit_for_session_change(na_web_t* app, bool* logout_ok, char* err, size_t errcap)
{
    struct na_wifi* w = app->wifi;
    if (logout_ok != NULL) *logout_ok = true;
    if (err != NULL && errcap > 0) err[0] = '\0';
    if (w == NULL) return;

    w->force_logout_pending = false;
    wifi_logout_current_best_effort(w, true, logout_ok, err, errcap);

    na_link_t link;
    w->link_up = wifi_link_now(app, &link);
    if (w->enabled) {
        w->manual_offline = false;
        if (!w->link_up) {
            snprintf(w->last_error, sizeof w->last_error, "未检测到可用的 %s 网卡", secondary_nic_cn(app));
            if (err != NULL && errcap > 0 && err[0] == '\0') snprintf(err, errcap, "%s", w->last_error);
        } else if (app->active.enabled && app->active.auto_auth) {
            wifi_begin(w, true);
            if (w->last_error[0] != '\0' && err != NULL && errcap > 0 && err[0] == '\0') {
                snprintf(err, errcap, "%s", w->last_error);
            }
        }
    } else {
        w->last_error[0] = '\0';
    }
}

void na_wifi_logout_for_shutdown(na_web_t* app, bool* logout_ok, char* err, size_t errcap)
{
    struct na_wifi* w = app->wifi;
    if (logout_ok != NULL) *logout_ok = true;
    if (err != NULL && errcap > 0) err[0] = '\0';
    if (w == NULL) return;
    w->manual_offline = true;
    w->force_logout_pending = false;
    wifi_logout_current_best_effort(w, false, logout_ok, err, errcap);
}

static void wifi_force_logout_step(struct na_wifi* w)
{
    if (!w->inited) {
        w->force_logout_pending = false;
        return;
    }
    na_engine_t* e = &w->engine;
    na_session_t restored;
    const na_session_t* session = &e->session;
    if (session->ticket[0] == '\0') {
        if (!na_engine_restore_session(e, true, &restored)) {
            w->force_logout_pending = false;
            snprintf(w->last_error, sizeof w->last_error, "强制注销失败：无法读取残留 %s 会话", secondary_nic_cn(w->app));
            wifi_log(w->app, NA_LOG_WARN, w->last_error);
            return;
        }
        session = &restored;
    }
    const na_exchange_t reply = na_engine_force_logout(e, session);
    w->force_logout_pending = false;
    if (na_exchange_term_confirmed(reply) && !e->logout_store_delete_failed) {
        w->manual_offline = true;
        w->last_error[0] = '\0';
        char msg[96];
        snprintf(msg, sizeof msg, "%s 强制注销完成", secondary_nic_cn(w->app));
        wifi_log(w->app, NA_LOG_INFO, msg);
    } else if (!na_exchange_term_confirmed(reply)) {
        snprintf(w->last_error, sizeof w->last_error, "强制注销失败：门户未确认注销");
        wifi_log(w->app, NA_LOG_WARN, w->last_error);
    } else {
        w->manual_offline = true;
        snprintf(w->last_error, sizeof w->last_error, "强制注销成功，但会话文件删除失败");
        wifi_log(w->app, NA_LOG_WARN, w->last_error);
    }
}

void na_wifi_tick(na_web_t* app)
{
    struct na_wifi* w = app->wifi;
    if (w == NULL || app->shutdown_state != NA_SHUTDOWN_NONE) return;
    if (w->stop_pending) {
        wifi_stop(w);
        w->stop_pending = false;
        return;
    }
    const uint64_t now = (uint64_t)GetTickCount64();
    if (now >= w->next_check_ms) {
        w->next_check_ms = now + 1000;
        na_link_t link;
        const bool up = wifi_link_now(app, &link);
        if (up != w->link_up) {
            w->link_up = up;
            if (!up) {
                char msg[96];
                snprintf(msg, sizeof msg, "%s 网卡不可用（链路断开）", secondary_nic_cn(app));
                wifi_log(app, NA_LOG_WARN, msg);
            } else {
                char msg[96];
                snprintf(msg, sizeof msg, "%s 网卡恢复，重新初始化副会话", secondary_nic_cn(app));
                wifi_log(app, NA_LOG_INFO, msg);
                if (w->enabled && !w->manual_offline && app->active.enabled && app->active.auto_auth) wifi_begin(w, false);
            }
        }
    }
    if (w->force_logout_pending) wifi_force_logout_step(w);
    if (w->inited && w->cleanup_pending) wifi_cleanup_step(w);
    if (w->inited) {
        w->cfg.enabled = app->active.enabled;
        w->cfg.auto_auth = app->active.auto_auth;
        na_engine_step(&w->engine);
    }
}

void na_wifi_shutdown(na_web_t* app)
{
    struct na_wifi* w = app->wifi;
    if (w == NULL) return;
    if (w->inited) {
        na_engine_command(&w->engine, NA_COMMAND_STOP);
        na_engine_step(&w->engine);
        na_flow_session_release(&w->engine.flow, &w->engine.session);
    }
    free(w);
    app->wifi = NULL;
}

/* ------------------------------------------------------------------ API */

static const char* wifi_state_text(const struct na_wifi* w)
{
    if (!w->enabled) return "未启用";
    if (!w->link_up) return "链路断开";
    if (!w->inited) return "待启动";
    switch (w->engine.status) {
        case NA_ENGINE_IDLE: return "空闲";
        case NA_ENGINE_PROBING: return "探测中";
        case NA_ENGINE_OPEN: return "互联网可用";
        case NA_ENGINE_RETRY: return "重试中";
        case NA_ENGINE_ONLINE: return "已认证";
        case NA_ENGINE_MANUAL: return "需处理";
        case NA_ENGINE_STOPPED: return "已停止";
    }
    return "未知";
}

static char* wifi_status_json(struct na_wifi* w)
{
    na_link_t link;
    const bool has_link = wifi_link_now(w->app, &link);
    na_json_writer_t jw = {0};
    na_json_write(&jw, "{\"stop_pending\":%s,", w->stop_pending ? "true" : "false");
    na_json_write(&jw, "\"enabled\":%s,\"link_up\":%s,\"inited\":%s,\"online\":%s,",
                  w->enabled ? "true" : "false", w->link_up ? "true" : "false", w->inited ? "true" : "false",
                  (w->link_up && w->inited && w->engine.status == NA_ENGINE_ONLINE) ? "true" : "false");
    na_json_write(&jw, "\"nic\":\"%s\",\"auth\":\"%s\",",
                  na_web_nic_name(na_web_secondary_nic(w->app)),
                  na_web_auth_name(na_web_secondary_auth(w->app)));
    na_json_write(&jw, "\"force_logout_pending\":%s,\"ip\":", w->force_logout_pending ? "true" : "false");
    na_json_write_string(&jw, has_link ? link.ipv4 : "");
    na_json_write(&jw, ",\"state\":");
    na_json_write_string(&jw, wifi_state_text(w));
    na_json_write(&jw, ",\"status_code\":%d,\"last_error\":", w->inited ? (int)w->engine.status : -1);
    na_json_write_string(&jw, w->last_error);
    na_json_write(&jw, "}");
    return na_json_finish(&jw);
}

void na_wifi_api_status(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, false)) return;
    if (app->wifi == NULL) { na_web_error(res, 500); return; }
    na_web_json(res, 200, wifi_status_json(app->wifi));
}

void na_wifi_api_enable(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (app->shutdown_state != NA_SHUTDOWN_NONE || app->session_reinit_pending ||
        app->apply_pending || app->wifi->stop_pending) {
        na_web_error_detail(res, 409, "正在执行退出清理或会话切换，请稍后重试");
        return;
    }
    struct na_wifi* w = app->wifi;
    na_json_t* body = na_web_parse_body(req);
    if (!na_json_is_object(body) || !na_json_is_bool(na_json_get(body, "enabled"))) {
        na_json_free(body);
        na_web_error_detail(res, 400, "enabled 必须为布尔值");
        return;
    }
    const bool enabled = na_json_bool(na_json_get(body, "enabled"), false);
    na_json_free(body);
    if (enabled == w->enabled) { na_web_json(res, 200, wifi_status_json(w)); return; }
    w->enabled = enabled;
    wifi_settings_save(w);
    if (enabled) {
        w->manual_offline = false;
        na_link_t link;
        w->link_up = wifi_link_now(app, &link);
        if (!w->link_up) {
            snprintf(w->last_error, sizeof w->last_error, "未检测到可用的 %s 网卡", secondary_nic_cn(app));
        } else {
            w->last_error[0] = '\0';
            if (app->active.enabled && app->active.auto_auth) wifi_begin(w, false);
        }
    } else {
        w->last_error[0] = '\0';
        w->stop_pending = w->inited;
    }
    na_web_json(res, 200, wifi_status_json(w));
}

void na_wifi_api_command(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = (na_web_t*)ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (app->shutdown_state != NA_SHUTDOWN_NONE || app->session_reinit_pending ||
        app->apply_pending || app->wifi->stop_pending) {
        na_web_error_detail(res, 409, "正在执行退出清理或会话切换，请稍后重试");
        return;
    }
    struct na_wifi* w = app->wifi;
    na_json_t* body = na_web_parse_body(req);
    const char* command = na_json_str(na_json_get(body, "command"));
    char cmd[32] = {0};
    if (command != NULL) snprintf(cmd, sizeof cmd, "%s", command);
    na_json_free(body);

    if (strcmp(cmd, "force_logout") == 0) {
        /* 只排队：真正的门户交互在 na_wifi_tick 中执行（HTTP 回调内同步等待会重入 HTTP 服务器）。 */
        if (w->force_logout_pending) { na_web_json(res, 200, wifi_status_json(w)); return; }
        if (!w->inited) {
            uint64_t size = 0, modified = 0;
            if (!na_pf_file_info(w->session_path, &size, &modified)) {
                char msg[96];
                snprintf(msg, sizeof msg, "没有可注销的 %s 会话", secondary_nic_cn(app));
                na_web_error_detail(res, 409, msg);
                return;
            }
            wifi_setup_engine(w);
        }
        na_session_t restored;
        if (w->engine.session.ticket[0] == '\0' && !na_engine_restore_session(&w->engine, true, &restored)) {
            char msg[96];
            snprintf(msg, sizeof msg, "没有可注销的 %s 会话", secondary_nic_cn(app));
            na_web_error_detail(res, 409, msg);
            return;
        }
        w->force_logout_pending = true;
        w->manual_offline = true;
        na_web_json(res, 200, wifi_status_json(w));
        return;
    }

    if ((strcmp(cmd, "connect") == 0 || strcmp(cmd, "reauth") == 0) && !app->active.enabled) {
        wifi_log(app, NA_LOG_WARN, "认证已停用，忽略副会话认证请求；请先在设置中启用认证并应用");
        na_web_error_detail(res, 409, "认证已停用，请先在设置中启用认证并应用");
        return;
    }

    if ((!w->enabled || !w->inited) && (strcmp(cmd, "connect") == 0 || strcmp(cmd, "reauth") == 0)) {
        na_link_t link;
        w->link_up = wifi_link_now(app, &link);
        if (!w->link_up) {
            char msg[96];
            snprintf(msg, sizeof msg, "%s 链路不可用", secondary_nic_cn(app));
            na_web_error_detail(res, 409, msg);
            return;
        }
        if (!w->enabled) {
            w->enabled = true;
            wifi_settings_save(w);
        }
        w->manual_offline = false;
        wifi_begin(w, false);
        na_web_json(res, 200, wifi_status_json(w));
        return;
    }
    if (!w->enabled || !w->inited) {
        char msg[128];
        snprintf(msg, sizeof msg, "%s 副会话未启用（或链路不可用）", secondary_nic_cn(app));
        na_web_error_detail(res, 409, msg);
        return;
    }

    na_command_t c;
    if (strcmp(cmd, "connect") == 0) c = NA_COMMAND_CONNECT;
    else if (strcmp(cmd, "disconnect") == 0) c = NA_COMMAND_DISCONNECT;
    else if (strcmp(cmd, "reauth") == 0) c = NA_COMMAND_REAUTH;
    else { na_web_error_detail(res, 400, "未知 command"); return; }
    if (c == NA_COMMAND_DISCONNECT) w->manual_offline = true;
    else w->manual_offline = false;
    na_engine_command(&w->engine, c);
    na_web_json(res, 200, wifi_status_json(w));
}
