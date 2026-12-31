# 本机 HTTP API 契约 · Windows 3.1.0-rc9

桌面 GUI 客户端调用以下 `/api/*` 接口（旧版 `portal/` WebUI 已移除）。

## 监听与请求校验

Web 服务在同一端口监听 IPv4 回环 127.0.0.1 和 IPv6 回环 ::1。IPv6 绑定失败时继续提供 IPv4 服务。`web_external_acc` 仅在监听器绑定到非回环地址时放宽来源校验。当前版本仅绑定回环地址，开启此项后仍执行以下校验。

- 从 2.3.0 起，所有 `/api/*` 调用须带当前实例的 `X-ESNetauth-Token`。宿主就绪后，GUI 读取 `esnetauth_host_port()` 和 `esnetauth_host_token()`。每次重启都会重新生成令牌，重复令牌头返回 400，缺失或不匹配返回 403。`GET /health` 仅用于回环自检，返回空对象。
- 测试用独立 Web 进程将令牌存入仅当前用户可读的 `<配置文件>.api-token`，正常退出时删除。产品内嵌宿主仅通过进程内接口提供令牌。
- HTTP/1.1 要求恰好一个非空 `Host`。重复的 `Host`、`Origin`、`Content-Type` 或 `Content-Length` 返回 400。标头值两端的空格和制表符会被移除。
- 所有 HTTP 请求（包括 `/api/*` 与未注册路径）均要求 `Host` 为 `127.0.0.1`、`localhost`（大小写不敏感）或代表 IPv6 回环的括号字面量（如 `[::1]`），可带 1–65535 的数字端口。HTTP/1.0 缺少 `Host` 时也会被业务校验拒绝。
- 有 `Origin` 时，其值必须是 `http://` 加请求 `Host` 的同一主机和端口，省略端口按 80 处理。`localhost:8888` 与 `127.0.0.1:8888` 是不同来源。
- POST 路由要求媒体类型为 `application/json`，类型名大小写不敏感，可带参数，如 `application/json; charset=utf-8`。
- 业务校验失败返回 `403 {"error":"forbidden"}`。

## 枚举

| 名称 | 取值 |
| --- | --- |
| 日志级别 | `NONE, FATAL, ERROR, WARN, INFO, DEBUG, VERBOSE`（下标 0–6，整数） |
| province | `hunan`（仅支持湖南） |

## GET /api/v2/config

成功返回 200 和脱敏配置投影。前端据此判断是否支持配置编辑。

```json
{
  "api_version": 2,
  "revision": 0,
  "selected_account_id": "<account id>",
  "config": {
    "enabled": true,
    "auto_auth": true,
    "web_external_acc": false,
    "log_dir": "logs",
    "log_lv": 4,
    "conn_timeout": 7,
    "op_timeout": 10,
    "web_port": 8888,
    "accounts": [
      {
        "id": "acc-1",
        "username": "190xxxxxxxx",
        "province": "hunan",
        "portal": "175.12.104.1",
        "portal_port": 10001,
        "mscgip": "",
        "password_set": true
      }
    ]
  }
}
```

硬性约束：

- `api_version` 必须等于 2；`revision` 为 0..2147483647 的整数
- `enabled`、`auto_auth`、`web_external_acc` 为布尔；`log_dir` 为字符串
  - `enabled`（认证启用，默认 `false`）：认证总开关；为 `false` 时不自动连接，且拒绝手动 `/api/connect`、`/api/restartAuth`（409）。
  - `auto_auth`（自动认证与重连，默认 `true`，旧配置缺失该字段时默认 `true`）：为 `true` 时在启动、应用配置、会话切换时自动连接，并在探测失败、认证失败或会话过期后自动重试/恢复；为 `false` 时不自动连接也不自动重试/恢复，仅支持手动发起认证（已在线后的心跳与状态轮询照常运行）。
- `log_lv`、`conn_timeout`、`op_timeout`、`web_port` 为整数
- `accounts` 每项必须有非空且唯一的 `id`，且**不得包含 `password` 字段**（脱敏由后端保证）
- `province` 必须在枚举内
- `selected_account_id` 必须命中某个账号 id

## POST /api/v2/config

补丁请求需要 `revision`、已有的 `account_id` 和 `password_action`。`set` 与 `account_set` 可省略，提供时必须是对象，字段沿用 GET 投影。`password_action` 为 `keep` 时保留密码，为 `clear` 时清空密码，为 `set` 时须同时传入非空 `password` 字符串。

旧客户端在补丁或完整配置中提交的 `channel` 字段会被忽略。

```json
{
  "revision": 0,
  "account_id": "acc-1",
  "set": { "enabled": true },
  "account_set": { "username": "190xxxxxxxx" },
  "password_action": "keep"
}
```

提供 `config` 时采用完整配置请求。顶层须有 `api_version: 2`、`revision`、`selected_account_id` 和 `config`。`config.accounts` 是完整账号列表，ID 必须唯一，所选 ID 必须存在。账号按 ID 继承原有字段。省略 `password` 或传入 `"keep"` 会保留密码，其他字符串替换密码，空字符串清空密码。新增账号从默认设置开始。

```json
{
  "api_version": 2,
  "revision": 0,
  "selected_account_id": "acc-1",
  "config": {
    "enabled": true,
    "auto_auth": true,
    "accounts": [
      { "id": "acc-1", "username": "190xxxxxxxx", "password": "keep" }
    ]
  }
}
```

两种请求均返回 200 和修订号加一的新投影。请求体不是有效 JSON 对象时返回 400，配置字段无效或磁盘配置无法解析时返回 422。修订号不匹配、已达上限，或本次加载后磁盘内容发生变化时返回 409。序列化或文件写入失败时返回 500。保存后调用应用接口可更新运行设置。

Windows 保存账号密码时使用当前用户的 DPAPI，首次加载旧配置自动迁移，修订号不变。磁盘字段 `password_dpapi` 不进入 API 投影。配置、备份及暂存文件使用私有权限。门户仅支持 IPv4 地址和可解析为 IPv4 的主机名。

## POST /api/applyConfigs

发送 `{"apply":true}`。204 表示已接受应用请求，应用操作由后续服务循环执行。请求体缺少 `apply: true` 时返回 400，已有操作排队或无法建立可用监听器时返回 409，磁盘配置无效时返回 422。首选端口被占用时，系统自动分配空闲的 IPv4 回环端口，不覆盖配置中的 `web_port`。端口更改生效后只使用宿主报告的新地址访问。保存时若网卡仍占用要改名、删除或替换的账号，返回 409，请先断开对应认证或调整分配。修改密码后只重建引用该账号的会话。旧会话注销未确认时保留票据，运行设置仍可能是旧版本。`GET /api/status/sys` 中 `apply_pending` 降为假后核对 `active_revision` 是否为目标修订号。`restart_pending` 仍表示存在未应用的更新。

## GET /api/links

返回网卡配置与实时状态。`revision` 独立于账号配置修订号。`primary_id` 指定主网卡，`show_virtual` 为展示偏好，`weight_mode` 可设为 `auto` 或 `manual`。`pending` 表示仍有配置等待生效，`error` 说明失败或保留原配置的原因。

`links` 含已发现和暂时移除的网卡。按 `id` 标识同一接口，不能用列表位置或显示名代替。`physical`、`present`、`up` 分别表示硬件接口、仍可枚举、具有可用 IPv4。`enabled` 是客户端是否管理这条线路，切换它不会在 Windows 里禁用网卡。`speed_mbps` 来自系统协商速率。`effective_weight` 是本卡当前可供聚合使用的权重，零表示暂不参与，是否启用分流另看代理状态。

| state | 处理方式 |
| --- | --- |
| `disabled` / `down` / `idle` | 已停用、无可用地址或等待连接 |
| `probing` / `authenticating` / `stopping` | 正在探测、认证或注销，等待操作收尾 |
| `open` | 显示“无需认证”，`online=true`、`no_auth=true`，不占账号名额 |
| `online` | 校园认证会话可用 |
| `waiting_expiry` | 本卡等待旧会话到期，暂不参与聚合。剩余秒数为 `expiry_remaining`，`expiry_auto_auth` 表示到期后是否允许自动认证，`expiry_paused` 表示是否手动暂停 |
| `auth_required` / `conflict` | 需要认证或该账号的同一端正在使用中 |
| `retry` / `error` | 等待重试或需要处理，读取当卡 `error` |

等待期间的 `error` 说明原因。到期由宿主重新检查原记录和当前网卡，不能仅凭客户端倒计时归零判断认证成功。认证、成功 KEEP 都会确定新的 1800 秒期限。STATE 查询、探测和失败的 KEEP 不延长会话。旧版没有保活时间时按原保存时间估算。已受理命令的 HTTP 202 只表示入队。

## POST /api/links

每次使用最近一次 GET 的 `revision`，仅发送需修改的字段。示例假设第一次提交成功后没有其他写入。实际使用时从前一次操作完成后的快照读取新修订号。

```json
{"revision":4,"id":"card-wifi","mode":"campus","account_id":"A","auth":"mobile","enabled":true,"aggregate":true,"weight_mode":"manual","weight":30}
```

```json
{"revision":5,"id":"card-lan","mode":"auto","account_id":"B","auth":"windows","enabled":true,"aggregate":true,"weight":70,"primary_id":"card-lan"}
```

```json
{"revision":6,"id":"card-usb","mode":"direct","enabled":true,"aggregate":true,"weight":20}
```

- 全局字段 `show_virtual`、`weight_mode` 和 `primary_id` 可单独更新。网卡字段要求 `id`。手动权重为 1–100 的整数，表示新连接的相对比例。自动权重根据协商速率计算，最小 1、最大 100。现有连接不迁移。
- `auto` 先探测，`campus` 启用时要求分配账号。两者都仅在可信校园门户要求认证时登录。`direct` 清空认证绑定，仅探测网络。`account_id` 可填账号 ID、`@default` 或空串。清空后不会发送登录请求。
- `auth` 取 `windows` 或 `mobile`（安卓端）。跨网卡按用户名预留，每种端各一份。识别为无需认证的网络不占用名额。重复账号记录无法增加名额。
- 200 表示已保存。202 表示正等待原会话注销，轮询到 `pending=false` 后检查修订号、实际分配和错误信息。注销失败会保留原分配。400 表示参数错误，404 表示无此网卡，409 表示并发修改、磁盘内容冲突或暂不可写。遇到超时先查询，不自动重放。
- `links.jsonl` 保存分配、主网卡和展示偏好。旧主、副会话沿用 `session.json`、`session-wifi.json`，后续网卡的票据使用 `session-link-N.json`。这些文件应随用户数据保留。

## POST /api/links/command

示例 `{"id":"card-wifi","command":"connect"}`。命令支持 `connect`、`disconnect`、`reauth`、`force_logout`。202 表示命令已提交，最终状态请读取目标网卡。普通直连支持探测和暂停，无需重新认证或强制注销。原卡失联时保留票据；找回同一网卡、同一 IPv4 与原账号后才能向门户重试。清除过期本地记录不能证明门户已注销。

## 旧版入口

`GET /api/status/auth` 和 `GET /api/status/online` 按主网卡返回兼容状态。后者以 204、302、503 分别表示可用、需认证、暂不可用。`POST /api/connect`、`/api/disconnect`、`/api/restartAuth`、`/api/forceLogout` 映射到主网卡，`/api/wifi/*` 指向旧另一会话。成功投递命令返回 202。`GET /api/sessions/config` 仅供旧版查看迁移时的类型偏好。正式宿主拒绝 `POST /api/sessions/config` 并返回 409，分配请使用 `/api/links`，以免在多张同类网卡之间误切换。

## GET /api/status/sys

`preferred_web_port` 是已生效配置中的首选端口，`listening_web_port` 是当前实际监听端口。两者不同表示已自动改用备用端口。只改端口时，服务保留当前认证会话与代理状态。再次应用或重启时会尝试恢复首选端口。

```json
{
  "version": "3.1.0-rc9",
  "active_revision": 4,
  "preferred_web_port": 8888,
  "listening_web_port": 53177,
  "apply_pending": false,
  "ip_changed": false,
  "uptime_ms": 123456,
  "log_level": 4,
  "log_dir": "logs",
  "config_file": "ESNetauth.json",
  "program_enabled": true,
  "configured": true,
  "config_corrupt": false,
  "restart_pending": false,
  "account_count": 1,
  "thread_count": 3,
  "portal_live": "175.12.104.1",
  "portal_live_port": 10001,
  "portal_source": "dhcp",
  "force_auth_pending": false,
  "force_auth_flag": false,
  "manual_offline": false
}
```

`ip_changed=true` 表示在用地址变化，原票据不可直接用于新地址。线程数统计宿主服务循环和网卡工作线程。

## GET /api/logs

无查询参数时返回 200 和日志列表。`mtime` 使用 Unix 秒数。

```json
{
  "dir": "logs",
  "current": "netauth.log",
  "files": [
    { "name": "netauth.log", "size": 10240, "mtime": 1700000000, "current": true }
  ]
}
```

`ip_changed=true` 表示在用地址变化，原票据不可直接用于新地址。线程数统计宿主服务循环和网卡工作线程。

## GET /api/logs?file=…

文件名仅接受 `netauth.log` 或 `netauth.log.1`，支持百分号编码。成功返回 200 和 `text/plain; charset=utf-8`，正文为原始日志文本。文件不存在、不可读、超过 8 MiB 或参数无效时返回 404。

## POST /api/shutdown 与 GET /api/shutdown/status

- `POST /api/shutdown` 接收 `{exit?: bool, cancel?: bool}`。执行关闭保护顺序：1) 关闭并恢复系统代理；2) 关闭 TUN 虚拟网卡；3) 停止 mihomo；4) 并行注销所有网卡会话。返回 `202` 后通过 `GET /api/shutdown/status` 轮询进度与 `ok` / 错误明细；确认退出时再发送 `{"exit": true}` 通知服务进程退出（或在未确认退出前发送 `{"cancel": true}` 取消）。

- 清理尚未开始时取消会立即返回 `idle`。进行中的注销会先安全收尾，取消请求返回 202，随后回到 `idle`。所有网卡的注销结果汇总在 main_logout_ok 和 main_logout_error。重试使用原卡、原账号与原地址，不发起新登录。确认进入 idle 前不要提交新连接。取消不撤销已完成的注销。已确认退出后再取消返回 409。

## GET /api/proxy/status 与 POST /api/proxy/settings（系统服务、国内直连、进程名单与自定义分流）

代理基础设置持久化在配置目录的 `proxy.json`，按进程直连名单独立持久化在配置目录的 `bypass_processes.txt`（UTF-8 文本，一行一个进程名，支持 `*` 与 `?` 通配符，允许空行与 `#` 注释行；代码中无内置默认名单，文件缺失时为空列表；仓库 `packaging/bypass_processes.txt` 提供网心云 PCDN 模板）。若 `bypass_processes.txt` 不存在但旧版 `proxy.json` 含 `bypass_processes` 数组，启动时自动一次性迁移到 `bypass_processes.txt`，此后始终以 `bypass_processes.txt` 为准（不再读写 `proxy.json` 的 `bypass_processes` 字段）。其余代理接口详见 [GUI API 合同](12-GUI-API.md)。

自定义分流规则独立保存在配置目录的 `rules.txt`（与 `config.json`、`proxy.json` 同目录，UTF-8 文本，每次生成 `proxy-mihomo.yaml` 时动态读取）：
- **语法**：采用 mihomo rule 语法，一行一条，支持空行与整行 `#` 注释；格式为 `TYPE,PAYLOAD,TARGET[,no-resolve|src]`（或终止规则 `MATCH,TARGET`），规则类型须为大写字母/数字/连字符（支持 `AND`/`OR`/`NOT` 括号复合规则）。
- **可用目标（`TARGET`）**：
  - 始终可用：`DIRECT`、`REJECT`、`REJECT-DROP`、`PASS`
  - 依赖当前模式的目标：`proxy-select`、`proxy-auto`（需 `network_proxy=true`）；`dual-direct`（需 `link_aggregation=true`）；`eth-direct`、`wifi-direct`（需对应物理网卡参与当前代理/聚合配置）。
- **校验与转义安全**：格式非法、含控制字符、括号不匹配、第四段非 `no-resolve`/`src`、目标无效或在当前开关模式下不可用、以及位于 `MATCH` 之后的行均记录 `WARN` 日志并跳过（单文件最多读取 4096 条规则、单行最长 1024 字节）。所有写入 `proxy-mihomo.yaml` 的自定义规则均采用 YAML 单引号转义（`'` 转为 `''`），避免注入或语法破坏。
- **内置直连保护**　`rules.txt` 缺失时，程序尝试从 `rules.default.txt` 恢复。恢复失败会跳过用户规则。规则模式仍保留门户、本机、私网和 `100.64.0.0/10` 等网段的直连保护。

### Windows 系统服务与国内直连设置

`GET /api/proxy/status` 和成功的 `POST /api/proxy/settings` 均返回以下五个布尔字段。旧版 `proxy.json` 缺少的字段默认为 `true`。提交时省略字段会保留原值，传入字符串、数字或 `null` 会返回 400。

| 字段 | 作用 |
| --- | --- |
| `cn_domain` | 启用 `.cn`、`.中国`、`.公司`、`.网络`、网易云音乐专属后缀和 `GEOSITE,CN` 匹配。电脑开启网络代理时还会匹配 `cloudmusic.exe`。 |
| `cn_ip` | 启用 `GEOIP,CN` 匹配。规则允许解析未命中域名库的目标，直接访问 IP 时也会检查。 |
| `cn_aggregate` | 在电脑的 `link_aggregation=true` 时将上述命中的新连接交给 `dual-direct` 按网卡权重分配，否则走 `DIRECT`。此字段单独开启不会启用链路聚合。 |
| `windows_direct` | 在电脑规则模式下，将识别到的 Windows 连通性探测、时间同步、Teredo 和更新下载流量直连。关闭后这些请求继续匹配国内、订阅及兜底规则。 |
| `windows_update_aggregate` | 当 `windows_direct` 和电脑的 `link_aggregation` 同时开启时，将命中更新下载规则的新连接交给 `dual-direct` 按权重分配。关闭后更新下载和系统探测使用相同的单一出口。 |

例如，提交 `{"windows_direct":true,"windows_update_aggregate":false}` 保留系统服务直连，让更新下载也固定走一条线路。单独提交 `{"cn_aggregate":false}` 只关闭国内直连参与聚合，保留已有的 Windows 策略。

- **出口选择**　未启用聚合时，系统探测从电脑主网卡发出。启用动态聚合时，`na-windows-direct` 选择当前聚合列表中第一张可用网卡，权重变化不会将这些请求分散到多条线路。网卡离线后随可用列表更新。`pin_proxy` 只约束代理节点拨号。
- **匹配条件**　连通性探测和时间服务按专用域名匹配。`svchost.exe` 的 UDP 123 和 UDP 3544 分别按时间同步与 Teredo 处理。无法识别进程时，UDP 3544 还可以匹配 `teredo.ipv6.microsoft.com`、`win10.ipv6.microsoft.com` 和 `win1910.ipv6.microsoft.com`。其他程序访问任意 IP 的 UDP 3544 继续匹配后续规则。局域网发现使用的链路本地组播、SSDP 和受限广播保留在本地网络。
- **更新范围**　Windows Update 和 Microsoft Store 下载按 `windowsupdate.com`、`windowsupdate.microsoft.com`、`update.microsoft.com` 和 `delivery.mp.microsoft.com` 及其子域名匹配。Defender 定义更新还匹配 `definitionupdates.microsoft.com`。其他 Microsoft 产品的登录、网站和通用下载域名继续遵循原有分流。聚合以新连接为单位。
- **保存与恢复**　五项设置保存在 `proxy.json`，即使网络代理和链路聚合都关闭也可预先设置。生效规则变动时会重新生成配置并重启内核。单独修改 `windows_update_aggregate` 时，若系统服务直连或聚合已关闭，只保存偏好。写入或重启失败时恢复原设置并尝试恢复原运行状态。调用方应重新读取状态并核对 `api_ready`、`last_error` 和 `rules_warning`。

### 请求与状态

- `GET /api/proxy/status` 返回运行态、配置和 `bypass_processes`。订阅地址只显示 `subscription_configured` 和 `subscription_host`，兼容字段 `subscription_url` 始终为空。实际状态看 `mode_now`、`tun_now` 和 `system_proxy_now`，发出命令后应检查 `api_ready`。
- `POST /api/proxy/tun` 和 `POST /api/proxy/system_proxy` 接收带布尔字段 `enabled` 的 JSON 对象。缺少字段、类型错误、空请求或解析失败均返回 400，保留当前状态。仅当代理内核就绪时才能启用。
- 系统代理开启前先保存旧的 `ProxyEnable` 与 `ProxyServer`，区分原值为空和注册表项不存在。保留 Windows 原有例外列表。启动时若检测到上次未清理的快照，先恢复再尝试启动代理。若其他程序已经更改服务器地址，客户端保留外部修改。
- `POST /api/proxy/settings` 接收 `{link_aggregation?: bool, network_proxy?: bool, pin_proxy?: bool, cn_domain?: bool, cn_ip?: bool, cn_aggregate?: bool, windows_direct?: bool, windows_update_aggregate?: bool, mode?: "rule"|"global"|"direct", bypass_processes?: string[]}`。
  - `pin_proxy` 省略时保留原值，默认 `false`，持久化在 `proxy.json`。开启后代理节点使用主网卡，禁用按网卡测速。`GET /api/proxy/status` 返回 `pin_proxy` 和 `waiting_for_primary`，后者表示电脑代理节点正在等待主网卡。直连仍可聚合。
  - `bypass_processes` 省略时保留现有列表；传入后经校验写回 `bypass_processes.txt`（传入 `[]` 可清空）。
  - 校验规则：必须是字符串数组，每项自动去除首尾空白、去空、按大小写不敏感去重；最多 64 项、每项最长 128 字符，禁止逗号 `,`、路径分隔符 `/` `\`、控制字符、以 `#` 开头以及纯通配项（如 `*`、`?`、`?*`）；非法输入返回 `400`。加载文件时遇到损坏或非法条目记录 `WARN` 日志并跳过。
  - 当 `network_proxy=true` 且代理内核运行中时，修改 `bypass_processes` 会重新生成 `proxy-mihomo.yaml` 并重启 mihomo 生效（重启失败自动回滚）。
- `tun_health` 取值为 `off`、`checking`、`healthy`、`offline`、`unknown`、`degraded`、`recovering` 或 `failed`。仅确认本机 TUN 健康时 `tun_now=true`。读取状态不会触发恢复或联网探测。
- 首次安装驱动前记下当前 TUN 的正整数 `tun_generation`。安装成功后仅当有有效代次时向 `POST /api/proxy/tun` 提交 `{"enabled":true,"rebind":代次}` 以请求复核重绑。代次失效、TUN 已关闭或同代请求已登记时忽略，不会凭通知重新启用 TUN。
- 热点共享由 GUI 的显式开关控制。Windows 单独开启的热点继续由系统转发。客户端只使用网卡直收，缺少驱动时提示从官方下载安装。没有新增 HTTP 接口。`tun_now` 只代表电脑 TUN。
- 热点的代理、节点、UDP 策略、分流模式及聚合偏好单独保存，默认不启动。规则模式读取 `cn_domain`、`cn_ip`、`cn_aggregate`。热点全局模式跳过国内分流。移动热点与 TUN 网卡不参与认证或出口聚合。
- 规则生成顺序与生效边界：
  - 生成的 `proxy-mihomo.yaml` 显式写入 `find-process-mode: strict`，先执行电脑的内部模式选择。在规则模式中，后续业务规则按以下顺序组装。
    1. **门户与本地直连**。门户 IPv4 用 `IP-CIDR,<address>/32,DIRECT,no-resolve`，域名用 `DOMAIN,<host>,DIRECT`。代理规则生成器可识别 IPv6 单地址，但门户配置仍受认证链路支持范围限制。应用新门户后，运行中的内核会重载配置。随后匹配本机、私网、链路本地和保留网段。
    2. **自定义拒绝规则**。优先处理 `rules.txt` 中目标为 `REJECT` 或 `REJECT-DROP` 的具体规则，`MATCH` 单独保留为兜底。
    3. **进程直连**。仅 `network_proxy=true` 时读取 `bypass_processes.txt`，生成 `PROCESS-NAME,<name>,DIRECT`。名称含 `*` 或 `?` 时使用 `PROCESS-NAME-WILDCARD`。
    4. **其他自定义例外**。按文件顺序处理 `rules.txt` 中其余具体规则。
    5. **Windows 直连**　开启 `windows_direct` 时匹配系统探测、局域网发现与更新下载。
    6. **国内直连**　开启 `cn_domain` 时，依次检查网易云音乐进程、专属域名、国内后缀与域名库。开启 `cn_ip` 时再按 IP 匹配。缺少本地规则库时跳过依赖该库的规则，通过 `rules_warning` 提示。进程和后缀匹配无需读取域名库。
    7. **自定义兜底或订阅规则**　若存在有效的自定义 `MATCH`，写入后跳过订阅规则。否则仅在 `network_proxy=true` 时读取订阅文件中的 `rules:`。订阅目标 `DIRECT` 随聚合开关改为 `dual-direct` 或 `DIRECT`，保留 `REJECT`、`REJECT-DROP`、`PASS`，其余目标改为 `proxy-select`。
    8. **自动兜底**　之前未输出 `MATCH` 时，网络代理开启则用 `MATCH,proxy-select`，仅聚合开启则用 `MATCH,dual-direct`，其余用 `MATCH,DIRECT`。
  - 客户端仍报告 `rule`、`global`、`direct`。内核保持规则模式，内部 `na-mode` 选择器通过一次 PUT 切换策略。`rule` 选择 `PASS` 继续匹配业务规则。`global` 跳过进程、自定义、Windows 和国内直连规则，有节点时通过 `na-global-only` 使用 `proxy-select`，节点不支持的 UDP 会被拒绝。仅启用聚合时全局走 `dual-direct`。`direct` 直接走 `DIRECT`。
  - 进程识别依赖操作系统查询进程路径的权限。权限不足或连接已关闭时，依赖进程名的规则会跳过，继续检查域名等条件。
  - 仅开启聚合时不生成用户进程直连名单和订阅规则，仍应用门户、本地、自定义、Windows 和国内直连规则，跳过依赖 `proxy-select` 或 `proxy-auto` 的行。

### 网易云音乐的直连条件

RC4 沿用上述开关，不新增请求字段。电脑处于规则模式且 `cn_domain=true` 时，`music.163.com`、`music.126.net` 及其子域名按国内规则处理。`network_proxy=true` 时还会精确匹配进程名 `cloudmusic.exe`，包括该进程直接访问 IP 的连接。其他进程可继续通过域名或 IP 规则匹配。关闭 `cn_domain` 会同时关闭这两项音乐专属匹配，`cn_ip` 仍独立生效。

启用 `link_aggregation` 和 `cn_aggregate` 时，音乐专属规则将新连接交给 `dual-direct`，否则走 `DIRECT`。若用户已经把该进程加入 `bypass_processes`，名单会优先命中 `DIRECT`。具体自定义规则也优先于音乐专属规则。自动共享的热点使用独立的规则模式和出口，只匹配专属域名与通用国内规则，无法按手机进程名分流。

### 内核 DNS 策略

电脑的系统代理和 TUN 共用内核解析器，只有 TUN 使用 `fake-ip`。节点地址和直连目标使用国内 DoH。`windows_direct` 控制 Windows 专用域名策略，`cn_domain` 控制音乐专属域名、国内后缀与 `geosite:cn` 的解析策略。DNS 按查询域名选择解析器，进程规则只决定业务连接出口。电脑通过 `na-mode` 切换业务模式时保留现有 DNS 策略。

代理节点可用时，其余域名通过 `proxy-select` 查询境外 DoH。未启用代理或固定出口正等待主网卡时沿用国内解析。RC4 只在国内解析器内部按顺序切换加密服务，不配置全局备用 DNS。全部国内尝试失败时返回解析错误。详见 [内核解析与故障处理](21-mihomo-DLL.md#rc4-的国内-dns-容错)。

## GET /api/proxy/connections

读取电脑内核当前正在处理的连接。此接口只读，要求有效的宿主令牌。仅开启链路聚合也可读取。快照不包含绕过内核的连接、已经结束的连接或自动共享热点的独立内核连接。

成功返回 200。以下为单条连接示例，空列表返回 `{"connections":[]}`。

```json
{
  "connections": [
    {
      "id": "48dff23b-9665-439d-a5c7-03d77764ee07",
      "start": "2026-12-30T12:00:00+08:00",
      "metadata": {
        "process": "cloudmusic.exe",
        "network": "tcp",
        "host": "music.163.com",
        "destinationIP": "",
        "destinationPort": 443
      },
      "chains": ["na-w-0-0", "dual-direct"],
      "providerChains": ["na-links"],
      "rule": "GeoSite",
      "rulePayload": "CN",
      "upload": 2048,
      "download": 1048576
    }
  ]
}
```

- `id` 标识当前连接，`start` 是 RFC 3339 时间。`upload` 与 `download` 为该连接累计字节数。UDP 可能复用会话，单行不能代表每个数据包的去向。
- `metadata` 只保留进程文件名、协议、主机、目标 IP 和端口。未识别的进程或目标字段可为空。响应不提供本机源地址、进程完整路径、认证信息、URL 查询参数或自定义节点名。
- `chains` 和 `providerChains` 仅含允许公开的内置路由标识，可为 `null`。先检查代理提供者（如 `sub`）或代理组（如 `proxy-select`、`proxy-auto`）。即便同一链上还有 `dual-direct`，也按代理连接识别。只有聚合直连标识的连接归为直连，信息不足时归为未识别。
- `rule` 为命中的规则类型。仅 `GeoSite`、`GeoIP`、`Domain` 和 `DomainSuffix` 可附带经过筛选的 `rulePayload`。
- 内核未就绪返回 409。内核缺少快照能力、超过 20,000 条或 8 MiB、无法取得完整快照时返回 503，不返回截断的数据。

## 订阅与测速任务

Windows 在 `proxy.json` 中用当前用户的 DPAPI 保护 `subscription_url_dpapi` 和 `secret_dpapi`。无法解密时保留原文件，需在原 Windows 用户环境处理。内核读取的 `proxy-mihomo.yaml` 仍含运行所需的明文控制密钥。该文件、节点文件、订阅缓存和事务恢复文件均使用私有文件权限，不应分享或加入版本控制。

保存订阅、刷新和测速通过后台线程执行网络请求。每次仅接受一个任务。提交成功返回 202 和 `job_id`，结果及取消方式见 [GUI 接口文档](12-GUI-API.md)。下载上限 4 MiB。下载中断、超时、超限或规则校验失败均不替换现有订阅。写入或重启失败会回滚文件并尝试重启原内核，仍无法启动时恢复系统代理。

本地控制器的同步请求按单个请求共用 2 秒预算。异步任务超时或取消时，服务立即停止接收其结果，尚在等待网络调用返回的线程会占用后台任务名额直至释放。

订阅的 `rules` 支持顶层块列表。列表项可与键同列或统一缩进，支持整行注释、行尾注释、单引号和 JSON 兼容的双引号字符串。非空行内数组、多行标量、无法解析的引号和重复的 `rules` 键会导致更新被拒绝。遇到依赖外部规则库的 `RULE-SET`、`SUB-RULE` 或未知规则时拒绝更新，保留旧文件。首条 `MATCH` 或 `FINAL` 终止后续订阅规则。

新增或导入节点需要提供 `mihomo_validate_provider` 的配套 DLL。写入前以仅限当前用户读取的恢复文件 `proxy.na-tmp-provider` 保存旧订阅和节点。最后写入 `proxy.json` 的 `provider_generation` 标记提交成功。若中途退出，启动时按代号核对，未提交则恢复原文件，已提交则只清理恢复文件。恢复完成前暂停网络代理启动。

### 节点测速与自动选优

`POST /api/proxy/delay` 支持 `{}`、`{"group":"main"}` 和 `{"group":"proxy-auto"}`。三者都测 `proxy-auto` 组，使用与电脑自动选优相同的 `sub` 节点和拨号策略。开启 `pin_proxy` 时走主网卡，未固定且开启聚合时按聚合策略选择出口。未固定时仍可显式指定已生成的 `delay-eth` 或 `delay-wifi` 进行单独诊断，结果去除 `[E] ` 或 `[W] ` 前缀。这些副本不参与 `proxy-auto` 的评分。

- 电脑节点的手测与后台检查共用 4 个并发名额。单节点获取名额后有 5 秒完成整轮测量。手测组的总时限为 180 秒，包含排队。宿主为任务预留 190 秒，便于收尾。
- 测试站为 `https://www.gstatic.com/generate_204`。经节点拨号后发出 HTTPS HEAD 请求，要求状态码 204。首次耗时含拨号、握手和首个响应。随后在同一连接上再请求 3 次，不把重新建连的耗时充作复用延迟。
- `GET /api/proxy/job` 的测速结果保持节点名到毫秒数的映射，例如 `{"节点 A":79,"节点 B":0}`。至少两次复用请求成功才返回正数。0 表示没有有效中位数，具体失败原因见节点测量记录。

`GET /api/proxy/nodes` 返回的 `providers.providers.sub.proxies[]` 中，已测节点可包含以下字段。示例中的三个有效样本为 76、79、82 毫秒。

```json
{
  "name": "节点 A",
  "esnQuality": {
    "cold": 159, "median": 79, "jitter": 6,
    "success": 3, "total": 3, "at": 1798603200,
    "error": "", "score": 102
  }
}
```

| 字段 | 含义 |
| --- | --- |
| `cold` | 首次访问成功所需的毫秒数，未成功为 0 |
| `median` | 成功复用请求的中位数，单位为毫秒。仅两个样本时取平均并向上取整 |
| `jitter` | 成功样本最大值减最小值，单位为毫秒。少于两个样本时无有效抖动值 |
| `success`、`total` | 成功的复用请求数和计划次数，后者固定为 3，均不含预热 |
| `at` | 测量完成的 Unix 时间戳，单位为秒 |
| `error` | 成功时为空。失败码包括 `timeout`、`canceled`、`dns`、`dial`、`tls`、`http`、`status`、`closed`、`invalid`。部分请求失败时可同时有有效中位数 |
| `score` | 自动选优评分。0 表示没有有效评分，正值越小越好 |

评分为 `median + floor(jitter / 2) + floor(max(cold - median, 0) / 4) + 250 × (total - success)`。自动选优使用最近 15 分钟的有效评分。若当前节点的评分与最佳值相差不超过 50，则保持当前节点，减少频繁切换。没有有效评分时优先尝试未测或过期节点，均已失败时保留仍存在的当前实际节点或回退到首个实际节点。只有策略动作时自动选优拒绝转发。测速保留用户的手动选择。

## 非 API 路径

旧版内置 WebUI 与 `--portal` 静态资源已移除。未注册路径先经过同源/回环 `Host` 校验（不通过返回 `403 {"error":"forbidden"}`），通过后未知 `/api/*` 路径返回 `404 {"error":"not_found"}`，其他路径（如 `GET /`、`/assets/*`）返回空正文 `404`。

## 错误响应

业务错误的响应类型为 `application/json; charset=utf-8`。解析器拒绝的请求、已知路径上的不支持方法，以及非 `/api/*` 的未注册路径可只返回状态码。

| 状态码 | JSON 正文或含义 |
| --- | --- |
| 400 | `{"error":"invalid_request"}`。HTTP 标头或请求行无效时正文为空。 |
| 403 | `{"error":"forbidden"}`，来源或 POST 媒体类型未通过校验。 |
| 404 | `{"error":"not_found"}`，API 路径或日志不可用。 |
| 405 | 已知 API 路径不支持该方法，正文为空。 |
| 409 | `{"error":"conflict"}`，修订号或操作冲突。带具体原因时返回 `{"error":"request_refused","message":"…"}`。 |
| 413 | HTTP 请求体超过上限，正文为空。 |
| 422 | `{"error":"invalid_configuration"}`，配置读入或验证失败。 |
| 431 | HTTP 标头超过上限，正文为空。 |
| 500 | `{"error":"internal_error"}`，保存或生成响应失败。解析阶段的内部错误正文为空。 |
| 503 | 所需内核能力不可用或暂时无法返回完整的实时连接快照。 |
