#ifndef NA_LINK_WORKER_H
#define NA_LINK_WORKER_H

#include "session/engine.h"

typedef enum { NA_LINK_AUTO, NA_LINK_CAMPUS, NA_LINK_DIRECT } na_link_mode_t;
typedef struct na_link_worker na_link_worker_t;
typedef enum { NA_LINK_CONNECT, NA_LINK_DISCONNECT, NA_LINK_REAUTH, NA_LINK_FORCE_LOGOUT } na_link_action_t;

/* Arguments are copied before start returns. Callback context, transport and
   clock services remain valid until the owner has joined the worker. */
typedef struct {
    const struct na_config* config;  /* per-card account already selected */
    na_flow_t flow;                  /* transport, clock, dynamic_ops, session_path */
    na_url_t probe;
    na_link_t link;
    na_link_mode_t mode;
    bool mobile;
    bool paused;                     /* requested manual disconnect */
    bool (*claim)(void* owner);
    void (*release)(void* owner);
    void* owner;
    bool (*wall_time)(void* clock_ctx, time_t* out); /* NULL uses the OS clock. */
    na_engine_log_fn log;             /* optional thread-safe callback, ctx = owner */
} na_link_options_t;

typedef struct {
    /* idle, probing, open, auth_required, authenticating, online, retry,
       waiting_expiry, error, conflict or stopping */
    char state[32];
    char error[256];
    bool online;                     /* usable authenticated OR open link */
    bool no_auth;                    /* no authentication required */
    bool busy;
    bool paused;
    bool logout_failed;
    unsigned expiry_remaining;         /* Whole seconds until old-session expiry. */
    bool expiry_auto_auth;             /* Automatic login allowed when wait ends. */
    bool probe_seen, delete_failed;
    na_portal_state_t probe;
    na_term_status_t term;
} na_link_status_t;

na_link_worker_t* na_link_worker_start(const na_link_options_t* options);
bool na_link_worker_command(na_link_worker_t* worker, na_link_action_t action);
void na_link_worker_status(na_link_worker_t* worker, na_link_status_t* out);
/* Adjust non-identity settings without disrupting an established connection. */
void na_link_worker_policy(na_link_worker_t* worker, bool enabled, bool auto_auth,
                           unsigned conn_timeout, unsigned op_timeout);
/* Signal first for all affected workers. Join waits only timeout_ms, reports
   completion, returns final status and frees worker only on success. No
   logout on a missing/changed interface; retain its ticket for later cleanup. */
void na_link_worker_stop(na_link_worker_t* worker, bool interface_lost);
bool na_link_worker_join(na_link_worker_t* worker, unsigned timeout_ms, na_link_status_t* out);

#endif
