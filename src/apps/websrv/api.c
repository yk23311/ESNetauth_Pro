#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "websrv.h"
#include "proxy.h"
#include "wifi.h"
#include "links.h"
#include "adapter_win32.h"
#include "platform_if/platform.h"
#include "session/persist.h"
#include "win32_internal.h"

#include <inttypes.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define JSON_TYPE "application/json; charset=utf-8"
#define PROBE_STALE_MS (2u * NA_STATE_INTERVAL_MS)
#define LOG_READ_LIMIT (8u * 1024u * 1024u)
#define CLEANUP_ATTEMPTS 2u
#define CLEANUP_TIMEOUT_MS 5000u
#define FORCE_LOGOUT_ATTEMPTS 3u

static const char* const log_files[] = {"netauth.log", "netauth.log.1"};

static bool session_file_exists(const na_web_t* app);
static uint32_t bounded_cleanup_timeout(const na_web_t* app);
static bool discard_expired_session(na_web_t* app);
static void update_timeouts(na_web_t* app);

static bool auth_mode_static(void) { return false; }
static bool auth_mode_dynamic(void) { return true; }

na_nic_t na_web_secondary_nic(const na_web_t* app)
{
    return app->main_nic == NA_NIC_WIFI ? NA_NIC_ETHERNET : NA_NIC_WIFI;
}

na_auth_mode_t na_web_main_auth(const na_web_t* app)
{
    return app->main_nic == NA_NIC_WIFI ? app->auth_wifi : app->auth_eth;
}

na_auth_mode_t na_web_secondary_auth(const na_web_t* app)
{
    return app->main_nic == NA_NIC_WIFI ? app->auth_eth : app->auth_wifi;
}

const char* na_web_nic_name(na_nic_t nic)
{
    return nic == NA_NIC_WIFI ? "wifi" : "ethernet";
}

const char* na_web_auth_name(na_auth_mode_t mode)
{
    return mode == NA_AUTH_MOBILE ? "mobile" : "windows";
}

static const char* auth_cn_name(na_auth_mode_t mode)
{
    return mode == NA_AUTH_MOBILE ? "移动端" : "Windows 端";
}

static const char* nic_cn_name(na_nic_t nic)
{
    return nic == NA_NIC_WIFI ? "Wi-Fi" : "以太网";
}

static na_auth_mode_t other_auth_mode(na_auth_mode_t mode)
{
    return mode == NA_AUTH_MOBILE ? NA_AUTH_WINDOWS : NA_AUTH_MOBILE;
}

static bool parse_nic(const char* s, na_nic_t* out)
{
    if (s == NULL) return false;
    if (strcmp(s, "ethernet") == 0) { *out = NA_NIC_ETHERNET; return true; }
    if (strcmp(s, "wifi") == 0) { *out = NA_NIC_WIFI; return true; }
    return false;
}

static bool parse_auth_mode(const char* s, na_auth_mode_t* out)
{
    if (s == NULL) return false;
    if (strcmp(s, "windows") == 0) { *out = NA_AUTH_WINDOWS; return true; }
    if (strcmp(s, "mobile") == 0) { *out = NA_AUTH_MOBILE; return true; }
    return false;
}

static bool main_select_link(void* ctx, const char* advertised_ipv4, na_link_t* out)
{
    const na_web_t* app = (const na_web_t*)ctx;
    const unsigned if_type = app->main_nic == NA_NIC_WIFI ? NA_IF_TYPE_WIFI : NA_IF_TYPE_ETHERNET;
    return na_win32_select_adapter_by_type(if_type, advertised_ipv4, out);
}

static void sessions_make_path(na_web_t* app, const char* config_path)
{
    char dir[900];
    snprintf(dir, sizeof dir, "%s", config_path != NULL ? config_path : "config.json");
    char* slash = strrchr(dir, '\\');
    char* alt = strrchr(dir, '/');
    if (alt != NULL && (slash == NULL || alt > slash)) slash = alt;
    if (slash != NULL) *slash = '\0';
    else snprintf(dir, sizeof dir, ".");
    snprintf(app->sessions_path, sizeof app->sessions_path, "%s\\sessions.json", dir);
}

static void sessions_settings_load(na_web_t* app)
{
    app->main_nic = NA_NIC_ETHERNET;
    app->auth_eth = NA_AUTH_WINDOWS;
    app->auth_wifi = NA_AUTH_MOBILE;
    char* raw = NULL;
    size_t len = 0;
    if (!na_pf_file_read(app->sessions_path, 65536, &raw, &len)) return;
    na_json_t* j = na_json_parse(raw, NULL, 0);
    if (j != NULL) {
        na_nic_t mn;
        if (parse_nic(na_json_str(na_json_get(j, "main_nic")), &mn)) app->main_nic = mn;
        const na_json_t* auth = na_json_get(j, "auth");
        if (na_json_is_object(auth)) {
            na_auth_mode_t ae, aw;
            if (parse_auth_mode(na_json_str(na_json_get(auth, "ethernet")), &ae)) app->auth_eth = ae;
            if (parse_auth_mode(na_json_str(na_json_get(auth, "wifi")), &aw)) app->auth_wifi = aw;
        }
        if (app->auth_eth == app->auth_wifi) app->auth_wifi = other_auth_mode(app->auth_eth);
        na_json_free(j);
    }
    free(raw);
}

static bool sessions_settings_save(na_web_t* app)
{
    na_json_writer_t w = {0};
    na_json_write(&w, "{\n\"main_nic\":\"%s\",\n\"auth\":{\n\"ethernet\":\"%s\",\n\"wifi\":\"%s\"\n}\n}\n",
                  na_web_nic_name(app->main_nic), na_web_auth_name(app->auth_eth), na_web_auth_name(app->auth_wifi));
    char* text = na_json_finish(&w);
    const bool ok = text != NULL && na_pf_file_replace_private(app->sessions_path, text, strlen(text));
    free(text);
    if (!ok) na_web_log(app, NA_LOG_WARN, "无法保存会话分配配置 sessions.json");
    return ok;
}

static void append_error_text(char* dst, size_t cap, const char* msg)
{
    if (dst == NULL || cap == 0 || msg == NULL || msg[0] == '\0') return;
    const size_t cur = strlen(dst);
    if (cur + 1 >= cap) return;
    snprintf(dst + cur, cap - cur, "%s%s", cur > 0 ? "；" : "", msg);
}

static char* sessions_config_json(const na_web_t* app, bool include_change, bool changed, bool swapped,
                                  const char* swap_message)
{
    na_json_writer_t w = {0};
    na_json_write(&w, "{\"main_nic\":\"%s\",\"secondary_nic\":\"%s\","
                      "\"auth\":{\"ethernet\":\"%s\",\"wifi\":\"%s\"},"
                      "\"main_auth\":\"%s\",\"secondary_auth\":\"%s\","
                      "\"reinit_pending\":%s,\"last_error\":",
                  na_web_nic_name(app->main_nic), na_web_nic_name(na_web_secondary_nic(app)),
                  na_web_auth_name(app->auth_eth), na_web_auth_name(app->auth_wifi),
                  na_web_auth_name(na_web_main_auth(app)), na_web_auth_name(na_web_secondary_auth(app)),
                  app->session_reinit_pending ? "true" : "false");
    na_json_write_string(&w, app->session_reinit_error);
    if (include_change) {
        na_json_write(&w, ",\"changed\":%s,\"swapped\":%s,\"swap_message\":",
                      changed ? "true" : "false", swapped ? "true" : "false");
        na_json_write_string(&w, swap_message != NULL ? swap_message : "");
    }
    na_json_write(&w, "}");
    return na_json_finish(&w);
}

static void sessions_config_get(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    const na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    na_web_json(res, 200, sessions_config_json(app, false, false, false, NULL));
}

static void sessions_config_post(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (app->apply_pending || app->force_logout_pending || app->session_reinit_pending ||
        app->shutdown_state != NA_SHUTDOWN_NONE) {
        na_web_error_detail(res, 409, "客户端正在处理其他会话操作，请稍后重试");
        return;
    }
    na_json_t* body = na_web_parse_body(req);
    if (!na_json_is_object(body)) {
        na_json_free(body);
        na_web_error_detail(res, 400, "请求体必须是 JSON 对象");
        return;
    }

    na_nic_t new_main = app->main_nic;
    na_auth_mode_t new_eth = app->auth_eth;
    na_auth_mode_t new_wifi = app->auth_wifi;
    bool has_eth = false, has_wifi = false, has_changed_nic = false;
    na_nic_t changed_nic = NA_NIC_ETHERNET;

    const na_json_t* mn_node = na_json_get(body, "main_nic");
    if (mn_node != NULL) {
        if (!parse_nic(na_json_str(mn_node), &new_main)) {
            na_json_free(body);
            na_web_error_detail(res, 400, "main_nic 只能是 ethernet 或 wifi");
            return;
        }
    }
    const na_json_t* cn_node = na_json_get(body, "changed_nic");
    if (cn_node != NULL) {
        if (!parse_nic(na_json_str(cn_node), &changed_nic)) {
            na_json_free(body);
            na_web_error_detail(res, 400, "changed_nic 只能是 ethernet 或 wifi");
            return;
        }
        has_changed_nic = true;
    }
    const na_json_t* auth_node = na_json_get(body, "auth");
    if (auth_node != NULL) {
        if (!na_json_is_object(auth_node)) {
            na_json_free(body);
            na_web_error_detail(res, 400, "auth 必须是对象");
            return;
        }
        const na_json_t* eth_node = na_json_get(auth_node, "ethernet");
        const na_json_t* wifi_node = na_json_get(auth_node, "wifi");
        if (eth_node != NULL) {
            if (!parse_auth_mode(na_json_str(eth_node), &new_eth)) {
                na_json_free(body);
                na_web_error_detail(res, 400, "auth.ethernet 只能是 windows 或 mobile");
                return;
            }
            has_eth = true;
        }
        if (wifi_node != NULL) {
            if (!parse_auth_mode(na_json_str(wifi_node), &new_wifi)) {
                na_json_free(body);
                na_web_error_detail(res, 400, "auth.wifi 只能是 windows 或 mobile");
                return;
            }
            has_wifi = true;
        }
    }
    na_json_free(body);

    bool swapped = false;
    if (new_eth == new_wifi) {
        swapped = true;
        if (has_eth && !has_wifi) {
            new_wifi = other_auth_mode(new_eth);
        } else if (!has_eth && has_wifi) {
            new_eth = other_auth_mode(new_wifi);
        } else if (has_changed_nic) {
            if (changed_nic == NA_NIC_WIFI) new_eth = other_auth_mode(new_wifi);
            else new_wifi = other_auth_mode(new_eth);
        } else if (new_eth == app->auth_eth && new_wifi != app->auth_wifi) {
            new_eth = other_auth_mode(new_wifi);
        } else {
            new_wifi = other_auth_mode(new_eth);
        }
    }

    char swap_msg[200] = {0};
    if (swapped) {
        snprintf(swap_msg, sizeof swap_msg, "认证方式冲突，已自动交换：以太网 → %s，Wi-Fi → %s",
                 auth_cn_name(new_eth), auth_cn_name(new_wifi));
    }

    const bool changed = new_main != app->main_nic || new_eth != app->auth_eth || new_wifi != app->auth_wifi;
    if (changed) {
        const na_nic_t old_main = app->main_nic;
        const na_auth_mode_t old_eth = app->auth_eth;
        const na_auth_mode_t old_wifi = app->auth_wifi;
        app->main_nic = new_main;
        app->auth_eth = new_eth;
        app->auth_wifi = new_wifi;

        if (!sessions_settings_save(app)) {
            app->main_nic = old_main;
            app->auth_eth = old_eth;
            app->auth_wifi = old_wifi;
            na_web_error_detail(res, 500, "保存会话分配配置 sessions.json 失败");
            return;
        }

        app->session_reinit_pending = true;
        app->session_reinit_error[0] = '\0';
        char logmsg[260];
        const char* action_desc = (app->active.enabled && app->active.auto_auth)
            ? "正在重新初始化并认证"
            : "正在重新初始化（认证未启用或自动认证已关闭，不自动连接）";
        snprintf(logmsg, sizeof logmsg, "会话分配已更新：主会话=%s(%s)，副会话=%s(%s)，%s",
                 nic_cn_name(app->main_nic), auth_cn_name(na_web_main_auth(app)),
                 nic_cn_name(na_web_secondary_nic(app)), auth_cn_name(na_web_secondary_auth(app)),
                 action_desc);
        na_web_log(app, NA_LOG_INFO, logmsg);
    }

    na_web_json(res, 200, sessions_config_json(app, true, changed, swapped, swap_msg));
}

static bool logout_main_best_effort(na_web_t* app, char* err, size_t errcap)
{
    if (err != NULL && errcap > 0) err[0] = '\0';
    na_engine_t* e = &app->engine;
    if (na_engine_expire_remaining_ms(e) == 0 && na_engine_expire_local(e)) return true;
    if (e->session.ticket[0] != '\0') {
        const na_exchange_t reply = na_engine_force_logout(e, &e->session);
        const bool ok = na_exchange_term_confirmed(reply) && !e->logout_store_delete_failed;
        if (!ok && err != NULL && errcap > 0) {
            snprintf(err, errcap, "%s",
                     !na_exchange_term_confirmed(reply)
                         ? "主会话注销未确认"
                         : "主会话已注销，但残留文件 session.json 删除失败");
        }
        return ok;
    }
    if (session_file_exists(app)) {
        if (discard_expired_session(app)) return true;
        na_session_t restored;
        if (na_engine_restore_session(e, true, &restored)) {
            const na_exchange_t reply = na_engine_force_logout(e, &restored);
            const bool ok = na_exchange_term_confirmed(reply) && !e->logout_store_delete_failed;
            if (!ok && err != NULL && errcap > 0) {
                snprintf(err, errcap, "%s",
                         !na_exchange_term_confirmed(reply)
                             ? "主会话残留注销未确认"
                             : "主会话残留已注销，但文件删除失败");
            }
            return ok;
        }
        e->term_status = NA_TERM_UNVERIFIED;
        if (err && errcap) snprintf(err, errcap, "无法确认原网卡、门户或账号，已保留主会话记录");
        return false;
    }
    return true;
}

static void session_reinit_step(na_web_t* app)
{
    app->session_reinit_error[0] = '\0';

    /* 1) Best-effort logout of old main session. */
    char main_err[160] = {0};
    if (!logout_main_best_effort(app, main_err, sizeof main_err)) {
        append_error_text(app->session_reinit_error, sizeof app->session_reinit_error, main_err);
    }

    /* 2) Best-effort logout and re-init of secondary session. */
    bool sec_logout_ok = true;
    char sec_err[160] = {0};
    na_wifi_reinit_for_session_change(app, &sec_logout_ok, sec_err, sizeof sec_err);
    if (sec_err[0] != '\0') {
        append_error_text(app->session_reinit_error, sizeof app->session_reinit_error, sec_err);
    }

    /* 3) Re-init main engine with new NIC and auth channel. */
    na_flow_t flow = app->engine.flow;
    const na_url_t probe = app->engine.probe;
    na_flow_session_release(&app->engine.flow, &app->engine.session);
    flow.platform_uses_dynamic = na_web_main_auth(app) == NA_AUTH_MOBILE ? auth_mode_dynamic : auth_mode_static;
    if (!app->custom_link) {
        flow.select_link = main_select_link;
        flow.link_ctx = app;
    }
    na_engine_init(&app->engine, &flow, &probe, na_web_log, app);
    app->engine.flow.config = &app->active;
    app->engine.flow.session_path = app->session_path != NULL ? app->session_path : "";
    update_timeouts(app);
    app->online_probe_seen = false;
    app->online_probe_due = 0;
    app->cleanup_pending = false;

    if (!app->custom_link && !app->engine.probe_link_known) {
        char nic_err[128];
        snprintf(nic_err, sizeof nic_err, "主会话网卡不可用（未检测到已连接的 %s 网卡）", nic_cn_name(app->main_nic));
        append_error_text(app->session_reinit_error, sizeof app->session_reinit_error, nic_err);
    }

    if (app->active.enabled && app->active.auto_auth && na_config_has_credentials(&app->active)) {
        app->manual_offline = false;
        na_engine_command(&app->engine, NA_COMMAND_CONNECT);
    }

    /* 4) Restart proxy core if running so main-leg dialer & delay groups update. */
    char proxy_err[200] = {0};
    if (!na_proxy_on_main_nic_changed(app, proxy_err, sizeof proxy_err) && proxy_err[0] != '\0') {
        append_error_text(app->session_reinit_error, sizeof app->session_reinit_error, proxy_err);
    }

    app->session_reinit_pending = false;
    if (app->session_reinit_error[0] != '\0') {
        na_web_log(app, NA_LOG_WARN, app->session_reinit_error);
    }
}

static const char* shutdown_state_name(na_shutdown_state_t s)
{
    switch (s) {
        case NA_SHUTDOWN_RUNNING: return "running";
        case NA_SHUTDOWN_DONE: return "done";
        default: return "idle";
    }
}

static char* shutdown_status_json(const na_web_t* app)
{
    na_json_writer_t w = {0};
    na_json_write(&w,
        "{\"state\":\"%s\",\"ok\":%s,\"pid\":%lu,\"exit_requested\":%s,"
        "\"system_proxy_closed\":%s,\"tun_closed\":%s,\"mihomo_stopped\":%s,"
        "\"main_logout_ok\":%s,\"secondary_logout_ok\":%s,\"main_logout_error\":",
        shutdown_state_name(app->shutdown_state),
        app->shutdown_ok ? "true" : "false",
        (unsigned long)GetCurrentProcessId(),
        app->exit_requested ? "true" : "false",
        app->shutdown_system_proxy_closed ? "true" : "false",
        app->shutdown_tun_closed ? "true" : "false",
        app->shutdown_mihomo_stopped ? "true" : "false",
        app->shutdown_main_logout_ok ? "true" : "false",
        app->shutdown_secondary_logout_ok ? "true" : "false");
    na_json_write_string(&w, app->shutdown_main_error);
    na_json_write(&w, ",\"secondary_logout_error\":");
    na_json_write_string(&w, app->shutdown_secondary_error);
    na_json_write(&w, ",\"message\":");
    na_json_write_string(&w, app->shutdown_message);
    na_json_write(&w, "}");
    return na_json_finish(&w);
}

static void shutdown_status_get(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    const na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    na_web_json(res, 200, shutdown_status_json(app));
}

static void shutdown_post(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true)) return;

    bool want_exit = false;
    bool want_cancel = false;
    if (req->body_len > 0) {
        na_json_t* body = na_web_parse_body(req);
        if (!na_json_is_object(body)) {
            na_json_free(body);
            na_web_error_detail(res, 400, "请求体必须是合法 JSON 对象");
            return;
        }
        want_exit = na_json_bool(na_json_get(body, "exit"), false);
        want_cancel = na_json_bool(na_json_get(body, "cancel"), false);
        na_json_free(body);
    }

    if (want_cancel) {
        if (app->exit_requested) {
            na_web_error_detail(res, 409, "已确认退出，无法取消");
            return;
        }
        app->exit_after_shutdown = false;
        /* A transport wait can re-enter this handler during cleanup. Finish the
           in-flight operation before accepting another connection command. */
        app->cancel_after_shutdown = app->shutdown_started;
        if (!app->shutdown_started) {
            app->shutdown_state = NA_SHUTDOWN_NONE;
            app->shutdown_message[0] = '\0';
        }
        na_web_json(res, app->shutdown_started ? 202 : 200, shutdown_status_json(app));
        return;
    }

    if (want_exit && app->shutdown_state == NA_SHUTDOWN_DONE) {
        app->exit_requested = true;
        app->exit_deadline_ms = na_pf_monotonic_ms() + 200u;
        na_web_log(app, NA_LOG_INFO, "收到退出确认，正在停止本地核心服务");
        na_web_json(res, 200, shutdown_status_json(app));
        return;
    }

    if (app->shutdown_state == NA_SHUTDOWN_RUNNING) {
        if (want_exit && !app->cancel_after_shutdown) app->exit_after_shutdown = true;
        na_web_json(res, 202, shutdown_status_json(app));
        return;
    }

    app->shutdown_state = NA_SHUTDOWN_RUNNING;
    app->shutdown_ok = false;
    app->shutdown_system_proxy_closed = false;
    app->shutdown_tun_closed = false;
    app->shutdown_mihomo_stopped = false;
    app->shutdown_main_logout_ok = false;
    app->shutdown_secondary_logout_ok = false;
    app->shutdown_main_error[0] = '\0';
    app->shutdown_secondary_error[0] = '\0';
    snprintf(app->shutdown_message, sizeof app->shutdown_message, "正在执行退出清理…");
    app->exit_after_shutdown = want_exit;
    na_web_log(app, NA_LOG_INFO, "收到安全退出请求，开始关闭代理并注销校园网会话");
    na_web_json(res, 202, shutdown_status_json(app));
}

static void shutdown_step(na_web_t* app)
{
    app->shutdown_started = true;
    if (app->apply_pending) na_http_server_cancel_port(app->server);
    /* 1-3) Close system proxy, disable TUN, stop mihomo. */
    na_proxy_cleanup_for_shutdown(app->proxy, &app->shutdown_system_proxy_closed,
                                  &app->shutdown_tun_closed, &app->shutdown_mihomo_stopped);

    /* All physical sessions are owned by the inventory in the desktop host. */
    app->manual_offline = true;
    app->cleanup_pending = false;
    app->force_logout_pending = false;
    app->apply_pending = false;
    app->session_reinit_pending = false;
    if (app->links) {
        app->shutdown_main_logout_ok=na_links_shutdown(app,app->shutdown_main_error,sizeof app->shutdown_main_error);
        app->shutdown_secondary_logout_ok=true;
    } else {
        app->shutdown_main_logout_ok = logout_main_best_effort(app, app->shutdown_main_error,
                                                               sizeof app->shutdown_main_error);
        app->engine.pending = NA_COMMAND_NONE;
        if (app->engine.status != NA_ENGINE_STOPPED) app->engine.status = NA_ENGINE_MANUAL;

        /* 4b) Logout secondary auth session. */
        na_wifi_logout_for_shutdown(app, &app->shutdown_secondary_logout_ok,
                                    app->shutdown_secondary_error, sizeof app->shutdown_secondary_error);

    }
    app->shutdown_ok = app->shutdown_system_proxy_closed &&
                       app->shutdown_tun_closed &&
                       app->shutdown_mihomo_stopped &&
                       app->shutdown_main_logout_ok &&
                       app->shutdown_secondary_logout_ok;
    app->shutdown_message[0] = '\0';
    if (app->shutdown_ok) {
        snprintf(app->shutdown_message, sizeof app->shutdown_message, "已完成代理清理和所有会话注销");
        na_web_log(app, NA_LOG_INFO, app->shutdown_message);
    } else {
        if (!app->shutdown_system_proxy_closed)
            append_error_text(app->shutdown_message, sizeof app->shutdown_message, "关闭系统代理失败");
        if (!app->shutdown_tun_closed)
            append_error_text(app->shutdown_message, sizeof app->shutdown_message, "关闭 TUN 虚拟网卡未确认");
        if (!app->shutdown_mihomo_stopped)
            append_error_text(app->shutdown_message, sizeof app->shutdown_message, "停止代理内核 mihomo 未确认");
        if (app->shutdown_main_error[0] != '\0')
            append_error_text(app->shutdown_message, sizeof app->shutdown_message, app->shutdown_main_error);
        if (app->shutdown_secondary_error[0] != '\0')
            append_error_text(app->shutdown_message, sizeof app->shutdown_message, app->shutdown_secondary_error);
        if (app->shutdown_message[0] == '\0')
            snprintf(app->shutdown_message, sizeof app->shutdown_message, "部分退出清理或会话注销未确认");
        na_web_log(app, NA_LOG_WARN, app->shutdown_message);
    }

    app->shutdown_started = false;
    if (app->cancel_after_shutdown) {
        app->cancel_after_shutdown = false;
        app->shutdown_state = NA_SHUTDOWN_NONE;
        return;
    }
    app->shutdown_state = NA_SHUTDOWN_DONE;
    if (app->exit_after_shutdown) {
        app->exit_requested = true;
        app->exit_deadline_ms = na_pf_monotonic_ms() + 200u;
    }
}

static const char* boolean(bool value)
{
    return value ? "true" : "false";
}

enum loopback_host { LOOPBACK_NAME, LOOPBACK_IPV4, LOOPBACK_IPV6 };

static bool loopback_authority(const char* text, enum loopback_host* host, unsigned* port)
{
    if (text == NULL || *text == '\0') return false;
    const char* end;
    if (*text == '[') {
        char address[46];
        end = strchr(text, ']');
        if (end == NULL || (size_t)(end - text) > sizeof(address)) return false;
        const size_t len = (size_t)(end - text - 1);
        memcpy(address, text + 1, len);
        address[len] = '\0';
        if (!na_win32_is_ipv6_loopback(address)) return false;
        *host = LOOPBACK_IPV6;
        ++end;
    } else {
        end = strchr(text, ':');
        if (end == NULL) end = text + strlen(text);
        if (end - text != 9) return false;
        if (_strnicmp(text, "localhost", 9) == 0) *host = LOOPBACK_NAME;
        else if (strncmp(text, "127.0.0.1", 9) == 0) *host = LOOPBACK_IPV4;
        else return false;
    }
    *port = 80;
    if (*end == '\0') return true;
    if (*end++ != ':' || *end == '\0') return false;
    *port = 0;
    for (; *end != '\0'; ++end) {
        if (*end < '0' || *end > '9') return false;
        *port = *port * 10 + (unsigned)(*end - '0');
        if (*port > UINT16_MAX) return false;
    }
    return *port != 0;
}

static bool same_origin(const char* origin, enum loopback_host host, unsigned host_port)
{
    if (_strnicmp(origin, "http://", 7) != 0) return false;
    enum loopback_host origin_host;
    unsigned origin_port;
    return loopback_authority(origin + 7, &origin_host, &origin_port) &&
           origin_host == host && origin_port == host_port;
}

static const char* skip_ows(const char* p)
{
    return p + strspn(p, " \t");
}

static const char* token_end(const char* p)
{
    return p + strspn(p, "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$%&'*+-.^_`|~");
}

static const char* parameter_value_end(const char* p)
{
    if (*p != '"') {
        const char* end = token_end(p);
        return end == p ? NULL : end;
    }
    for (++p; *p != '\0'; ++p) {
        if (*p == '"') return p + 1;
        if (*p == '\\' && *++p == '\0') break;
    }
    return NULL;
}

static bool json_content_type(const char* type)
{
    static const char json[] = "application/json";
    if (type == NULL || _strnicmp(type, json, sizeof(json) - 1) != 0) return false;
    const char* p = skip_ows(type + sizeof(json) - 1);
    while (*p == ';') {
        const char* name = skip_ows(p + 1);
        p = token_end(name);
        if (p == name || *p++ != '=') return false;
        p = parameter_value_end(p);
        if (p == NULL) return false;
        p = skip_ows(p);
    }
    return *p == '\0';
}

static bool request_allowed(const na_web_t* app, const na_http_request_in_t* req, bool mutation)
{
    if (app->api_token && strncmp(req->path, "/api/", 5) == 0 &&
        (!req->api_token || strcmp(req->api_token, app->api_token) != 0)) return false;
    if (!(app->active.web_external_acc && na_http_server_external(app->server))) {
        enum loopback_host host;
        unsigned host_port;
        if (!loopback_authority(req->host, &host, &host_port)) return false;
        if (req->origin != NULL && !same_origin(req->origin, host, host_port)) return false;
    }
    return !mutation || json_content_type(req->content_type);
}

bool na_web_guard(const na_web_t* app, const na_http_request_in_t* req, na_http_reply_t* res, bool mutation)
{
    if (request_allowed(app, req, mutation)) return true;
    na_web_log((void*)app, NA_LOG_WARN, "拒绝来源不明的本地 API 请求");
    na_web_error(res, 403);
    return false;
}

void na_web_error(na_http_reply_t* res, unsigned status)
{
    const char* json = "{\"error\":\"internal_error\"}";
    switch (status) {
        case 400: json = "{\"error\":\"invalid_request\"}"; break;
        case 403: json = "{\"error\":\"forbidden\"}"; break;
        case 404: json = "{\"error\":\"not_found\"}"; break;
        case 409: json = "{\"error\":\"conflict\"}"; break;
        case 422: json = "{\"error\":\"invalid_configuration\"}"; break;
    }
    na_http_reply_copy(res, status, JSON_TYPE, json, strlen(json));
}

void na_web_error_detail(na_http_reply_t* res, unsigned status, const char* message)
{
    na_json_writer_t w = {0};
    na_json_write(&w, "{\"error\":\"request_refused\",\"message\":");
    na_json_write_string(&w, message);
    na_json_write(&w, "}");
    na_web_json(res, status, na_json_finish(&w));
}

void na_web_json(na_http_reply_t* res, unsigned status, char* json)
{
    if (json == NULL) na_web_error(res, 500);
    else na_http_reply_take(res, status, JSON_TYPE, json, strlen(json));
}

na_json_t* na_web_parse_body(const na_http_request_in_t* req)
{
    if (req->body == NULL || req->body_len == 0) return NULL;
    if (memchr(req->body, 0, req->body_len) != NULL) return NULL;
    return na_json_parse(req->body, NULL, 0);
}

static uint64_t clock_now(const na_web_t* app)
{
    return app->engine.flow.clock(app->engine.flow.clock_ctx);
}

struct network {
    const char* internet;
    const char* probe;
    unsigned status;
    bool stale;
};

static const char* probe_state_text(na_portal_state_t state)
{
    switch (state) {
        case NA_PORTAL_OPEN:
        case NA_PORTAL_AUTH: return "ok";
        case NA_PORTAL_TIMEOUT: return "timeout";
        case NA_PORTAL_FAILED: return "failed";
    }
    return "failed";
}

static struct network network_state(const na_web_t* app)
{
    const na_engine_t* e = &app->engine;
    const bool online = e->status == NA_ENGINE_ONLINE;
    const bool online_probe = online && app->online_probe_seen &&
                              app->online_generation == e->generation;
    const bool seen = online_probe || e->probe_seen;
    const uint64_t at = online_probe ? app->online_probe_at : e->probe_at_ms;
    const uint64_t now = clock_now(app);
    if (!seen || now < at || now - at >= PROBE_STALE_MS) {
        return (struct network){"down", "stale", 503, true};
    }

    const na_portal_state_t state = online_probe ? app->online_probe : e->last_probe;
    const char* probe = probe_state_text(state);
    if (state == NA_PORTAL_OPEN || (online && na_engine_session_live(e))) {
        return (struct network){"up", probe, 204, false};
    }
    if (state == NA_PORTAL_AUTH && !online) {
        return (struct network){"captive", probe, 302, false};
    }
    return (struct network){"down", probe, 503, false};
}

static const char* logout_result(const na_web_t* app)
{
    if (app->force_logout_pending) return "pending";
    switch (app->engine.term_status) {
        case NA_TERM_UNVERIFIED: return "unverified";
        case NA_TERM_LOCAL_EXPIRED: return "local_expired";
        case NA_TERM_CONFIRMED: return app->engine.logout_store_delete_failed ? "delete_failed" : "confirmed";
        case NA_TERM_UNCONFIRMED: return "retry";
        default: return "none";
    }
}

static void status_auth(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    const na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    const na_engine_t* e = &app->engine;
    const struct network n = network_state(app);
    const bool reachable = e->status != NA_ENGINE_STOPPED;
    const bool logout_pending = (e->term_status == NA_TERM_UNCONFIRMED && e->session.ticket[0] != '\0') ||
        (e->status != NA_ENGINE_ONLINE && e->status != NA_ENGINE_PROBING &&
         session_file_exists(app));
    na_json_writer_t w = {0};
    na_json_write(&w,
        "{\"logout_result\":\"%s\",\"status\":%s,\"reachable\":%s,\"offline\":%s,\"logout_attempted\":%s,"
        "\"logout_confirmed\":%s,\"logout_pending\":%s,\"force_logout_pending\":%s,"
        "\"force_logout_ok\":%s,\"force_logout_store_delete_failed\":%s,\"probe\":\"%s\","
        "\"network\":{\"internet\":\"%s\",\"probe\":\"%s\","
        "\"stale\":%s,\"configured\":%s,\"service_reachable\":%s}}",
        logout_result(app), boolean(e->status == NA_ENGINE_ONLINE), boolean(reachable), boolean(app->manual_offline),
        boolean(e->term_status == NA_TERM_CONFIRMED || e->term_status == NA_TERM_UNCONFIRMED),
        boolean(e->term_status == NA_TERM_CONFIRMED),
        boolean(logout_pending), boolean(app->force_logout_pending), boolean(app->force_logout_ok),
        boolean(app->force_logout_store_delete_failed), n.probe, n.internet, n.probe, boolean(n.stale),
        boolean(na_config_has_credentials(&app->active)), boolean(reachable));
    na_web_json(res, 200, na_json_finish(&w));
}

static void status_online(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    if (!na_web_guard(ctx, req, res, false)) return;
    /* The status itself is the probe result. No Location header, so fetch can observe 302. */
    res->status = network_state(ctx).status;
}

static void status_sys(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    const na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    const na_engine_t* e = &app->engine;
    const struct na_config* cfg = &app->active;
    const bool live_portal = e->probe_seen && e->last_portal.base.host[0] != '\0';
    const bool reauth = e->pending == NA_COMMAND_REAUTH;
    na_json_writer_t w = {0};
    na_json_write(&w, "{\"version\":\"%s\",\"uptime_ms\":%" PRIu64 ",\"log_level\":%u,\"log_dir\":",
                  NA_VERSION, clock_now(app) - app->started_ms, cfg->log_lv);
    na_json_write_string(&w, cfg->log_dir);
    na_json_write(&w, ",\"config_file\":");
    na_json_write_string(&w, app->config_path);
    na_json_write(&w, ",\"apply_pending\":%s", boolean(app->apply_pending));
    na_json_write(&w, ",\"ip_changed\":%s", boolean(e->ip_changed));
    na_json_write(&w, ",\"active_revision\":%" PRId32, cfg->revision);
    na_json_write(&w, ",\"preferred_web_port\":%u,\"listening_web_port\":%u",
                  (unsigned)cfg->web_port, (unsigned)na_http_server_port(app->server));
    na_json_write(&w, ",\"program_enabled\":%s,\"configured\":%s,\"config_corrupt\":%s,"
                  "\"restart_pending\":%s,\"account_count\":%zu,\"thread_count\":%zu,\"portal_live\":",
                  boolean(cfg->enabled), boolean(na_config_has_credentials(cfg)), boolean(app->config_corrupt),
                  boolean(app->apply_pending || app->saved.revision != cfg->revision), cfg->account_count,
                  1+na_links_worker_count(app));
    na_json_write_string(&w, live_portal ? e->last_portal.base.host : cfg->portal);
    na_json_write(&w,
        ",\"portal_live_port\":%u,\"portal_source\":\"%s\",\"force_auth_pending\":%s,"
        "\"force_auth_flag\":%s,\"manual_offline\":%s}",
        (unsigned)(live_portal ? e->last_portal.base.port : cfg->portal_port),
        live_portal && e->last_portal.from_redirect ? "dhcp" : "config",
        boolean(reauth), boolean(reauth), boolean(app->manual_offline));
    na_web_json(res, 200, na_json_finish(&w));
}

static int hex_digit(char ch)
{
    if (ch >= '0' && ch <= '9') return ch - '0';
    if (ch >= 'a' && ch <= 'f') return ch - 'a' + 10;
    if (ch >= 'A' && ch <= 'F') return ch - 'A' + 10;
    return -1;
}

static const char* log_name(const char* query)
{
    if (strncmp(query, "file=", 5) != 0) return NULL;
    char name[32];
    size_t len = 0;
    for (const char* p = query + 5; *p != '\0'; ++p) {
        if (len + 1 == sizeof(name)) return NULL;
        if (*p == '%') {
            if (p[1] == '\0' || p[2] == '\0') return NULL;
            const int high = hex_digit(p[1]);
            const int low = hex_digit(p[2]);
            if (high < 0 || low < 0 || (high == 0 && low == 0)) return NULL;
            name[len++] = (char)((high << 4) | low);
            p += 2;
        } else name[len++] = *p;
    }
    name[len] = '\0';
    for (size_t i = 0; i < sizeof(log_files) / sizeof(*log_files); ++i) {
        if (strcmp(name, log_files[i]) == 0) return log_files[i];
    }
    return NULL;
}

static bool log_file_info(const char* dir, const char* name, char path[1100], uint64_t* size, uint64_t* modified)
{
    const int n = snprintf(path, 1100, "%s/%s", dir, name);
    return n > 0 && n < 1100 && na_pf_file_info(path, size, modified);
}

static void logs(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    const na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    const char* dir = app->active.log_dir;
    char path[1100];
    uint64_t size, modified;
    if (req->query[0] != '\0') {
        const char* name = log_name(req->query);
        char* data;
        size_t len;
        if (name != NULL && log_file_info(dir, name, path, &size, &modified) &&
            na_pf_file_read(path, LOG_READ_LIMIT, &data, &len)) {
            na_http_reply_take(res, 200, "text/plain; charset=utf-8", data, len);
        } else na_web_error(res, 404);
        return;
    }

    na_json_writer_t w = {0};
    na_json_write(&w, "{\"dir\":");
    na_json_write_string(&w, dir);
    na_json_write(&w, ",\"current\":\"%s\",\"files\":[", log_files[0]);
    bool comma = false;
    for (size_t i = 0; i < sizeof(log_files) / sizeof(*log_files); ++i) {
        if (!log_file_info(dir, log_files[i], path, &size, &modified)) continue;
        na_json_write(&w, "%s{\"name\":\"%s\",\"size\":%" PRIu64 ",\"mtime\":%" PRIu64 ",\"current\":%s}",
                      comma ? "," : "", log_files[i], size, modified, boolean(i == 0));
        comma = true;
    }
    na_json_write(&w, "]}");
    na_web_json(res, 200, na_json_finish(&w));
}

static void apply_config(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true)) return;
    na_json_t* body = na_web_parse_body(req);
    const bool requested = na_json_bool(na_json_get(body, "apply"), false);
    na_json_free(body);
    if (!requested) na_web_error(res, 400);
    else if (na_links_busy(app)) na_web_error(res,409);
    else if (app->apply_pending || app->force_logout_pending || app->session_reinit_pending ||
             app->shutdown_state != NA_SHUTDOWN_NONE || app->engine.pending != NA_COMMAND_NONE) na_web_error(res, 409);
    else if (!na_web_reload_saved(app)) na_web_error(res, 422);
    else if ((app->saved.web_port != app->active.web_port || na_http_server_using_fallback(app->server)) &&
             !na_http_server_prepare_port(app->server, app->saved.web_port))
        na_web_error_detail(res, 409, "无法分配本地 API 端口，仍使用原监听地址");
    else {
        app->staged = app->saved;
        app->apply_pending = true;
        res->status = 204;
    }
}

static void connection_command(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true)) return;
    if (app->apply_pending || app->force_logout_pending || app->session_reinit_pending ||
        app->shutdown_state != NA_SHUTDOWN_NONE || app->engine.pending != NA_COMMAND_NONE) {
        na_web_error(res, 409);
        return;
    }
    na_command_t cmd = NA_COMMAND_REAUTH;
    if (strcmp(req->path, "/api/connect") == 0) cmd = NA_COMMAND_CONNECT;
    else if (strcmp(req->path, "/api/disconnect") == 0) cmd = NA_COMMAND_DISCONNECT;
    if (cmd != NA_COMMAND_DISCONNECT && !app->active.enabled) {
        na_web_log(app, NA_LOG_WARN, "认证已停用，忽略认证请求；请先在设置中启用认证并应用");
        na_web_error_detail(res, 409, "认证已停用，请先在设置中启用认证并应用");
        return;
    }
    if (cmd == NA_COMMAND_CONNECT || cmd == NA_COMMAND_REAUTH) app->cleanup_pending = false;
    app->manual_offline = cmd == NA_COMMAND_DISCONNECT;
    na_engine_command(&app->engine, cmd);
    res->status = 204;
}

static void force_logout(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, true)) return;

    if (app->force_logout_pending || app->apply_pending || app->session_reinit_pending ||
        app->shutdown_state != NA_SHUTDOWN_NONE) {
        na_web_error_detail(res, 409, "客户端正在处理校园网请求，请稍后重试");
        return;
    }
    if (app->engine.session.ticket[0] == '\0' && !session_file_exists(app)) {
        na_web_error_detail(res, 409, "没有可注销的会话");
        return;
    }
    app->cleanup_pending = false;
    if (app->engine.session.ticket[0] == '\0') {
        na_session_t restored;
        if (!na_session_store_expired(app->session_path, app->engine.flow.config) &&
            !na_engine_restore_session(&app->engine, true, &restored)) {
            app->force_logout_ok = false;
            app->force_logout_store_delete_failed = false;
            app->engine.term_status = NA_TERM_UNVERIFIED;
            na_web_error_detail(res, 409, "无法确认原网卡、门户或账号，已保留会话记录");
            return;
        }
    }
    app->force_logout_pending = true;
    app->force_logout_ok = false;
    app->force_logout_store_delete_failed = false;
    app->force_logout_attempts = 0;
    app->force_logout_due_ms = 0;
    static const char body[] = "{\"queued\":true}";
    na_http_reply_copy(res, 202, JSON_TYPE, body, sizeof(body) - 1);
}

/* The Win32 transport pumps local HTTP waits while the tick talks to the portal. */
static void force_logout_step(na_web_t* app)
{
    if (clock_now(app) < app->force_logout_due_ms) return;
    app->cleanup_pending = false;
    na_engine_t* e = &app->engine;
    na_session_t restored;
    const na_session_t* session = &e->session;
    if (na_engine_expire_remaining_ms(e) == 0 || (!session->ticket[0] && discard_expired_session(app))) {
        if (session->ticket[0]) (void)na_engine_expire_local(e);
        app->force_logout_pending = false;
        app->force_logout_ok = false;
        app->force_logout_store_delete_failed = e->logout_store_delete_failed;
        return;
    }
    if (session->ticket[0] == '\0') {
        if (!na_engine_restore_session(e, true, &restored)) {
            app->force_logout_pending = false;
            e->term_status = NA_TERM_UNVERIFIED;
            na_web_log(app, NA_LOG_WARN, "强制注销未确认，已保留会话记录");
            return;
        }
        session = &restored;
    }

    ++app->force_logout_attempts;
    const na_exchange_t reply = na_flow_session_request(&e->flow, session, NA_EP_TERM, e->flow.timeout_ms);
    const bool confirmed = na_exchange_term_confirmed(reply);
    if (!confirmed && app->force_logout_attempts < FORCE_LOGOUT_ATTEMPTS) {
        app->force_logout_due_ms = clock_now(app) + app->force_logout_attempts * 1000u;
        return;
    }
    na_engine_finish_force_logout(e, session, reply);
    app->force_logout_pending = false;
    e->pending = NA_COMMAND_NONE;
    if (confirmed) {
        app->manual_offline = true;
        app->online_probe_seen = false;
        app->online_probe_due = 0;
        app->force_logout_store_delete_failed = e->logout_store_delete_failed;
        app->force_logout_ok = !e->logout_store_delete_failed;
        if (app->force_logout_ok) na_web_log(app, NA_LOG_INFO, "强制注销完成");
    } else {
        na_web_log(app, NA_LOG_WARN, "强制注销失败：门户未确认注销");
    }
}

void na_web_log(void* ctx, na_log_level_t level, const char* message)
{
    const na_web_t* app = ctx;
    if (level <= NA_LOG_INFO) na_win32_console_line(message);
    if (!na_log_write(app->active.log_dir, app->active.log_lv, level, message)) {
        fputs("Could not append to the web service log\n", stderr);
    }
}

static void report_applied_config(na_web_t* app)
{
    const struct na_config* cfg = &app->active;
    const uint16_t actual = na_http_server_port(app->server);
    if (actual != cfg->web_port && na_http_server_using_fallback(app->server)) {
        char line[160];
        snprintf(line, sizeof(line), "本地 API 首选端口 %u 已被占用或保留，已自动切换至 127.0.0.1:%u",
                 (unsigned)cfg->web_port, (unsigned)actual);
        na_web_log(app, NA_LOG_WARN, line);
    }
    const char* message = "配置已应用";
    if (!cfg->enabled) {
        message = na_config_has_credentials(cfg) ? "配置已应用，认证已停用"
            : "配置已应用，认证已停用。请在「设置」中填写账号和密码并启用认证。";
    } else if (!cfg->auto_auth) {
        message = "配置已应用，自动认证与重连已关闭（请手动连接）";
    }
    na_web_log(app, NA_LOG_INFO, message);
}

static void update_timeouts(na_web_t* app)
{
    app->engine.flow.probe_timeout_ms = app->active.conn_timeout * 1000u;
    app->engine.flow.timeout_ms = app->active.op_timeout * 1000u;
}

static bool session_file_exists(const na_web_t* app)
{
    uint64_t size, modified;
    return app->session_path != NULL && na_pf_file_info(app->session_path, &size, &modified);
}

static uint32_t bounded_cleanup_timeout(const na_web_t* app)
{
    const uint32_t op = app->engine.flow.timeout_ms;
    return (op != 0 && op < CLEANUP_TIMEOUT_MS) ? op : CLEANUP_TIMEOUT_MS;
}

static bool discard_expired_session(na_web_t* app)
{
    if (app->session_path == NULL || !session_file_exists(app)) return false;
    if (!na_session_store_expired(app->session_path, app->engine.flow.config)) return false;
    if (!na_session_store_delete(app->session_path)) return false;
    app->engine.logout_store_delete_failed = false;
    app->engine.term_status = NA_TERM_LOCAL_EXPIRED;
    na_web_log(app, NA_LOG_INFO, "已清理过期的本地记录，门户状态未知");
    return true;
}

static void cleanup_step(na_web_t* app)
{
    if (!app->cleanup_pending) return;
    if (clock_now(app) < app->cleanup_due_ms) return;
    if (discard_expired_session(app)) {
        app->cleanup_pending = false;
        return;
    }
    na_session_t restored;
    if (!na_engine_restore_session(&app->engine, false, &restored)) {
        app->engine.term_status = NA_TERM_UNVERIFIED;
        app->cleanup_pending = false;
        return;
    }

    char message[128];
    snprintf(message, sizeof(message), "发现上次未注销的会话，尝试注销（第 %u 次）", ++app->cleanup_attempt);
    na_web_log(app, NA_LOG_INFO, message);
    const na_flow_t* flow = &app->engine.flow;
    const na_exchange_t reply = na_flow_session_request(flow, &restored, NA_EP_TERM,
                                                        bounded_cleanup_timeout(app));
    if (na_exchange_term_confirmed(reply)) {
        app->cleanup_pending = false;
        app->engine.term_status = NA_TERM_CONFIRMED;
        app->engine.logout_store_delete_failed = !na_session_store_delete(app->session_path);
        na_web_log(app, app->engine.logout_store_delete_failed ? NA_LOG_WARN : NA_LOG_INFO,
                   app->engine.logout_store_delete_failed ? "门户已确认注销，但无法删除残留会话文件 session.json"
                                                          : "残留会话已注销");
    } else if (app->cleanup_attempt >= CLEANUP_ATTEMPTS) {
        app->cleanup_pending = false;
        app->engine.term_status = NA_TERM_UNCONFIRMED;
        snprintf(message, sizeof(message), "残留会话注销失败（HTTP %ld），可在客户端点击“强制注销”重试",
                 reply.http_status);
        na_web_log(app, NA_LOG_WARN, message);
    } else {
        app->cleanup_due_ms = clock_now(app) + app->cleanup_attempt * 1000u;
    }
}

/* The unauthenticated boot check must not expose configuration or process state. */
static void health_get(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    if (na_web_guard(ctx, req, res, false)) na_http_reply_copy(res, 200, JSON_TYPE, "{}", 2);
}

static void not_found_fallback(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    const na_web_t* app = ctx;
    if (!na_web_guard(app, req, res, false)) return;
    if (strcmp(req->path, "/api") == 0 || strncmp(req->path, "/api/", 5) == 0) {
        na_web_error(res, 404);
    } else {
        res->status = 404;
    }
}

/* An explicit loopback probe is a local harness, never inspect or probe the
   machine's physical adapters on behalf of a simulated portal. */
static bool loopback_inventory(na_adapter_visitor visitor, void* ctx)
{
    (void)visitor; (void)ctx;
    return true;
}

bool na_web_init(na_web_t* app, na_http_server_t* server, const char* config_path,
                 const na_flow_t* flow, const na_url_t* probe)
{
    app->config_path = config_path;
    app->server = server;
    na_config_defaults(&app->saved);
    if (!na_web_reload_saved(app) && na_pf_file_create(config_path, "{}\n", 3)) {
        (void)na_web_reload_saved(app);
    }
    app->active = app->saved;
    if (app->server == NULL) app->server = na_http_server_open(app->active.web_port);
    if (app->server == NULL) return false;

    sessions_make_path(app, config_path);
    sessions_settings_load(app);

    na_flow_t init_flow = *flow;
    app->custom_link = (flow->link != NULL);
    if (app->use_links) {
        /* The desktop inventory is the sole selector. Never probe the default
           adapter while initialising the compatibility status container. */
        init_flow.select_link = NULL;
        init_flow.link_ctx = NULL;
    } else if (!app->custom_link) {
        init_flow.select_link = main_select_link;
        init_flow.link_ctx = app;
    }
    if (init_flow.platform_uses_dynamic == NULL) {
        init_flow.platform_uses_dynamic =
            na_web_main_auth(app) == NA_AUTH_MOBILE ? auth_mode_dynamic : auth_mode_static;
    }

    na_engine_init(&app->engine, &init_flow, probe, na_web_log, app);
    app->engine.flow.config = &app->active;
    wchar_t* wide_config = na_win32_wide(config_path);
    app->session_owner = na_win32_open_session_store(wide_config, &app->session_path);
    free(wide_config);
    app->engine.flow.session_path = app->session_path != NULL ? app->session_path : "";
    if (app->session_path == NULL) na_web_log(app, NA_LOG_WARN, "无法使用残留会话文件 session.json");
    app->started_ms = clock_now(app);
    update_timeouts(app);
    if (app->use_links) {
        bool local = !strcmp(probe->host,"127.0.0.1") || !_stricmp(probe->host,"localhost") ||
                     !strcmp(probe->host,"::1");
        if (!na_links_init(app,local?loopback_inventory:na_win32_visit_adapters)) return false;
    } else {
        if (!app->config_corrupt && session_file_exists(app))
            app->cleanup_pending = !discard_expired_session(app);
        if (app->active.enabled && app->active.auto_auth && na_config_has_credentials(&app->active))
            na_engine_command(&app->engine, NA_COMMAND_CONNECT);
        (void)na_wifi_init(app);
    }
    (void)na_proxy_init(app);

    static const struct { const char* method; const char* path; na_http_handler_fn fn; } routes[] = {
        {"GET",  "/health", health_get},
        {"GET",  "/api/links", na_links_get},
        {"POST", "/api/links", na_links_post},
        {"POST", "/api/links/command", na_links_command},
        {"GET",  "/api/v2/config", na_web_config_get},
        {"POST", "/api/v2/config", na_web_config_post},
        {"POST", "/api/applyConfigs", apply_config},
        {"GET",  "/api/status/auth", status_auth},
        {"GET",  "/api/status/online", status_online},
        {"GET",  "/api/status/sys", status_sys},
        {"GET",  "/api/logs", logs},
        {"POST", "/api/connect", connection_command},
        {"POST", "/api/disconnect", connection_command},
        {"POST", "/api/restartAuth", connection_command},
        {"POST", "/api/forceLogout", force_logout},
        {"GET",  "/api/proxy/job", na_proxy_api_job},
        {"POST", "/api/proxy/job", na_proxy_api_job_cancel},
        {"GET",  "/api/proxy/status", na_proxy_api_status},
        {"POST", "/api/proxy/subscribe", na_proxy_api_subscribe},
        {"POST", "/api/proxy/refresh", na_proxy_api_refresh},
        {"POST", "/api/proxy/settings", na_proxy_api_settings},
        {"POST", "/api/proxy/system_proxy", na_proxy_api_system_proxy},
        {"POST", "/api/proxy/tun", na_proxy_api_tun},
        {"GET",  "/api/proxy/nodes", na_proxy_api_nodes},
        {"GET",  "/api/proxy/connections", na_proxy_api_connections},
        {"POST", "/api/proxy/select", na_proxy_api_select},
        {"POST", "/api/proxy/delay", na_proxy_api_delay},
        {"POST", "/api/proxy/import", na_proxy_api_import},
        {"GET",  "/api/wifi/status", na_wifi_api_status},
        {"POST", "/api/wifi/enable", na_wifi_api_enable},
        {"POST", "/api/wifi/command", na_wifi_api_command},
        {"GET",  "/api/sessions/config", sessions_config_get},
        {"POST", "/api/sessions/config", sessions_config_post},
        {"POST", "/api/shutdown", shutdown_post},
        {"GET",  "/api/shutdown/status", shutdown_status_get}
    };
    for (size_t i = 0; i < sizeof(routes) / sizeof(*routes); ++i) {
        na_http_handler_fn fn=routes[i].fn;
        if (app->links && (fn==sessions_config_post || fn==na_wifi_api_status ||
            fn==na_wifi_api_enable || fn==na_wifi_api_command || fn==status_auth ||
            fn==status_online || fn==connection_command || fn==force_logout))
            fn=na_links_compat;
        if (!na_http_server_route(app->server, routes[i].method, routes[i].path, fn, app)) return false;
    }
    na_http_server_fallback(app->server, not_found_fallback, app);
    return true;
}

static bool portals_changed(const struct na_config* a,const struct na_config* b)
{
    if (_stricmp(a->portal,b->portal) || a->account_count!=b->account_count) return true;
    for (size_t i=0; i<a->account_count; ++i)
        if (_stricmp(a->accounts[i].portal,b->accounts[i].portal)) return true;
    return false;
}

/* Compare the persisted fields except revision and port. The public projection
   deliberately omits secrets, and comparing struct padding is unreliable. */
static bool only_port_changed(const na_web_t* app)
{
    const struct na_config* a = &app->active;
    const struct na_config* b = &app->staged;
    if (a->web_port == b->web_port && !na_http_server_using_fallback(app->server)) return false;
    if (a->enabled != b->enabled || a->auto_auth != b->auto_auth ||
        a->web_external_acc != b->web_external_acc || a->conn_timeout != b->conn_timeout ||
        a->op_timeout != b->op_timeout || a->log_lv != b->log_lv || strcmp(a->log_dir, b->log_dir) ||
        strcmp(a->client_id, b->client_id) || strcmp(a->selected_account_id, b->selected_account_id) ||
        a->account_count != b->account_count) return false;
    for (size_t i = 0; i < a->account_count; ++i) {
        const struct na_account* old = &a->accounts[i];
        const struct na_account* next = &b->accounts[i];
        if (strcmp(old->id, next->id) || strcmp(old->username, next->username) ||
            strcmp(old->password, next->password) || strcmp(old->province, next->province) ||
            strcmp(old->portal, next->portal) || old->portal_port != next->portal_port ||
            strcmp(old->mscgip, next->mscgip)) return false;
    }
    return true;
}

static void apply_pending(na_web_t* app)
{
    if (only_port_changed(app)) {
        /* Do not tear down an authenticated session for a local listener change. */
        na_http_server_commit_port(app->server);
        app->active.web_port = app->staged.web_port;
        app->active.revision = app->staged.revision;
        app->apply_pending = false;
        na_links_finish_save(app);
        report_applied_config(app);
        return;
    }
    if (app->links) {
        if (!na_links_apply(app)) {
            if (na_links_busy(app)) return;
            app->apply_pending=false;
            na_http_server_cancel_port(app->server);
            na_web_log(app,NA_LOG_WARN,"配置应用中止，网卡仍有待确认的会话");
            return;
        }
        const bool changed=portals_changed(&app->active,&app->staged);
        na_http_server_commit_port(app->server);
        app->active=app->staged;
        na_links_finish_save(app);
        app->apply_pending=false;
        update_timeouts(app);
        if (changed) na_proxy_on_portal_changed(app);
        report_applied_config(app);
        return;
    }
    bool secondary_was_online = false;
    if (!na_wifi_prepare_config(app, &secondary_was_online)) {
        na_http_server_cancel_port(app->server);
        app->apply_pending = false;
        na_web_log(app, NA_LOG_WARN, "配置应用失败，原副会话注销未确认，保留原配置");
        return;
    }
    const na_engine_status_t previous_status = app->engine.status;
    const uint64_t keep_due = app->engine.keep_due_ms;
    const uint64_t state_due = app->engine.state_due_ms;
    na_engine_command(&app->engine, NA_COMMAND_DISCONNECT);
    na_engine_step(&app->engine);
    app->apply_pending = false;
    if (app->engine.session.ticket[0] != '\0' || session_file_exists(app)) {
        na_http_server_cancel_port(app->server);
        if (app->engine.session.ticket[0] != '\0') {
            /* The old session is still live on the portal: keep heartbeating it. */
            if (previous_status == NA_ENGINE_ONLINE) {
                app->engine.status = NA_ENGINE_ONLINE;
                app->engine.keep_due_ms = keep_due;
                app->engine.state_due_ms = state_due;
            }
            na_web_log(app, NA_LOG_WARN, "配置应用失败，原会话注销未确认");
        } else {
            app->engine.status = NA_ENGINE_MANUAL;
            na_web_log(app, NA_LOG_WARN,
                       app->engine.logout_store_delete_failed
                           ? "配置应用失败，无法删除残留会话文件 session.json，请稍后重试“强制注销”"
                           : "配置应用失败，残留会话清理未完成");
        }
        if (secondary_was_online) na_wifi_resume_config(app);
        return;
    }
    na_http_server_commit_port(app->server);
    const bool portal_changed = strcmp(app->active.portal, app->staged.portal) != 0;
    app->active = app->staged;
    if (portal_changed) na_proxy_on_portal_changed(app);
    app->engine.probe_seen = false;
    update_timeouts(app);
    report_applied_config(app);
    if (app->active.enabled && app->active.auto_auth && na_config_has_credentials(&app->active) && !app->manual_offline) {
        na_engine_command(&app->engine, NA_COMMAND_CONNECT);
    }
    na_wifi_on_config_applied(app);
}

void na_web_tick(na_web_t* app)
{
    if (app->shutdown_state == NA_SHUTDOWN_RUNNING) {
        shutdown_step(app);
        return;
    }
    if (app->shutdown_state == NA_SHUTDOWN_DONE) {
        return;
    }
    if (app->links) na_links_tick(app);
    if (app->proxy != NULL) na_proxy_tick(app);
    if (!app->links) na_wifi_tick(app);
    if (!app->initial_config_reported) {
        app->initial_config_reported = true;
        if (app->config_corrupt) {
            char msg[280];
            if (app->config_error[0] != '\0') {
                snprintf(msg, sizeof msg, "配置无效，无法读取配置文件（%s）", app->config_error);
            } else {
                snprintf(msg, sizeof msg, "配置无效，无法读取配置文件");
            }
            na_web_log(app, NA_LOG_WARN, msg);
        } else {
            report_applied_config(app);
        }
    }
    if (app->force_logout_pending) {
        force_logout_step(app);
        return;
    }
    if (app->session_reinit_pending) {
        session_reinit_step(app);
        return;
    }
    if (app->apply_pending) apply_pending(app);
    if (app->links) return;
    if (app->cleanup_pending && (app->engine.pending == NA_COMMAND_CONNECT ||
                                 app->engine.pending == NA_COMMAND_REAUTH)) {
        app->cleanup_pending = false;
    }
    if (!app->apply_pending && !app->force_logout_pending &&
        app->engine.pending == NA_COMMAND_NONE &&
        app->engine.status != NA_ENGINE_ONLINE &&
        app->engine.status != NA_ENGINE_PROBING &&
        app->engine.status != NA_ENGINE_OPEN &&
        app->engine.status != NA_ENGINE_RETRY) {
        cleanup_step(app);
    }
    na_engine_step(&app->engine);
    const na_engine_t* e = &app->engine;
    if (e->status != NA_ENGINE_ONLINE) {
        app->online_probe_seen = false;
        app->online_probe_due = 0;
        return;
    }

    const uint64_t now = clock_now(app);
    if (app->online_probe_due == 0 || app->online_generation != e->generation) {
        app->online_probe_seen = false;
        app->online_generation = e->generation;
        app->online_probe_due = now + NA_STATE_INTERVAL_MS;
        return;
    }
    if (now >= app->online_probe_due && e->keep_due_ms > now) {
        const uint64_t before_keep = e->keep_due_ms - now;
        uint32_t timeout = e->flow.probe_timeout_ms;
        if (before_keep < timeout) timeout = (uint32_t)before_keep;
        na_portal_t portal;
        app->online_probe = na_engine_probe(e, timeout, &portal);
        app->online_probe_at = clock_now(app);
        app->online_probe_seen = true;
        na_engine_report_probe_result(&app->engine, app->online_probe, &portal, app->online_probe_at);
        app->online_probe_due = app->online_probe_at +
            na_engine_probe_retry_delay_ms(&app->engine, app->online_probe);
    }
}
