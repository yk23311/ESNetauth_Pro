#ifndef NA_WIFI_H
#define NA_WIFI_H

#include "websrv.h"

bool na_wifi_init(na_web_t* app);
void na_wifi_tick(na_web_t* app);
void na_wifi_shutdown(na_web_t* app);
void na_wifi_reinit_for_session_change(na_web_t* app, bool* logout_ok, char* err, size_t errcap);
void na_wifi_logout_for_shutdown(na_web_t* app, bool* logout_ok, char* err, size_t errcap);
bool na_wifi_prepare_config(na_web_t* app, bool* was_online);
void na_wifi_resume_config(na_web_t* app);
void na_wifi_on_config_applied(na_web_t* app);

void na_wifi_api_status(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_wifi_api_enable(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);
void na_wifi_api_command(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx);

#endif
