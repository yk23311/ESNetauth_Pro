#ifndef NA_LINKS_H
#define NA_LINKS_H
#include "websrv.h"
#include "adapter_win32.h"
typedef void (*na_route_visit_fn)(void* ctx, const char* id, const char* name, unsigned weight, unsigned type);
typedef void (*na_portal_visit_fn)(void* ctx, const char* portal);
bool na_links_primary(const na_web_t* app, char* name, size_t cap, unsigned* type);
void na_links_compat(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
bool na_links_routes(const na_web_t* app, na_route_visit_fn visit, void* ctx);
size_t na_links_worker_count(const na_web_t* app);
uint64_t na_links_generation(const na_web_t* app);
void na_links_portals(const na_web_t* app, na_portal_visit_fn visit, void* ctx);

bool na_links_init(na_web_t* app, bool (*scan)(na_adapter_visitor, void*));
void na_links_tick(na_web_t* app);
bool na_links_shutdown(na_web_t* app, char* error, size_t cap);
void na_links_destroy(na_web_t* app);
/* Prevent new logins against identities being replaced until the saved
   revision is applied. Always call finish after a successful prepare. */
bool na_links_prepare_save(na_web_t* app,const struct na_config* next);
void na_links_finish_save(na_web_t* app);
bool na_links_busy(const na_web_t* app);
bool na_links_apply(na_web_t* app);
void na_links_get(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_links_post(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_links_command(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
#endif
