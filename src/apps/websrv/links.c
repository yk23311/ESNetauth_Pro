#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include "links.h"
#include "proxy.h"
#include "link_worker.h"
#include "platform_if/platform.h"
#include "protocol/protocol.h"
#include "session/persist.h"
#include "win32_internal.h"
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define NEXT_SCAN_MS 3000u
#define STORE_BYTES (32u * 1024u * 1024u)
#define DEFAULT_ACCOUNT "@default"

typedef struct {
    char account[64];
    bool enabled, aggregate, mobile;
    na_link_mode_t mode;
    unsigned weight;
} assignment_t;

typedef struct card card_t;
struct card {
    card_t* next;
    struct na_links* manager;
    na_adapter_t adapter;
    unsigned serial; /* 1 and 2 keep their legacy store paths across restarts. */
    char* path;
    assignment_t cfg;
    na_link_worker_t* worker;
    na_link_status_t status;
    bool present, seen, paused, stopping, blocked, lost, ip_changed, force_pending, force_ok;
    unsigned effective, speed_reference;
    char warning[256];
    /* Only these fields are shared with worker callbacks. */
    char username[256];
    bool mobile, claimed, frozen;
    card_t* next_claim;
};

typedef struct {
    bool manual, show_virtual;
    char old_client_id[37];
    char primary[256];
} settings_t;

struct na_links {
    na_web_t* app;
    bool (*scan)(na_adapter_visitor, void*);
    uint64_t scan_due, generation;
    unsigned serial;
    card_t* first;
    card_t** tail;
    char* path;
    char* disk;
    int revision;
    settings_t settings;
    bool legacy_enabled, corrupt, dirty, primary_changed, new_install;
    bool orphan[2], orphan_mobile[2];
    char orphan_user[256];
    na_nic_t legacy_main;
    char error[256];
    /* Only the owner loop edits the inventory, including queued mutations. */
    card_t* pending;
    assignment_t candidate;
    settings_t options;
    bool applying;
    SRWLOCK lock;
    card_t* claims;
    char log_dir[1024];
    unsigned log_lv;
};

static const char* boolean(bool b) { return b ? "true" : "false"; }
static const char* mode_name(na_link_mode_t mode)
{
    return mode == NA_LINK_CAMPUS ? "campus" : mode == NA_LINK_DIRECT ? "direct" : "auto";
}
static const char* card_kind(const card_t* c)
{
    return c->adapter.type == NA_IF_TYPE_ETHERNET ? "ethernet" :
           c->adapter.type == NA_IF_TYPE_WIFI ? "wifi" : "other";
}

static bool claim(void* owner)
{
    card_t* c = owner;
    struct na_links* m = c->manager;
    AcquireSRWLockExclusive(&m->lock);
    bool ok = c->username[0] != 0 && !c->frozen;
    if (!c->claimed && !_stricmp(m->orphan_user,c->username)) {
        for (unsigned i=0; i<2; ++i)
            if (m->orphan[i] && m->orphan_mobile[i]==c->mobile) ok=false;
    }
    if (!c->claimed && ok) {
        for (card_t* x = m->claims; x; x = x->next_claim) {
            if (x->mobile == c->mobile && !_stricmp(x->username, c->username)) {
                ok = false;
                break;
            }
        }
        if (ok) {
            c->next_claim = m->claims;
            m->claims = c;
            c->claimed = true;
        }
    }
    ReleaseSRWLockExclusive(&m->lock);
    return ok;
}

static void release(void* owner)
{
    card_t* c = owner;
    struct na_links* m = c->manager;
    AcquireSRWLockExclusive(&m->lock);
    card_t** ptr = &m->claims;
    while (*ptr && *ptr != c) ptr = &(*ptr)->next_claim;
    if (*ptr) *ptr = c->next_claim;
    c->next_claim = NULL;
    c->claimed = false;
    ReleaseSRWLockExclusive(&m->lock);
}

static void log_line(void* owner, na_log_level_t level, const char* msg)
{
    const card_t* c = owner;
    struct na_links* m = c->manager;
    char line[1400];
    snprintf(line, sizeof line, "[网卡 %u] %s", c->serial, msg);
    AcquireSRWLockExclusive(&m->lock);
    (void)na_log_write(m->log_dir, m->log_lv, level, line);
    ReleaseSRWLockExclusive(&m->lock);
}

static void apply_log(struct na_links* m, const struct na_config* cfg)
{
    AcquireSRWLockExclusive(&m->lock);
    strcpy(m->log_dir, cfg->log_dir);
    m->log_lv = cfg->log_lv;
    ReleaseSRWLockExclusive(&m->lock);
}

static char* sibling(const char* path, const char* name)
{
    const char* last = strrchr(path, '\\');
    const char* slash = strrchr(path, '/');
    if (slash && (!last || slash > last)) last = slash;
    const size_t n = last ? (size_t)(last + 1 - path) : 0;
    char* dest = malloc(n + strlen(name) + 1);
    if (dest) {
        memcpy(dest, path, n);
        strcpy(dest+n, name);
    }
    return dest;
}

static bool exists(const char* path)
{
    uint64_t bytes, stamp;
    return path && na_pf_file_info(path, &bytes, &stamp);
}

static card_t* find(struct na_links* m, const char* id, unsigned serial)
{
    for (card_t* c = m->first; c; c = c->next)
        if ((id && !_stricmp(c->adapter.id, id)) || (serial && c->serial == serial)) return c;
    return NULL;
}

static card_t* insert_card(struct na_links* m, const na_adapter_t* a, unsigned serial, assignment_t cfg)
{
    card_t* c = calloc(1, sizeof *c);
    if (!c) return NULL;
    char name[72];
    snprintf(name, sizeof name, "session-link-%u.json", serial);
    c->path = sibling(m->app->session_path, serial == 1 ? "session.json" :
                      serial == 2 ? "session-wifi.json" : name);
    if (!c->path) { free(c); return NULL; }
    c->manager = m;
    c->serial = serial;
    c->cfg = cfg;
    c->adapter = *a;
    *m->tail = c;
    m->tail = &c->next;
    if (m->serial < serial) m->serial = serial;
    return c;
}

static bool read_text(const na_json_t* j, const char* key, char* dst, size_t bytes)
{
    const char* s = na_json_str(na_json_get(j, key));
    if (!s || strlen(s) >= bytes) return false;
    strcpy(dst,s);
    return true;
}
static bool read_bool(const na_json_t* j, const char* key, bool* v, bool full)
{
    const na_json_t* value = na_json_get(j,key);
    if (!value) return !full;
    if (!na_json_is_bool(value)) return false;
    *v = na_json_bool(value,false);
    return true;
}

static bool parse_settings(const na_json_t* j, settings_t* s, bool full)
{
    if (na_json_get(j,"primary_id") && !read_text(j,"primary_id",s->primary,sizeof s->primary)) return false;
    if (!read_bool(j,"show_virtual",&s->show_virtual,full)) return false;
    if (!full && !na_json_get(j,"weight_mode")) return true;
    const char* mode = na_json_str(na_json_get(j,"weight_mode"));
    if (!mode || (strcmp(mode,"manual") && strcmp(mode,"auto"))) return false;
    s->manual = !strcmp(mode,"manual");
    return true;
}

static bool parse_assignment(const na_json_t* j, assignment_t* cfg, bool full)
{
    if (!read_bool(j,"enabled",&cfg->enabled,full) ||
        !read_bool(j,"aggregate",&cfg->aggregate,full)) return false;
    if ((full || na_json_get(j,"account_id")) && !read_text(j,"account_id",cfg->account,sizeof cfg->account))
        return false;
    if (full || na_json_get(j,"weight")) {
        long v;
        if (!na_json_int(na_json_get(j,"weight"),&v) || v < 1 || v > 100) return false;
        cfg->weight = (unsigned)v;
    }
    if (full || na_json_get(j,"auth")) {
        const char* s = na_json_str(na_json_get(j,"auth"));
        if (!s || (strcmp(s,"windows") && strcmp(s,"mobile"))) return false;
        cfg->mobile = !strcmp(s,"mobile");
    }
    if (full || na_json_get(j,"mode")) {
        const char* s = na_json_str(na_json_get(j,"mode"));
        if (!s) return false;
        if (!strcmp(s,"auto")) cfg->mode = NA_LINK_AUTO;
        else if (!strcmp(s,"direct")) cfg->mode = NA_LINK_DIRECT;
        else if (!strcmp(s,"campus")) cfg->mode = NA_LINK_CAMPUS;
        else return false;
    }
    return true;
}

static void write_header(na_json_writer_t* w, int revision, const settings_t* opts)
{
    na_json_write(w,"{\"revision\":%d,\"show_virtual\":%s,\"weight_mode\":\"%s\"",
                  revision,boolean(opts->show_virtual),opts->manual?"manual":"auto");
    na_json_write(w,",\"primary_id\":");
    na_json_write_string(w,opts->primary);
}

static void write_card(na_json_writer_t* w, const card_t* c, const assignment_t* cfg)
{
    na_json_write(w,"{\"serial\":%u,\"id\":",c->serial);
    na_json_write_string(w,c->adapter.id);
    na_json_write(w,",\"name\":");
    na_json_write_string(w,c->adapter.name);
    na_json_write(w,",\"type\":%u,\"physical\":%s,\"enabled\":%s,\"aggregate\":%s,"
                  "\"weight\":%u,\"mode\":\"%s\",\"auth\":\"%s\",\"account_id\":",
                  c->adapter.type, boolean(c->adapter.hardware_interface), boolean(cfg->enabled),
                  boolean(cfg->aggregate),cfg->weight,mode_name(cfg->mode),cfg->mobile?"mobile":"windows");
    na_json_write_string(w,cfg->account);
}

/* Parse one bounded JSON object per line. The regular API parser's per-object
   complexity budget does not limit the number of cards in this inventory. */
static bool load_store(struct na_links* m)
{
    if (!exists(m->path)) return true;
    size_t bytes = 0;
    if (!na_pf_file_read(m->path,STORE_BYTES,&m->disk,&bytes) || !bytes ||
        memchr(m->disk,0,bytes) || !na_pf_file_protect(m->path)) return false;
    bool header = true;
    for (char* p = m->disk; *p;) {
        char* end = strchr(p,'\n');
        if (end) *end = 0;
        na_json_t* obj = na_json_parse(p,NULL,0);
        if (end) *end = '\n';
        bool ok = na_json_is_object(obj);
        long n;
        if (ok && header) {
            ok = na_json_int(na_json_get(obj,"revision"),&n) && n > 0 && n < INT_MAX &&
                 parse_settings(obj,&m->settings,true) &&
                 read_text(obj,"legacy_client",m->settings.old_client_id,sizeof m->settings.old_client_id) &&
                 (!m->settings.old_client_id[0] || na_client_id_valid(m->settings.old_client_id));
            if (ok) m->revision = (int)n;
            header = false;
        } else if (ok) {
            na_adapter_t a = {0};
            assignment_t cfg = {0};
            long type;
            ok = na_json_int(na_json_get(obj,"serial"),&n) && n > 0 &&
                 na_json_int(na_json_get(obj,"type"),&type) && type > 0 &&
                 read_text(obj,"id",a.id,sizeof a.id) && a.id[0] &&
                 read_text(obj,"name",a.name,sizeof a.name) && a.name[0] &&
                 read_bool(obj,"physical",&a.hardware_interface,true) &&
                 !find(m,a.id,(unsigned)n) && parse_assignment(obj,&cfg,true);
            if (ok) {
                a.type = (unsigned)type;
                ok = insert_card(m,&a,(unsigned)n,cfg) != NULL;
            }
        }
        na_json_free(obj);
        if (!ok) return false;
        if (!end) break;
        p = end + 1;
    }
    return !header;
}

static bool save_store(struct na_links* m, const settings_t* opts, const card_t* item,
                       const assignment_t* cfg)
{
    if (m->corrupt || m->revision >= INT_MAX - 1) return false;
    na_json_writer_t w = {0};
    write_header(&w,m->revision+1,opts);
    na_json_write(&w,",\"legacy_client\":");
    na_json_write_string(&w,opts->old_client_id);
    na_json_write(&w,"}\n");
    for (card_t* c = m->first; c; c = c->next) {
        write_card(&w,c,item==c?cfg:&c->cfg);
        na_json_write(&w,"}\n");
    }
    char* text = na_json_finish(&w);
    bool ok = text && strlen(text) <= STORE_BYTES;
    if (ok) ok = m->disk ?
        na_pf_file_replace_if(m->path,text,strlen(text),m->disk,strlen(m->disk)) == NA_PF_REPLACED :
        na_pf_file_create(m->path,text,strlen(text));
    if (!ok) {
        free(text);
        strcpy(m->error,"网卡分配未保存，请检查文件权限或外部修改");
        return false;
    }
    free(m->disk);
    m->disk = text;
    ++m->revision;
    if (strcmp(m->settings.primary,opts->primary)) m->primary_changed=true;
    m->settings = *opts;
    m->dirty = false;
    m->error[0] = 0;
    return true;
}

static const struct na_account* account(const assignment_t* settings, const struct na_config* cfg)
{
    if (!settings->account[0]) return NULL;
    return na_config_find_account(cfg,!strcmp(settings->account,DEFAULT_ACCOUNT) ?
                                  cfg->selected_account_id : settings->account);
}

static bool changes_binding(const card_t* c,const struct na_config* next);

static void set_owner(card_t* c)
{
    const struct na_account* ac = account(&c->cfg,&c->manager->app->active);
    AcquireSRWLockExclusive(&c->manager->lock);
    if (!c->claimed) {
        const na_web_t* app=c->manager->app;
        if (app->active.revision!=app->saved.revision && changes_binding(c,&app->saved))
            c->frozen=true;
        c->mobile = c->cfg.mobile;
        strcpy(c->username, ac ? ac->username : "");
    }
    ReleaseSRWLockExclusive(&c->manager->lock);
}

static void stop(card_t* c, bool lost)
{
    if (!c->worker || (c->stopping && !lost)) return;
    c->lost |= lost;
    na_link_worker_stop(c->worker,lost);
    c->stopping = true;
    c->status.busy = true;
    c->status.online = false;
    strcpy(c->status.state,"stopping");
}

static bool joined(card_t* c, unsigned wait)
{
    if (!c->worker) return true;
    na_link_status_t last = {0};
    if (!na_link_worker_join(c->worker,wait,&last)) return false;
    c->worker = NULL;
    c->stopping = false;
    c->status = (na_link_status_t){.logout_failed=last.logout_failed,.term=last.term,.delete_failed=last.delete_failed};
    c->force_pending=false;
    if (last.logout_failed) {
        /* The original card can resume only after its worker confirms cleanup.
           An explicit, failed reassignment remains paused. */
        c->blocked = !c->lost || !exists(c->path);
        if (!c->lost) c->paused = true;
        strcpy(c->warning,"旧会话未确认注销，已保留原设置和重试记录");
    } else if (!exists(c->path)) {
        release(c);
        c->blocked=false;
        c->warning[0]=0;
    }
    c->lost=false;
    return true;
}

static bool selected_config(const card_t* c, struct na_config* out)
{
    const struct na_config* global = &c->manager->app->active;
    const struct na_account* ac = account(&c->cfg,global);
    *out = *global;
    /* A probe-only worker never receives another account's credentials. */
    memset(out->accounts,0,sizeof out->accounts);
    out->account_count = 0;
    if (ac && c->cfg.mode != NA_LINK_DIRECT) {
        out->accounts[0] = *ac;
        out->account_count = 1;
        strcpy(out->selected_account_id, ac->id);
        if (!na_config_sync_selected(out)) return false;
    } else {
        out->selected_account_id[0] = 0;
        memset(out->username,0,sizeof out->username);
        memset(out->password,0,sizeof out->password);
    }
    if (c->serial == 2 && c->manager->settings.old_client_id[0])
        strcpy(out->client_id,c->manager->settings.old_client_id);
    return true;
}

static void start(card_t* c)
{
    struct na_links* m = c->manager;
    na_web_t* app = m->app;
    if (m->corrupt || m->dirty || m->applying || c->worker || c->stopping ||
        c == m->pending || !c->present || !c->adapter.up || !c->cfg.enabled) return;
    const bool residual = exists(c->path);
    if (c->blocked && !residual) return;
    struct na_config* selected = malloc(sizeof *selected);
    if (!selected || !selected_config(c,selected)) {
        free(selected);
        strcpy(c->warning,"无法准备网卡配置");
        return;
    }
    set_owner(c);
    na_link_options_t opts = {
        .flow = app->engine.flow, .probe = app->engine.probe, .config = selected,
        .link = c->adapter.link, .mode = c->cfg.mode, .mobile = c->cfg.mobile,
        .paused = c->paused || c->blocked, .claim = claim, .release = release, .owner = c,
        .log = log_line
    };
    opts.flow.session_path = c->path;
    opts.flow.link = NULL;
    opts.flow.select_link = NULL;
    opts.flow.link_ctx = NULL;
    opts.flow.login_progress = NULL;
    opts.flow.login_progress_ctx = NULL;
    c->worker = na_link_worker_start(&opts);
    SecureZeroMemory(selected,sizeof *selected);
    free(selected);
    if (c->worker && !c->blocked) c->warning[0]=0;
    if (!c->worker) {
        strcpy(c->warning,"无法启动网卡会话");
        c->blocked = true;
    }
}

typedef struct {
    struct na_links* manager;
    na_adapter_t* items;
    size_t len, capacity;
    bool failed;
} inventory_t;

static bool usable(const na_adapter_t* a)
{
    return a->up && a->link.interface_index && na_ipv4_valid(a->link.ipv4) &&
        strcmp(a->link.ipv4,"0.0.0.0") && strncmp(a->link.ipv4,"127.",4) &&
        strncmp(a->link.ipv4,"169.254.",8);
}

/* Prefer a still-bound address, then an authenticated store record from
   this adapter. Only the fallback order may depend on address sorting. */
static void preferred_address(struct na_links* m,const na_adapter_t* a,char* out,size_t cap)
{
    const card_t* c=find(m,a->id,0);
    if (c && c->worker && !c->stopping && c->adapter.up) {
        snprintf(out,cap,"%s",c->adapter.link.ipv4);
        return;
    }
    unsigned slot=(m->legacy_main==NA_NIC_WIFI)==(a->type==NA_IF_TYPE_WIFI)?1:2;
    if (!c && !m->orphan[slot-1]) return;
    char* legacy=c?NULL:sibling(m->app->session_path,slot==1?"session.json":"session-wifi.json");
    const char* path=c?c->path:legacy;
    if (exists(path)) {
        struct na_config* cfg=malloc(sizeof *cfg);
        if (cfg) {
            bool ok=true;
            if (c) ok=selected_config(c,cfg);
            else {
                *cfg=m->app->active;
                if (slot==2 && m->settings.old_client_id[0]) strcpy(cfg->client_id,m->settings.old_client_id);
            }
            na_session_record_t rec;
            if (ok && na_session_store_read(path,cfg,&rec) && !_stricmp(a->link.mac,rec.session.link.mac))
                snprintf(out,cap,"%s",rec.session.link.ipv4);
            SecureZeroMemory(cfg,sizeof *cfg);
            free(cfg);
        }
    }
    free(legacy);
}

static void collect(void* ctx, const na_adapter_t* a)
{
    inventory_t* inv = ctx;
    if (inv->failed || !na_win32_adapter_eligible(a)) return;
    for (size_t i=0; i<inv->len; ++i) {
        na_adapter_t* prior = inv->items+i;
        if (!_stricmp(prior->id,a->id)) {
            char current[sizeof a->link.ipv4]={0};
            preferred_address(inv->manager,a,current,sizeof current);
            if (usable(a) && (!usable(prior) || (strcmp(prior->link.ipv4,current) &&
                (!strcmp(a->link.ipv4,current) || strcmp(a->link.ipv4,prior->link.ipv4)<0)))) *prior = *a;
            return;
        }
    }
    if (inv->len == inv->capacity) {
        size_t n = inv->capacity ? inv->capacity*2 : 8;
        if (n < inv->capacity || n > SIZE_MAX/sizeof *a) { inv->failed = true; return; }
        na_adapter_t* list = realloc(inv->items,n*sizeof *a);
        if (!list) { inv->failed = true; return; }
        inv->items = list;
        inv->capacity = n;
    }
    inv->items[inv->len++] = *a;
}

static int compare_adapter(const void* lhs, const void* rhs)
{
    const na_adapter_t *a = lhs, *b = rhs;
    if (a->hardware_interface != b->hardware_interface) return a->hardware_interface ? -1 : 1;
    if (usable(a)!=usable(b)) return usable(a) ? -1 : 1;
    if (a->ipv4_metric!=b->ipv4_metric) return a->ipv4_metric < b->ipv4_metric ? -1 : 1;
    return strcmp(a->id,b->id);
}

/* Before an old adapter reappears, reserve its authentication type and
   include its unresolved ticket in shutdown results. */
static void legacy_reservations(struct na_links* m)
{
    const bool main_wifi=m->legacy_main==NA_NIC_WIFI;
    const na_web_t* app=m->app;
    bool orphan[2]={0};
    for (unsigned i=0; i<2; ++i) {
        if (find(m,NULL,i+1)) continue;
        char* path=sibling(app->session_path,i?"session-wifi.json":"session.json");
        orphan[i]=!path || exists(path);
        free(path);
    }
    AcquireSRWLockExclusive(&m->lock);
    for (unsigned i=0; i<2; ++i) {
        m->orphan[i]=orphan[i];
        m->orphan_mobile[i]=((i==0)==main_wifi?app->auth_wifi:app->auth_eth)==NA_AUTH_MOBILE;
    }
    strcpy(m->orphan_user,app->active.username);
    ReleaseSRWLockExclusive(&m->lock);
}

static unsigned legacy_slot(struct na_links* m, const na_adapter_t* a)
{
    if (!a->hardware_interface || (a->type!=NA_IF_TYPE_ETHERNET && a->type!=NA_IF_TYPE_WIFI)) return 0;
    const unsigned n = ((m->legacy_main==NA_NIC_WIFI)==(a->type==NA_IF_TYPE_WIFI))?1:2;
    if (find(m,NULL,n)) return 0;
    /* A legacy ticket must never be associated with a different physical NIC. */
    char* path = sibling(m->app->session_path,n==1?"session.json":"session-wifi.json");
    if (!path) return 0;
    bool ok = true;
    if (exists(path)) {
        struct na_config* cfg = malloc(sizeof *cfg);
        if (cfg) {
            *cfg = m->app->active;
            if (n==2 && m->settings.old_client_id[0]) strcpy(cfg->client_id,m->settings.old_client_id);
        }
        na_session_record_t rec;
        ok = cfg && na_session_store_read(path,cfg,&rec) && !_stricmp(rec.session.link.mac,a->link.mac);
        if (cfg) SecureZeroMemory(cfg,sizeof *cfg);
        free(cfg);
    }
    free(path);
    return ok?n:0;
}

static void removed(card_t* c)
{
    stop(c,true);
    c->present = false;
    c->adapter.up = false;
    memset(&c->adapter.link,0,sizeof c->adapter.link);
    c->adapter.speed_mbps = c->speed_reference = 0;
}

static bool refresh(struct na_links* m)
{
    inventory_t inv = {.manager=m};
    if (!m->scan(collect,&inv) || inv.failed) {
        free(inv.items);
        strcpy(m->error,"读取网卡失败，保留上次快照");
        return false;
    }
    if (inv.len>1) qsort(inv.items,inv.len,sizeof *inv.items,compare_adapter);
    bool primary_present=false;
    for (size_t i=0;i<inv.len;++i) {
        if (usable(&inv.items[i]) && inv.items[i].hardware_interface &&
            inv.items[i].type==(m->legacy_main==NA_NIC_WIFI?NA_IF_TYPE_WIFI:NA_IF_TYPE_ETHERNET)) primary_present=true;
    }
    for (card_t* c=m->first; c; c=c->next) c->seen=false;
    for (size_t i=0;i<inv.len;++i) {
        na_adapter_t* a = inv.items+i;
        a->up = usable(a);
        card_t* c = find(m,a->id,0);
        if (!c) {
            unsigned slot = legacy_slot(m,a);
            assignment_t settings = {.enabled=a->hardware_interface, .aggregate=a->hardware_interface,
                .weight=1, .mode=NA_LINK_AUTO, .mobile=(a->type==NA_IF_TYPE_WIFI ?
                m->app->auth_wifi : m->app->auth_eth)==NA_AUTH_MOBILE};
            const bool first_wifi=m->new_install && !primary_present && slot==2 && a->up &&
                                  !m->settings.primary[0];
            if (slot==1 || (slot==2 && (m->legacy_enabled || m->orphan[1] || first_wifi)))
                strcpy(settings.account,DEFAULT_ACCOUNT);
            if (!slot && m->serial >= INT_MAX) {inv.failed=true;break;}
            c = insert_card(m,a,slot?slot:m->serial+1,settings);
            if (!c) {inv.failed=true;break;}
            if (!m->settings.primary[0] && ((slot==1 && (primary_present || !m->new_install)) || first_wifi))
                strcpy(m->settings.primary,a->id);
            m->dirty = true;
        }
        if (c->present && (strcmp(c->adapter.name,a->name) || c->adapter.type!=a->type)) ++m->generation;
        if (c->worker && (!a->up || a->link.interface_index != c->adapter.link.interface_index ||
            strcmp(a->link.ipv4,c->adapter.link.ipv4) || strcmp(a->link.mac,c->adapter.link.mac))) {
            if (a->up && strcmp(a->link.ipv4,c->adapter.link.ipv4)) c->ip_changed=true;
            stop(c,true);
        }
        if ((!c->present || !c->adapter.up) && !c->status.logout_failed) c->blocked=false;
        /* Report the raw rate but avoid reloading a provider just because a
           wireless link fluctuated by less than 10% around its reference. */
        unsigned speed=a->up?a->speed_mbps:0;
        unsigned delta=speed>c->speed_reference?speed-c->speed_reference:c->speed_reference-speed;
        if ((uint64_t)delta*10>=c->speed_reference) c->speed_reference=speed;
        c->adapter = *a;
        c->seen = c->present = true;
    }
    free(inv.items);
    if (inv.failed) {strcpy(m->error,"网卡快照内存不足");return false;}
    for (card_t* c=m->first; c; c=c->next) if (!c->seen && c->present) removed(c);
    if (m->orphan[0] || m->orphan[1]) legacy_reservations(m);
    if (m->dirty && !save_store(m,&m->settings,NULL,NULL)) return false;
    return true;
}

static void weights(struct na_links* m)
{
    unsigned max = 0;
    for (card_t* c=m->first; c; c=c->next) {
        if (c->cfg.aggregate && c->cfg.enabled && c->adapter.up && c->status.online &&
            !c->stopping && !c->blocked && c->speed_reference>max) max=c->speed_reference;
    }
    for (card_t* c=m->first; c; c=c->next) {
        unsigned weight=0;
        if (c->cfg.aggregate && c->cfg.enabled && c->adapter.up && c->status.online &&
            !c->stopping && !c->blocked) {
            if (m->settings.manual) weight=c->cfg.weight;
            else if (!max) weight=1;
            else {
                weight=(unsigned)(((uint64_t)c->speed_reference*100 + max/2)/max);
                if (!weight) weight=1;
            }
        }
        if (c->effective != weight) {
            c->effective=weight;
            ++m->generation;
        }
    }
}

static void finish_patch(struct na_links* m)
{
    card_t* c=m->pending;
    if (!c || !joined(c,0)) return;
    m->pending=NULL;
    if (c->status.logout_failed || exists(c->path)) {
        strcpy(m->error,"仍有未确认的会话，保留原网卡配置，请先重试注销");
        c->blocked=true;
        return;
    }
    if (save_store(m,&m->options,c,&m->candidate)) {
        c->cfg=m->candidate;
        c->warning[0]=0;
        c->paused=c->blocked=false;
    }
}

void na_links_tick(na_web_t* app)
{
    struct na_links* m=app->links;
    if (!m || m->corrupt) return;
    finish_patch(m);
    uint64_t now=app->engine.flow.clock(app->engine.flow.clock_ctx);
    if (now>=m->scan_due && !m->pending && !m->applying) {
        m->scan_due=now+NEXT_SCAN_MS;
        (void)refresh(m);
    }
    for (card_t* c=m->first; c; c=c->next) {
        if (c->stopping && c!=m->pending && !m->applying && !joined(c,0)) continue;
        if (!c->worker && !m->applying && !app->apply_pending) start(c);
        if (c->worker && !c->stopping) {
            na_link_worker_status(c->worker,&c->status);
            c->paused=c->status.paused;
            if (c->force_pending && !c->status.busy && c->paused) {
                c->force_pending=false;
                c->force_ok=!c->status.logout_failed && !c->status.delete_failed &&
                            c->status.term==NA_TERM_CONFIRMED;
            }
            if (c->status.online) c->ip_changed=false;
            /* A successful retry may have replaced the old session before
               the manager polls again. The new login is already verified. */
            if (c->blocked && !c->status.logout_failed && (c->status.online || !exists(c->path))) {
                c->blocked=false;
                c->warning[0]=0;
            }
        }
    }
    app->engine.ip_changed=false;
    for (card_t* c=m->first;c;c=c->next)
        if (c->present && c->ip_changed) app->engine.ip_changed=true;
    weights(m);
    if (m->primary_changed) {
        m->primary_changed=false;
        card_t* main_card=find(m,m->settings.primary,0);
        if (main_card) app->main_nic=main_card->adapter.type==NA_IF_TYPE_WIFI?NA_NIC_WIFI:NA_NIC_ETHERNET;
        char msg[256]={0};
        if (app->proxy && !na_proxy_on_main_nic_changed(app,msg,sizeof msg))
            snprintf(m->error,sizeof m->error,"%s",msg);
    }
}

bool na_links_init(na_web_t* app, bool (*scan)(na_adapter_visitor, void*))
{
    struct na_links* m=calloc(1,sizeof *m);
    if (!m || !app->session_path || !scan) {free(m);return false;}
    m->app=app;
    m->scan=scan;
    m->legacy_main=app->main_nic;
    m->serial=2;
    m->tail=&m->first;
    m->generation=1;
    m->path=sibling(app->session_path,"links.jsonl");
    if (!m->path) {free(m);return false;}
    app->links=m;
    apply_log(m,&app->active);
    if (!load_store(m)) {
        m->corrupt=true;
        strcpy(m->error,"无法验证 links.jsonl，已暂停网卡调度并保留原文件");
        return true;
    }
    char* wifi=sibling(app->session_path,"wifi.json");
    char* text=NULL;
    size_t len=0;
    if (wifi && na_pf_file_read(wifi,65536,&text,&len)) {
        na_json_t* j=na_json_parse(text,NULL,0);
        m->legacy_enabled=na_json_bool(na_json_get(j,"enabled"),false);
        const char* id=na_json_str(na_json_get(j,"client_id"));
        if (!m->disk && id && na_client_id_valid(id) && strlen(id)<sizeof m->settings.old_client_id)
            strcpy(m->settings.old_client_id,id);
        na_json_free(j);
    }
    legacy_reservations(m);
    m->new_install = !m->disk && !text && !m->orphan[0] && !m->orphan[1] &&
                     (!app->sessions_path[0] || !exists(app->sessions_path));
    free(wifi);
    free(text);
    (void)refresh(m);
    card_t* preferred=find(m,m->settings.primary,0);
    if (preferred) app->main_nic=preferred->adapter.type==NA_IF_TYPE_WIFI?NA_NIC_WIFI:NA_NIC_ETHERNET;
    m->scan_due=app->engine.flow.clock(app->engine.flow.clock_ctx)+NEXT_SCAN_MS;
    for (card_t* c=m->first; c; c=c->next) {
        if (exists(c->path)) {
            set_owner(c);
            (void)claim(c);
        }
    }
    return true;
}

bool na_links_routes(const na_web_t* app, na_route_visit_fn visit, void* ctx)
{
    if (!app || !app->links) return false;
    for (const card_t* c=app->links->first; c; c=c->next)
        if (c->effective && !c->stopping) visit(ctx,c->adapter.id,c->adapter.name,c->effective,c->adapter.type);
    return true;
}

size_t na_links_worker_count(const na_web_t* app)
{
    size_t count=0;
    if (app && app->links)
        for (card_t* c=app->links->first;c;c=c->next) count+=c->worker!=NULL;
    return count;
}

uint64_t na_links_generation(const na_web_t* app)
{
    return app && app->links ? app->links->generation : 0;
}

void na_links_portals(const na_web_t* app, na_portal_visit_fn visit, void* ctx)
{
    if (!app || !app->links) return;
    const struct na_config* cfg=&app->active;
    for (size_t i=0;i<cfg->account_count;++i) {
        bool duplicate=false;
        for (size_t k=0;k<i;++k)
            if (!_stricmp(cfg->accounts[k].portal,cfg->accounts[i].portal)) duplicate=true;
        if (!duplicate && cfg->accounts[i].portal[0]) visit(ctx,cfg->accounts[i].portal);
    }
}

static bool changes_account(const card_t* c, const struct na_config* next)
{
    const struct na_config* old=&c->manager->app->active;
    if (c->cfg.mode==NA_LINK_DIRECT) return false;
    const struct na_account* a=account(&c->cfg,old);
    const struct na_account* b=account(&c->cfg,next);
    if (!a || !b) return a!=b || strcmp(old->portal,next->portal) || old->portal_port!=next->portal_port;
    return strcmp(a->id,b->id) || strcmp(a->username,b->username) || strcmp(a->password,b->password) ||
           strcmp(a->portal,b->portal) || a->portal_port!=b->portal_port || strcmp(a->province,b->province) ||
           strcmp(a->mscgip,b->mscgip) || strcmp(old->client_id,next->client_id);
}

/* Login and configuration changes synchronize on the same reservation
   lock. Password-only edits keep the saved ticket binding valid. */
static bool changes_binding(const card_t* c,const struct na_config* next)
{
    if (c->cfg.mode==NA_LINK_DIRECT) return false;
    const struct na_config* old=&c->manager->app->active;
    const struct na_account* a=account(&c->cfg,old);
    const struct na_account* b=account(&c->cfg,next);
    if (!a || !b) return a!=b;
    return strcmp(a->id,b->id) || strcmp(a->username,b->username) ||
           strcmp(a->portal,b->portal) || a->portal_port!=b->portal_port ||
           strcmp(old->client_id,next->client_id);
}

bool na_links_prepare_save(na_web_t* app,const struct na_config* next)
{
    struct na_links* m=app->links;
    if (!m) return true;
    if (m->corrupt) return false;
    if ((m->orphan[0] || m->orphan[1]) &&
        (strcmp(app->active.username,next->username) || strcmp(app->active.client_id,next->client_id) ||
         strcmp(app->active.selected_account_id,next->selected_account_id) ||
         strcmp(app->active.portal,next->portal) || app->active.portal_port!=next->portal_port)) return false;
    for (card_t* c=m->first;c;c=c->next) {
        if (c->cfg.account[0] && strcmp(c->cfg.account,DEFAULT_ACCOUNT) &&
            !account(&c->cfg,next) && account(&c->cfg,&app->active)) return false;
        if (exists(c->path) && (!c->worker?changes_account(c,next):changes_binding(c,next))) return false;
    }
    bool ok=true;
    AcquireSRWLockExclusive(&m->lock);
    for (card_t* c=m->first;c;c=c->next)
        if (c->claimed && changes_binding(c,next)) {ok=false; break;}
    if (ok) for (card_t* c=m->first;c;c=c->next)
        if (changes_binding(c,next)) c->frozen=true;
    ReleaseSRWLockExclusive(&m->lock);
    return ok;
}

void na_links_finish_save(na_web_t* app)
{
    struct na_links* m=app->links;
    if (!m) return;
    AcquireSRWLockExclusive(&m->lock);
    for (card_t* c=m->first;c;c=c->next)
        c->frozen=changes_binding(c,&app->saved);
    ReleaseSRWLockExclusive(&m->lock);
}

bool na_links_busy(const na_web_t* app)
{
    return app->links && (app->links->pending || app->links->applying);
}

bool na_links_apply(na_web_t* app)
{
    struct na_links* m=app->links;
    if (!m || m->pending || m->corrupt) return false;
    const struct na_config* next=&app->staged;
    if (!m->applying) {
        if (!na_links_prepare_save(app,next)) {
            strcpy(m->error,"网卡仍引用此账号或有待清理的票据，无法应用");
            return false;
        }
        m->applying=true;
        for (card_t* c=m->first;c;c=c->next) {
            if (changes_account(c,next) || (app->active.enabled && !next->enabled && !c->status.no_auth))
                stop(c,false);
        }
    }
    bool waiting=false;
    for (card_t* c=m->first;c;c=c->next)
        if (c->stopping && !joined(c,0)) waiting=true;
    if (waiting) return false;
    m->applying=false;
    for (card_t* c=m->first;c;c=c->next) {
        if (!c->worker && (changes_account(c,next) || (app->active.enabled && !next->enabled)) &&
            (c->status.logout_failed || exists(c->path))) {
            na_links_finish_save(app);
            strcpy(m->error,"原会话未确认注销，仍使用上次生效的账号配置");
            return false;
        }
    }
    apply_log(m,next);
    for (card_t* c=m->first;c;c=c->next) {
        if (c->worker) na_link_worker_policy(c->worker,next->enabled,next->auto_auth,next->conn_timeout,next->op_timeout);
        else if (changes_account(c,next)) c->paused=false;
    }
    m->error[0]=0;
    return true;
}

bool na_links_shutdown(na_web_t* app, char* err, size_t cap)
{
    struct na_links* m=app->links;
    if (!m) return true;
    if (err && cap) err[0]=0;
    m->pending=NULL;
    m->applying=false;
    /* An explicit retry can happen after all previous workers have joined.
       Never start auth on exit, and never retry from the destructor. */
    if (app->shutdown_started && !m->corrupt && refresh(m)) {
        for (card_t* c=m->first;c;c=c->next) {
            if (c->worker || !exists(c->path)) continue;
            c->paused=true;
            start(c);
        }
    }
    for (card_t* c=m->first;c;c=c->next) stop(c,false);
    /* All workers are signalled before waiting for any of them. Keep the
       loopback status/cancel endpoints responsive during the join. */
    bool waiting;
    do {
        waiting=false;
        for (card_t* c=m->first;c;c=c->next)
            if (c->worker && !joined(c,0)) waiting=true;
        if (waiting) {
            if (app->server && app->shutdown_started) na_http_server_poll(app->server);
            na_pf_sleep_ms(20);
        }
    } while (waiting);
    unsigned failed=(unsigned)m->orphan[0]+(unsigned)m->orphan[1];
    for (card_t* c=m->first;c;c=c->next) {
        c->paused=true;
        if (c->status.logout_failed || exists(c->path)) ++failed;
    }
    weights(m);
    if (m->corrupt) {
        if (err && cap) snprintf(err,cap,"网卡配置损坏，无法确认会话已全部注销");
        return false;
    }
    if (failed && err && cap) snprintf(err,cap,"%u 张网卡的注销未确认，重试记录已保留",failed);
    return !failed;
}

void na_links_destroy(na_web_t* app)
{
    struct na_links* m=app->links;
    if (!m) return;
    (void)na_links_shutdown(app,NULL,0);
    while (m->first) {
        card_t* c=m->first;
        m->first=c->next;
        free(c->path);
        free(c);
    }
    free(m->disk);
    free(m->path);
    free(m);
    app->links=NULL;
}

static const char* state(const card_t* c)
{
    if (!c->cfg.enabled) return "disabled";
    if (!c->present || !c->adapter.up) return "down";
    if (c->stopping) return "stopping";
    if (c->blocked && !c->status.expiry_remaining) return "error";
    return c->status.state[0]?c->status.state:"idle";
}

static void snapshot(const na_web_t* app, na_http_reply_t* res, unsigned code)
{
    const struct na_links* m=app->links;
    na_json_writer_t w={0};
    write_header(&w,m->revision,&m->settings);
    na_json_write(&w,",\"pending\":%s,\"error\":",boolean(na_links_busy(app)));
    na_json_write_string(&w,(!m->error[0] && (m->orphan[0] || m->orphan[1])) ?
        "有旧版会话等待原网卡确认注销，已保留认证名额" : m->error);
    na_json_write(&w,",\"links\":[");
    for (const card_t* c=m->first;c;c=c->next) {
        if (c!=m->first) na_json_write(&w,",");
        write_card(&w,c,&c->cfg);
        na_json_write(&w,",\"kind\":\"%s\",\"present\":%s,\"up\":%s,\"ipv4\":",card_kind(c),
                      boolean(c->present),boolean(c->adapter.up));
        na_json_write_string(&w,c->adapter.link.ipv4);
        na_json_write(&w,",\"speed_mbps\":%u,\"effective_weight\":%u,\"state\":\"%s\","
                      "\"online\":%s,\"no_auth\":%s,\"busy\":%s,\"error\":",
                      c->adapter.speed_mbps,c->effective,state(c),boolean(c->status.online && !c->blocked),
                      boolean(c->status.no_auth),boolean(c->status.busy || c==m->pending));
        bool waiting = !strcmp(state(c),"waiting_expiry");
        na_json_write_string(&w,!waiting && c->warning[0]?c->warning:c->status.error);
        na_json_write(&w,",\"expiry_remaining\":%u,\"expiry_auto_auth\":%s,\"expiry_paused\":%s}",
                      waiting?c->status.expiry_remaining:0u,
                      boolean(waiting && c->status.expiry_auto_auth),
                      boolean(waiting && c->status.paused));
    }
    na_json_write(&w,"]}");
    na_web_json(res,code,na_json_finish(&w));
}

void na_links_get(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app=ctx;
    if (!na_web_guard(app,req,res,false)) return;
    if (!app->links) na_web_error(res,404);
    else snapshot(app,res,200);
}

static bool writable(na_web_t* app, const na_http_request_in_t* req,na_http_reply_t* res)
{
    if (!na_web_guard(app,req,res,true)) return false;
    if (!app->links) {na_web_error(res,404);return false;}
    if (app->links->corrupt || app->links->dirty || na_links_busy(app) ||
        app->shutdown_state!=NA_SHUTDOWN_NONE || app->apply_pending) {
        na_web_error_detail(res,409,"网卡配置不可写或正在切换，请刷新后重试");
        return false;
    }
    return true;
}

static bool identity_changed(const assignment_t* a,const assignment_t* b)
{
    return a->enabled!=b->enabled || a->mobile!=b->mobile || a->mode!=b->mode ||
           strcmp(a->account,b->account);
}

void na_links_post(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app=ctx;
    if (!writable(app,req,res)) return;
    struct na_links* m=app->links;
    na_json_t* j=na_web_parse_body(req);
    const char* id=na_json_str(na_json_get(j,"id"));
    card_t* c=id?find(m,id,0):NULL;
    long revision;
    settings_t opts=m->settings;
    assignment_t cfg={0};
    if (c) cfg=c->cfg; /* Partial edits preserve fields omitted by the caller. */
    const bool card_fields=na_json_get(j,"enabled") || na_json_get(j,"aggregate") ||
        na_json_get(j,"account_id") || na_json_get(j,"mode") || na_json_get(j,"auth") || na_json_get(j,"weight");
    if (!na_json_is_object(j) || !na_json_int(na_json_get(j,"revision"),&revision) ||
        !parse_settings(j,&opts,false) || (na_json_get(j,"id") && !id) ||
        (!id && !na_json_get(j,"show_virtual") && !na_json_get(j,"weight_mode") && !na_json_get(j,"primary_id")) ||
        (!id && card_fields) || !parse_assignment(j,&cfg,false)) {
        na_web_error_detail(res,400,"请检查模式、开关和权重（1 至 100）");
        na_json_free(j);
        return;
    }
    if (cfg.mode==NA_LINK_DIRECT) cfg.account[0]=0;
    if (revision!=m->revision) {
        na_web_error_detail(res,409,"配置已更新，请刷新后重试");
    } else if (id && !c) na_web_error(res,404);
    else if (na_json_get(j,"primary_id") && !find(m,opts.primary,0)) na_web_error(res,400);
    else if (c && cfg.enabled && cfg.mode==NA_LINK_CAMPUS && !account(&cfg,&app->active)) {
        na_web_error_detail(res,400,"请为校园网选择认证账号");
    } else if (c && cfg.mode!=NA_LINK_DIRECT && cfg.account[0] && strcmp(cfg.account,DEFAULT_ACCOUNT) &&
               !account(&cfg,&app->active)) {
        na_web_error_detail(res,400,"请选用已生效的账号");
    } else if (c && (c->stopping || c->status.busy) && identity_changed(&c->cfg,&cfg)) {
        na_web_error_detail(res,409,"请等待此网卡操作完成");
    } else if (c && identity_changed(&c->cfg,&cfg) && c->worker) {
        m->candidate=cfg;
        m->options=opts;
        m->pending=c;
        m->error[0]=0;
        stop(c,false);
        snapshot(app,res,202);
    } else if (c && identity_changed(&c->cfg,&cfg) && exists(c->path)) {
        na_web_error_detail(res,409,"原网卡保留有会话，请先用原网卡完成注销");
    } else if (!save_store(m,&opts,c,&cfg)) {
        na_web_error_detail(res,409,m->error);
    } else {
        if (c) {
            if (identity_changed(&c->cfg,&cfg)) {c->blocked=false;c->paused=false;c->warning[0]=0;}
            c->cfg=cfg;
        }
        weights(m);
        snapshot(app,res,200);
    }
    na_json_free(j);
}

static void dispatch(card_t* c,const char* cmd,na_http_reply_t* res)
{
    na_link_action_t action;
    if (!cmd) {na_web_error(res,400);return;}
    if (!strcmp(cmd,"connect")) action=NA_LINK_CONNECT;
    else if (!strcmp(cmd,"disconnect")) action=NA_LINK_DISCONNECT;
    else if (!strcmp(cmd,"reauth")) action=NA_LINK_REAUTH;
    else if (!strcmp(cmd,"force_logout")) action=NA_LINK_FORCE_LOGOUT;
    else {na_web_error(res,400);return;}
    if (!c) {na_web_error(res,404);return;}
    if (c->blocked && !c->worker && !exists(c->path)) {
        c->blocked=false;c->warning[0]=0;start(c);
    }
    if (!c->worker || c->stopping || !c->adapter.up || !c->cfg.enabled) {
        na_web_error_detail(res,409,"网卡未就绪或已停用");
        return;
    }
    if ((!c->manager->app->active.enabled || c->frozen) && c->cfg.mode!=NA_LINK_DIRECT &&
        (action==NA_LINK_REAUTH || (action==NA_LINK_CONNECT && !c->status.no_auth &&
         (c->cfg.mode==NA_LINK_CAMPUS || !strcmp(c->status.state,"auth_required"))))) {
        na_web_error_detail(res,409,c->frozen?"账号配置等待应用":"校园认证已停用");
        return;
    }
    if ((action==NA_LINK_REAUTH || action==NA_LINK_FORCE_LOGOUT) &&
        (c->cfg.mode==NA_LINK_DIRECT || (c->status.no_auth && !exists(c->path)))) {
        na_web_error_detail(res,409,"当前网络无需认证");
        return;
    }
    if (!na_link_worker_command(c->worker,action)) {
        na_web_error_detail(res,409,"请检查网卡状态、认证开关和账号端位");
        return;
    }
    c->paused=action==NA_LINK_DISCONNECT || action==NA_LINK_FORCE_LOGOUT;
    c->force_pending=action==NA_LINK_FORCE_LOGOUT;
    c->force_ok=false;
    c->manager->error[0]=0;
    res->status=202;
}

void na_links_command(const na_http_request_in_t* req, na_http_reply_t* res, void* ctx)
{
    na_web_t* app=ctx;
    if (!writable(app,req,res)) return;
    na_json_t* j=na_web_parse_body(req);
    const char* id=na_json_str(na_json_get(j,"id"));
    if (!id || !*id) na_web_error(res,400);
    else dispatch(find(app->links,id,0),na_json_str(na_json_get(j,"command")),res);
    na_json_free(j);
}


static card_t* primary(const struct na_links* m)
{
    card_t* c=find((struct na_links*)m,m->settings.primary,0);
    return c ? c : find((struct na_links*)m,NULL,1);
}

bool na_links_primary(const na_web_t* app, char* name, size_t cap, unsigned* type)
{
    if (!app || !app->links || !name || !type) return false;
    const card_t* c=primary(app->links);
    if (!c || !c->adapter.up || !c->cfg.enabled || !c->status.online ||
        c->stopping || strlen(c->adapter.name)>=cap) return false;
    *type=c->adapter.type;
    strcpy(name,c->adapter.name);
    return true;
}

/* v2 clients can still inspect and operate on the primary or former secondary
   without starting independent, unbound legacy engines. */
void na_links_compat(const na_http_request_in_t* req,na_http_reply_t* res,void* ctx)
{
    na_web_t* app=ctx;
    const bool mutate=!strcmp(req->method,"POST");
    if (mutate ? !writable(app,req,res) : !na_web_guard(app,req,res,false)) return;
    struct na_links* m=app->links;
    const bool wifi=!strncmp(req->path,"/api/wifi/",10);
    card_t* c=primary(m);
    if (wifi) {
        card_t* other=find(m,NULL,2);
        c=(other==c)?find(m,NULL,1):other;
    }
    if (mutate) {
        if (!strcmp(req->path,"/api/sessions/config")) {
            na_web_error_detail(res,409,"多网卡分配请使用 /api/links");
            return;
        }
        if (!c) { na_web_error(res,404);return; }
        if (wifi) {
            na_json_t* j=na_web_parse_body(req);
            if (!strcmp(req->path,"/api/wifi/enable")) {
                const na_json_t* enabled=na_json_get(j,"enabled");
                if (!na_json_is_bool(enabled)) na_web_error(res,400);
                else {
                    na_json_writer_t w={0};
                    na_json_write(&w,"{\"revision\":%d,\"enabled\":%s,\"id\":",m->revision,
                                  boolean(na_json_bool(enabled,false)));
                    na_json_write_string(&w,c->adapter.id);
                    na_json_write(&w,"}");
                    char* json=na_json_finish(&w);
                    na_http_request_in_t copy=*req;
                    copy.body=json;
                    copy.body_len=json?strlen(json):0;
                    na_links_post(&copy,res,app);
                    free(json);
                }
            } else dispatch(c,na_json_str(na_json_get(j,"command")),res);
            na_json_free(j);
        } else dispatch(c,!strcmp(req->path,"/api/connect")?"connect":
                           !strcmp(req->path,"/api/disconnect")?"disconnect":
                           !strcmp(req->path,"/api/forceLogout")?"force_logout":"reauth",res);
        return;
    }
    const bool ready=c && c->status.online && !c->blocked && !c->stopping && c->adapter.up;
    if (!strcmp(req->path,"/api/status/online")) {
        res->status=ready?204:c && !strcmp(state(c),"auth_required")?302:503;
        return;
    }
    na_json_writer_t w={0};
    if (wifi) {
        na_json_write(&w,"{\"enabled\":%s,\"link_up\":%s,\"inited\":%s,\"online\":%s,"
                      "\"nic\":\"%s\",\"auth\":\"%s\",\"ip\":",boolean(c&&c->cfg.enabled),
                      boolean(c&&c->adapter.up),boolean(c&&c->worker),boolean(ready),
                      c?card_kind(c):"wifi",c&&c->cfg.mobile?"mobile":"windows");
        na_json_write_string(&w,c?c->adapter.link.ipv4:"");
        na_json_write(&w,",\"state\":\"%s\",\"stop_pending\":%s,\"force_logout_pending\":%s,\"last_error\":",
                      c?state(c):"down",boolean(c&&c->stopping),boolean(c&&c->force_pending));
        na_json_write_string(&w,c?c->status.error:"");
        na_json_write(&w,"}");
    } else {
        const na_link_status_t status=c?c->status:(na_link_status_t){0};
        bool pending=c && c->force_pending;
        bool confirmed=status.term==NA_TERM_CONFIRMED;
        bool attempted=confirmed || status.term==NA_TERM_UNCONFIRMED;
        bool stale=!c || !c->worker || c->paused || !status.probe_seen;
        const char* result=pending?"pending":status.delete_failed?"delete_failed":
            status.term==NA_TERM_LOCAL_EXPIRED?"local_expired":confirmed?"confirmed":
            status.term==NA_TERM_UNCONFIRMED?"retry":status.logout_failed?"unverified":"none";
        const char* probe=stale?"stale":status.probe==NA_PORTAL_TIMEOUT?"timeout":
                          status.probe==NA_PORTAL_FAILED?"failed":"ok";
        const char* internet=ready?"up":c && !strcmp(state(c),"auth_required")?"captive":"down";
        const struct na_account* ac=c?account(&c->cfg,&app->active):NULL;
        na_json_write(&w,"{\"status\":%s,\"offline\":%s,\"reachable\":true,\"logout_pending\":%s,"
                      "\"logout_result\":\"%s\",\"logout_attempted\":%s,\"logout_confirmed\":%s,"
                      "\"force_logout_pending\":%s,\"force_logout_ok\":%s,\"force_logout_store_delete_failed\":%s,"
                      "\"probe\":\"%s\",\"network\":{\"internet\":\"%s\",\"probe\":\"%s\",\"stale\":%s,"
                      "\"configured\":%s,\"service_reachable\":true}}",
                      boolean(ready&&!status.no_auth),boolean(c&&c->paused),
                      boolean(status.logout_failed||pending),result,boolean(attempted),boolean(confirmed),
                      boolean(pending),boolean(c&&c->force_ok),boolean(status.delete_failed),probe,
                      internet,probe,boolean(stale),boolean(ac && ac->username[0] && ac->password[0]));
    }
    na_web_json(res,200,na_json_finish(&w));
}
