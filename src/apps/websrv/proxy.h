#ifndef NA_PROXY_H
#define NA_PROXY_H

#include "websrv.h"

/* Proxy/subscription/aggregation module. Settings live in proxy.json,
 * direct-bypass process names in bypass_processes.txt, and custom routing rules
 * in rules.txt next to config.json. The v3 route provider proxy-links.yaml
 * is generated from the manager's latest usable interfaces. */
bool na_proxy_init(na_web_t* app);
/* Run on the server thread after na_links_tick. A route-only change is
 * applied in place and an empty route set pauses aggregation. */
void na_proxy_tick(na_web_t* app);
void na_proxy_on_portal_changed(na_web_t* app);
void na_proxy_shutdown(struct na_proxy* proxy);
bool na_proxy_on_main_nic_changed(na_web_t* app, char* err, size_t errcap);
void na_proxy_cleanup_for_shutdown(struct na_proxy* proxy, bool* sys_closed, bool* tun_closed, bool* mihomo_stopped);
/* Streaming O(N) prefix stripper for mihomo group delay JSON; caller frees returned string. */
char* na_proxy_remap_delay_keys(const char* raw_json, const char* prefix);
/* Legacy two-interface fixture. Dynamic routing is exercised by test_proxy
 * through the mock links manager, controller, registry and DLL. */
char* na_proxy_build_config_for_test(const struct na_proxy* proxy, bool link_aggregation,
                                     bool network_proxy, bool want_tun,
                                     const char* eth_nic, const char* wifi_nic, const char* sub,
                                     char* err, size_t errcap);

void na_proxy_api_status(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_job(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_job_cancel(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_subscribe(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_refresh(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_settings(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_system_proxy(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_tun(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_connections(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_nodes(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_select(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_delay(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_proxy_api_import(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);

#endif
