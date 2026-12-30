#ifndef NA_WEBSRV_H
#define NA_WEBSRV_H

#include "http/http_server.h"
#include "session/engine.h"

struct na_proxy;
struct na_wifi;

typedef enum {
    NA_NIC_ETHERNET = 0,
    NA_NIC_WIFI = 1
} na_nic_t;

typedef enum {
    NA_AUTH_WINDOWS = 0,
    NA_AUTH_MOBILE = 1
} na_auth_mode_t;

typedef enum {
    NA_SHUTDOWN_NONE = 0,
    NA_SHUTDOWN_RUNNING = 1,
    NA_SHUTDOWN_DONE = 2
} na_shutdown_state_t;

typedef struct {
    na_http_server_t* server;
    const char* config_path;
    const char* api_token;
    char* session_path;
    void* session_owner;
    struct na_config saved;
    struct na_config active;
    struct na_config staged;
    na_engine_t engine;
    uint64_t started_ms;
    uint64_t cleanup_due_ms;
    unsigned cleanup_attempt;
    uint64_t online_probe_due;
    uint64_t online_probe_at;
    uint64_t online_generation;
    na_portal_state_t online_probe;
    bool online_probe_seen;
    bool config_corrupt;
    char config_error[200];
    bool apply_pending;
    bool manual_offline;
    bool initial_config_reported;
    bool invalid_update_reported;
    bool cleanup_pending;
    unsigned force_logout_attempts;
    uint64_t force_logout_due_ms;
    bool force_logout_pending;
    bool force_logout_ok;
    bool force_logout_store_delete_failed;
    /* Bytes of config_path as last read; a save only applies if they still match. */
    char* saved_text;
    size_t saved_len;
    struct na_proxy* proxy;
    struct na_wifi* wifi;
    struct na_links* links;
    bool use_links;
    /* Optional secondary-link selector override (NULL uses Win32 adapter selection). */
    bool (*wifi_select_link)(void* ctx, const char* advertised_ipv4, na_link_t* out);
    void* wifi_link_ctx;

    /* Session NIC & auth mode allocation (persisted in sessions.json). */
    na_nic_t main_nic;
    na_auth_mode_t auth_eth;
    na_auth_mode_t auth_wifi;
    char sessions_path[1100];
    bool custom_link;
    bool session_reinit_pending;
    char session_reinit_error[300];

    /* Graceful shutdown state (POST /api/shutdown). */
    na_shutdown_state_t shutdown_state;
    bool shutdown_ok;
    bool shutdown_system_proxy_closed;
    bool shutdown_tun_closed;
    bool shutdown_mihomo_stopped;
    bool shutdown_main_logout_ok;
    bool shutdown_secondary_logout_ok;
    char shutdown_main_error[256];
    char shutdown_secondary_error[256];
    char shutdown_message[300];
    bool shutdown_started;
    bool cancel_after_shutdown;
    bool exit_after_shutdown;
    bool exit_requested;
    uint64_t exit_deadline_ms;
} na_web_t;

/* With a NULL server, prefers the configured port, falling back to an OS-assigned port on conflict. The caller closes it. */
bool na_web_init(na_web_t* app, na_http_server_t* server, const char* config_path,
                 const na_flow_t* flow, const na_url_t* probe);
void na_web_tick(na_web_t* app);

na_nic_t na_web_secondary_nic(const na_web_t* app);
na_auth_mode_t na_web_main_auth(const na_web_t* app);
na_auth_mode_t na_web_secondary_auth(const na_web_t* app);
const char* na_web_nic_name(na_nic_t nic);
const char* na_web_auth_name(na_auth_mode_t mode);

bool na_web_reload_saved(na_web_t* app);
void na_web_log(void* ctx, na_log_level_t level, const char* message);
void na_web_config_get(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_web_config_post(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_web_json(na_http_reply_t* res, unsigned status, char* json);
void na_web_error(na_http_reply_t* res, unsigned status);
/* Rejects requests that do not come from a local loopback client. Returns false after replying. */
bool na_web_guard(const na_web_t* app, const na_http_request_in_t* req, na_http_reply_t* res, bool mutation);
void na_web_error_detail(na_http_reply_t* res, unsigned status, const char* message);
na_json_t* na_web_parse_body(const na_http_request_in_t* req);

#endif