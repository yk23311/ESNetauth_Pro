#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "links.h"
#include "link_worker.h"
#include "platform_if/platform.h"

#define CHECK(c) do {if (!(c)) {fprintf(stderr, "links assertion at %d: %s\n", __LINE__, #c); exit(1);}} while(0)
struct na_link_worker {
    na_link_status_t status;
    void* owner;
    bool (*claim)(void*);
    void (*release)(void*);
    bool stopping;
};
static uint64_t now;
static unsigned count, started, stopped, routes, first_weight, second_weight, commands;
static bool lose_first, fail_stop, reverse_order, delay_join, alias;
static unsigned wifi_speed=200;
static uint64_t clock_mock(void* ctx){ (void)ctx; return now; }
static bool scan(na_adapter_visitor fn, void* ctx)
{
    for (unsigned j=0; j<count; ++j) {
        unsigned i=reverse_order ? count-j-1 : j;
        if (i==0 && lose_first) continue;
        na_adapter_t a = {.hardware_interface=i!=3,.connector_present=i!=3,.up=true,
                          .type=(i==1?NA_IF_TYPE_WIFI:NA_IF_TYPE_ETHERNET),
                          .speed_mbps=i==1?wifi_speed:100,.ipv4_metric=i};
        snprintf(a.name,sizeof a.name,"Mock %u",i);
        snprintf(a.id,sizeof a.id,"card-%u",i);
        snprintf(a.link.mac,sizeof a.link.mac,"00000000%04x",i & 65535u);
        a.link.interface_index=i+1;
        snprintf(a.link.ipv4,sizeof a.link.ipv4,"192.0.2.%u",i%250+1);
        strcpy(a.link.gateway,"192.0.2.254");
        fn(ctx,&a);
        if(alias && i==1){strcpy(a.link.ipv4,"192.0.2.1");fn(ctx,&a);}
        strcpy(a.link.ipv4,"169.254.1.2");
        fn(ctx,&a);
    }
    return true;
}
na_link_worker_t* na_link_worker_start(const na_link_options_t* o)
{
    CHECK(o->link.interface_index && o->config && o->flow.session_path && *o->flow.session_path);
    CHECK(strncmp(o->link.ipv4,"192.0.2.",8)==0);
    na_link_worker_t* w=calloc(1,sizeof *w);
    CHECK(w);
    ++started;
    w->owner=o->owner; w->claim=o->claim; w->release=o->release;
    w->status.paused=o->paused;
    w->status.no_auth=o->mode==NA_LINK_DIRECT || !o->config->username[0];
    w->status.online=!o->paused && (w->status.no_auth || w->claim(w->owner));
    strcpy(w->status.state,o->paused?"idle":!w->status.online?"conflict":w->status.no_auth?"open":"online");
    return w;
}
void na_link_worker_policy(na_link_worker_t* w,bool enabled,bool auth,unsigned ct,unsigned op)
{(void)w;(void)enabled;(void)auth;(void)ct;(void)op;}
void na_link_worker_status(na_link_worker_t* w,na_link_status_t* s){*s=w->status;}
bool na_link_worker_command(na_link_worker_t* w,na_link_action_t action)
{
    ++commands;
    if(action==NA_LINK_DISCONNECT || action==NA_LINK_FORCE_LOGOUT) {
        w->status.online=false;w->status.paused=true;w->release(w->owner);
    }else if(!w->status.no_auth && !w->claim(w->owner))return false;
    else {w->status.online=true;w->status.paused=false;}
    return true;
}
void na_link_worker_stop(na_link_worker_t* w,bool lost)
{(void)lost;w->stopping=true;}
bool na_link_worker_join(na_link_worker_t* w,unsigned ms,na_link_status_t* out)
{
    (void)ms;CHECK(w->stopping);
    if(delay_join)return false;
    *out=w->status;
    out->logout_failed=fail_stop;
    if(!fail_stop)w->release(w->owner);
    ++stopped;free(w);return true;
}
static void route(void* ctx,const char* id,const char* name,unsigned weight,unsigned type)
{
    (void)ctx;(void)name;(void)type;
    if(!strcmp(id,"card-0"))first_weight=weight;
    if(!strcmp(id,"card-1"))second_weight=weight;
    ++routes; CHECK(weight && weight<=100);
}
static void verify_routes(na_web_t* a,unsigned n){
    routes=first_weight=second_weight=0;CHECK(na_links_routes(a,route,NULL));CHECK(routes==n);
}
static void tick(na_web_t* a){now+=10000; for(int i=0;i<4;i++)na_links_tick(a);}
static na_json_t* body(na_web_t* a)
{
    na_http_request_in_t q={.path="/api/links",.host="localhost",.api_token="test"};
    na_http_reply_t r={0};na_links_get(&q,&r,a);CHECK(r.status==200 && r.body);
    CHECK(!strstr(r.body,"mock-secret"));
    na_json_t* j=na_json_parse(r.body,NULL,0);free(r.body);CHECK(j);return j;
}
static long revision(na_web_t* a){
    na_json_t* j=body(a);long rev=-1;CHECK(na_json_int(na_json_get(j,"revision"),&rev));na_json_free(j);return rev;
}
static void send_json(na_web_t* a,const char* json,unsigned expected,bool command)
{
    na_http_request_in_t q={.path=command?"/api/links/command":"/api/links",.host="localhost",.api_token="test",
        .content_type="application/json",.body=json,.body_len=strlen(json)};
    na_http_reply_t r={0};(command?na_links_command:na_links_post)(&q,&r,a);
    if(r.status!=expected && !(expected==200 && r.status==202))fprintf(stderr,"POST %s => %u %s\n",json,r.status,r.body?r.body:"");
    CHECK(r.status==expected || (expected==200 && r.status==202)); free(r.body);tick(a);
}
static void post(na_web_t* a,const char* delta,unsigned expected,bool command)
{
    char json[600];
    snprintf(json,sizeof json,"{\"revision\":%ld,%s}",revision(a),delta);
    send_json(a,json,expected,command);
}
static void check_compat(na_web_t* a,bool online)
{
    na_http_request_in_t q={.path="/api/status/auth",.method="GET",.host="localhost",.api_token="test"};
    na_http_reply_t r={0};
    na_links_compat(&q,&r,a);CHECK(r.status==200 && r.body);
    na_json_t* j=na_json_parse(r.body,NULL,0);free(r.body);CHECK(j);
    CHECK(na_json_bool(na_json_get(j,"status"),!online)==online);
    CHECK(na_json_is_bool(na_json_get(j,"force_logout_pending")));
    CHECK(na_json_is_bool(na_json_get(j,"logout_confirmed")));
    CHECK(na_json_str(na_json_get(j,"logout_result")));
    CHECK(na_json_str(na_json_get(na_json_get(j,"network"),"probe")));na_json_free(j);
}
static void check_card(na_web_t* a,const char* id,const char* field,const char* val)
{
    na_json_t* j=body(a);const na_json_t* list=na_json_get(j,"links");
    size_t len=0;bool seen=false;
    for(const na_json_t* c;(c=na_json_at(list,len));++len) {
        if(strcmp(na_json_str(na_json_get(c,"id")),id))continue;
        CHECK(!seen);seen=true;
        CHECK(!strcmp(na_json_str(na_json_get(c,field)),val));
    }
    CHECK(seen);na_json_free(j);
}
int main(void)
{
    char path[90];snprintf(path,sizeof path,"mocklinks-%lu-%llu",(unsigned long)GetCurrentProcessId(),(unsigned long long)GetTickCount64());
    CHECK(CreateDirectoryA(path,NULL)&&SetCurrentDirectoryA(path));
    na_web_t* a=calloc(1,sizeof *a);CHECK(a);
    a->config_path="config.json";a->session_path="session.json";a->api_token="test";a->auth_wifi=NA_AUTH_MOBILE;
    a->engine.flow.clock=clock_mock;
    na_config_defaults(&a->active);
    a->active.enabled=true;a->active.auto_auth=true;a->active.log_lv=0;
    a->active.account_count=3;
    for(unsigned i=0;i<3;i++){
        struct na_account* ac=&a->active.accounts[i];na_account_defaults(ac);
        snprintf(ac->id,sizeof ac->id,"acc-%u",i+1);strcpy(ac->username,i==1?"bob":"alice");
        strcpy(ac->password,"mock-secret");
    }
    CHECK(na_config_sync_selected(&a->active));a->saved=a->active;
    const char* old="{\"enabled\":true}";CHECK(na_pf_file_create("wifi.json",old,strlen(old)));
    CHECK(na_links_init(a,scan));tick(a);verify_routes(a,0);
    check_compat(a,false);CHECK(na_links_worker_count(a)==0);
    count=4;tick(a);CHECK(started==3);check_compat(a,true);CHECK(na_links_worker_count(a)==3);
    check_card(a,"card-0","auth","windows");check_card(a,"card-1","auth","mobile");
    check_card(a,"card-2","state","open");check_card(a,"card-3","state","disabled");
    verify_routes(a,3);CHECK(first_weight*2==second_weight);
    const long rev=revision(a);
    send_json(a,"{\"show_virtual\":true}",400,false);
    send_json(a,"{\"revision\":0,\"show_virtual\":true}",409,false);
    post(a,"\"id\":\"missing\",\"weight\":32",404,false);
    post(a,"\"id\":\"card-2\",\"mode\":\"campus\"",400,false);
    post(a,"\"show_virtual\":true,\"weight\":32",400,false);
    CHECK(revision(a)==rev);
    uint64_t weight_gen=na_links_generation(a);
    wifi_speed=208;tick(a);CHECK(weight_gen==na_links_generation(a));
    wifi_speed=400;tick(a);verify_routes(a,3);CHECK(first_weight==25 && second_weight==100);
    unsigned before=stopped;
    alias=true;tick(a);CHECK(stopped==before);check_card(a,"card-1","ipv4","192.0.2.2");
    a->staged=a->active;strcpy(a->staged.selected_account_id,"acc-2");
    CHECK(na_config_sync_selected(&a->staged));
    CHECK(!na_links_prepare_save(a,&a->staged));
    na_links_finish_save(a);
    a->staged=a->active;strcpy(a->staged.accounts[0].password,"changed");
    CHECK(na_links_prepare_save(a,&a->staged));
    na_links_finish_save(a);
    post(a,"\"weight_mode\":\"manual\",\"id\":\"card-0\",\"weight\":70",200,false);
    post(a,"\"id\":\"card-1\",\"weight\":30",200,false);
    CHECK(stopped==before);verify_routes(a,3);CHECK(first_weight==70 && second_weight==30);
    post(a,"\"id\":\"card-2\",\"weight\":0",400,false);
    post(a,"\"id\":\"card-1\",\"enabled\":null",400,false);
    delay_join=true;
    post(a,"\"id\":\"card-2\",\"mode\":\"campus\",\"account_id\":\"acc-2\",\"auth\":\"windows\"",202,false);
    CHECK(na_links_busy(a));check_card(a,"card-2","mode","auto");
    post(a,"\"show_virtual\":true",409,false);
    delay_join=false;tick(a);CHECK(!na_links_busy(a));
    check_card(a,"card-2","state","online");CHECK(stopped==before+1);
    post(a,"\"id\":\"card-2\",\"account_id\":\"acc-3\"",200,false);
    check_card(a,"card-2","state","conflict");verify_routes(a,2);
    post(a,"\"id\":\"card-2\",\"mode\":\"direct\"",200,false);
    check_card(a,"card-2","state","open");verify_routes(a,3);
    check_card(a,"card-2","account_id","");
    post(a,"\"primary_id\":\"card-2\"",200,false);
    char active[256];unsigned kind;
    CHECK(na_links_primary(a,active,sizeof active,&kind) && !strcmp(active,"Mock 2") && kind==NA_IF_TYPE_ETHERNET);
    post(a,"\"id\":\"card-0\",\"command\":\"disconnect\"",200,true);CHECK(commands==1);verify_routes(a,2);
    post(a,"\"id\":\"card-0\",\"command\":\"connect\"",200,true);verify_routes(a,3);
    post(a,"\"id\":\"card-3\",\"enabled\":true,\"aggregate\":true,\"show_virtual\":true",200,false);verify_routes(a,4);
    lose_first=true;tick(a);verify_routes(a,3);check_card(a,"card-0","state","down");
    lose_first=false;reverse_order=true;tick(a);verify_routes(a,4);
    count=80;tick(a);verify_routes(a,80);
    check_card(a,"card-79","state","open");
    a->staged=a->active;strcpy(a->staged.accounts[1].password,"updated-secret");before=stopped;
    CHECK(na_links_apply(a));tick(a);CHECK(stopped==before);
    uint64_t gen=na_links_generation(a);tick(a);CHECK(na_links_generation(a)==gen);
    char err[256]={0};CHECK(na_links_shutdown(a,err,sizeof err));na_links_destroy(a);CHECK(started==stopped);
    CHECK(na_links_init(a,scan));tick(a);verify_routes(a,80);CHECK(first_weight==70 && second_weight==30);
    check_card(a,"card-2","mode","direct");
    CHECK(na_links_primary(a,active,sizeof active,&kind) && !strcmp(active,"Mock 2"));
    a->staged=a->active;strcpy(a->staged.accounts[0].password,"updated-secret");before=stopped;
    CHECK(na_links_apply(a));a->active=a->staged;tick(a);CHECK(stopped==before+2);
    CHECK(na_pf_file_replace("links.jsonl","broken",6));
    post(a,"\"id\":\"card-0\",\"weight\":50",409,false);verify_routes(a,80);CHECK(first_weight==70);
    char* file=NULL;size_t bytes=0;
    CHECK(na_pf_file_read("links.jsonl",100,&file,&bytes)&&bytes==6&&!memcmp(file,"broken",6));free(file);
    fail_stop=true;post(a,"\"id\":\"card-0\",\"account_id\":\"acc-2\"",200,false);
    check_card(a,"card-0","account_id","@default");
    fail_stop=false;na_links_destroy(a);CHECK(started==stopped);
    CHECK(na_links_init(a,scan));tick(a);verify_routes(a,0);
    post(a,"\"show_virtual\":false",409,false);
    na_links_destroy(a);CHECK(started==stopped);
    CHECK(na_pf_file_delete("wifi.json"));CHECK(na_pf_file_delete("links.jsonl"));
    /* Without the original card an old ticket cannot be pronounced logged out. */
    count=0;CHECK(na_pf_file_create("session.json","?",1));
    CHECK(na_links_init(a,scan));tick(a);CHECK(!na_links_shutdown(a,err,sizeof err));
    na_links_destroy(a);CHECK(na_pf_file_delete("session.json"));
    count=2;lose_first=true;CHECK(na_links_init(a,scan));tick(a);
    check_card(a,"card-1","account_id","@default");
    na_links_destroy(a);CHECK(na_pf_file_delete("links.jsonl"));free(a);
    CHECK(SetCurrentDirectoryA(".."));CHECK(RemoveDirectoryA(path));puts("links.mock passed");return 0;
}
