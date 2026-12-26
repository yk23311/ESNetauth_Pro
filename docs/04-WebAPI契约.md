# 本机 HTTP API 契约（P3 必须逐字段兼容）

桌面 GUI 客户端调用以下 `/api/*` 接口（旧版 `portal/` WebUI 已移除）。

## 监听与请求校验

Web 服务在同一端口监听 IPv4 回环 127.0.0.1 和 IPv6 回环 ::1。IPv6 绑定失败时继续提供 IPv4 服务。`web_external_acc` 仅在监听器绑定到非回环地址时放宽来源校验。当前版本仅绑定回环地址，开启此项后仍执行以下校验。

- HTTP/1.1 要求恰好一个非空 `Host`。重复的 `Host`、`Origin`、`Content-Type` 或 `Content-Length` 返回 400。标头值两端的空格和制表符会被移除。
- 所有 HTTP 请求（包括 `/api/*` 与未注册路径）均要求 `Host` 为 `127.0.0.1`、`localhost`（大小写不敏感）或代表 IPv6 回环的括号字面量（如 `[::1]`），可带 1–65535 的数字端口。HTTP/1.0 缺少 `Host` 时也会被业务校验拒绝。
- 有 `Origin` 时，其值必须是 `http://` 加请求 `Host` 的同一主机和端口，省略端口按 80 处理。`localhost:8888` 与 `127.0.0.1:8888` 是不同来源。
- POST 路由要求媒体类型为 `application/json`，类型名大小写不敏感，可带参数，如 `application/json; charset=utf-8`。
- 业务校验失败返回 `403 {"error":"forbidden"}`。本机回环接口无额外登录或配对流程。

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

## POST /api/applyConfigs

发送 `{"apply":true}`。204 表示已接受应用请求，应用操作由后续服务循环执行。请求体缺少 `apply: true` 时返回 400，已有操作排队或新端口无法绑定时返回 409，磁盘配置无效时返回 422。端口更改生效后使用新地址访问。

## POST /api/connect、/api/disconnect、/api/restartAuth

声明 JSON 媒体类型并发送 `{}`。分别请求连接、断开并暂停自动重连、重新认证。204 表示命令已接收，可通过状态接口和日志查询结果。已有冲突操作时返回 409。认证停用时，连接或重新认证返回带原因的 409。

## GET /api/status/auth

```json
{
  "status": true,
  "reachable": true,
  "offline": false,
  "logout_attempted": false,
  "logout_confirmed": false,
  "logout_pending": false,
  "force_logout_pending": false,
  "force_logout_ok": false,
  "force_logout_store_delete_failed": false,
  "probe": "ok",
  "network": {
    "internet": "up",
    "probe": "ok",
    "stale": false,
    "configured": true,
    "service_reachable": true
  }
}
```

- `probe`（同时位于顶层与 `network.probe`）取值：`ok` / `timeout` / `failed` / `stale`
  - `ok`：最近一次探测收到了有效 HTTP 响应（主探测返回 204/302，或主探测超时/失败后通过内置 IP 直连回退收到任意 HTTP 响应）
  - `timeout`：最近一次探测超时（主探测超时且全部 IP 直连回退均无响应）
  - `failed`：最近一次探测连接/解析失败或返回非 204/302（且全部 IP 直连回退均无响应）
  - `stale`：尚无探测结果或结果已过期（超过 2 倍状态轮询间隔）
- **IP 直连探测回退**：当非回环主探测（默认 `http://connect.rom.miui.com/generate_204`）返回超时或失败时，客户端会使用相同的物理网卡绑定按顺序尝试 `http://223.5.5.5/`、`http://1.1.1.1/`、`http://119.29.29.29/`（单次超时 `min(3000 ms, 配置超时)`）。回退端点为纯 IP 字面量，不经过 DNS 解析，因此在代理/VPN 的 fake-IP TUN 模式下也能正常工作。回退响应中，只有 `302` 且 `Location` 的主机和端口匹配配置门户时判定为需要认证（`internet="captive"`、`probe="ok"`）并照常解析跳转参数；其他任意收到的 HTTP 状态码（`200`/`204`/`301`/`403`/`404`/`5xx` 或非门户 `302`）均判定为互联网可用（`internet="up"`、`probe="ok"`）；全部回退无响应时保留主探测的 `timeout`/`failed` 结果。
- `internet` 取值：`up` / `down` / `captive`
  - `up`：探测新鲜且返回直通（主探测 204 或 IP 直连回退收到非门户 HTTP 响应），**或**引擎处于在线（`status=true`）且会话存活（最近心跳 `KEEP` 在 2 倍心跳间隔内成功，或 `STATE` 在 2 倍状态轮询间隔内返回正常）；单次探测超时不会将存活会话误判为无网/离线
  - `captive`：仅当探测新鲜且返回需要认证（302，含 IP 直连回退捕获到的配置门户 302）**且**引擎未处于在线状态时返回
  - `down`：其他情况（包括离线时的探测超时/失败，或 `stale=true`）
- 前端优先用 `network` 判定联网；缺失时回退到 `/api/status/online` 的状态码。当 `status=true` 且 `internet="up"` 但 `probe` 为 `timeout`/`failed` 时，界面显示“在线（探测超时）”/“在线（探测失败）”而非离线；`probe="stale"` 时保持“状态未知”。
- `reachable=false` 时前端显示“认证服务不可达”。
- `force_logout_pending` 表示最近的强制注销已排队、正在执行或在等待重试。`force_logout_ok` 表示门户确认且会话文件已清理。`force_logout_store_delete_failed` 表示门户确认注销后清理本机文件失败。服务接受新请求时重置两个结果字段。

## GET /api/status/online

**返回 HTTP 状态码，不带 JSON**：

| 状态码 | 前端含义 |
| --- | --- |
| 204 | 互联网正常 |
| 302 | 需要认证 |
| 503 | 离线 |

## GET /api/status/sys

```json
{
  "version": "2.2.0",
  "uptime_ms": 123456,
  "log_level": 4,
  "log_dir": "logs",
  "config_file": "ESNetauth.json",
  "program_enabled": true,
  "configured": true,
  "config_corrupt": false,
  "restart_pending": false,
  "account_count": 1,
  "thread_count": 1,
  "portal_live": "175.12.104.1",
  "portal_live_port": 10001,
  "portal_source": "dhcp",
  "force_auth_pending": false,
  "force_auth_flag": false,
  "manual_offline": false
}
```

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

## GET /api/logs?file=…

文件名仅接受 `netauth.log` 或 `netauth.log.1`，支持百分号编码。成功返回 200 和 `text/plain; charset=utf-8`，正文为原始日志文本。文件不存在、不可读、超过 8 MiB 或参数无效时返回 404。

## POST /api/forceLogout

声明 JSON 媒体类型并发送 `{}`。`202 {"queued":true}` 表示请求已排队。服务每次循环至多尝试一次，最多尝试三次，失败后分别等待 1 秒和 2 秒。等待门户响应期间仍可读取状态。没有会话可注销，或已有强制注销或配置应用在处理时，返回带原因的 409。

服务优先注销内存中的会话。读取磁盘 `session.json` 时，门户主机、端口和账号必须匹配运行配置。服务根据保存的 MAC 和 IPv4 重新查找唯一的当前网卡，并使用查到的接口索引。超过 24 小时的记录仅可通过手动强制注销重试。无法唯一确认网卡时保留文件并跳过发送。门户确认注销后暂停自动重连。结果见 `/api/status/auth` 和日志。`session.json` 含有门户票据，请勿分享。

## GET / POST /api/sessions/config

会话分配持久化在配置目录的 `sessions.json`（默认 `main_nic="ethernet"`，`auth.ethernet="windows"`，`auth.wifi="mobile"`）。

- `GET /api/sessions/config` 返回当前主/副网卡与认证方式、`reinit_pending` 及 `last_error`。
- `POST /api/sessions/config` 接收 `{main_nic?, auth?:{ethernet?, wifi?}, changed_nic?}`。若两张网卡认证方式相同，服务端自动交换另一张网卡并在响应中返回 `swapped: true` 与 `swap_message`；配置变更后异步尽力注销旧的主/副会话并用新网卡和通道重新初始化，仅在 `enabled=true && auto_auth=true` 时自动触发重新认证（否则仅完成重新初始化，需手动连接；若代理内核运行中同时重启以刷新主会话腿）。

## POST /api/shutdown 与 GET /api/shutdown/status

- `POST /api/shutdown` 接收 `{exit?: bool, cancel?: bool}`。执行关闭保护顺序：1) 关闭并恢复系统代理；2) 关闭 TUN 虚拟网卡；3) 停止 mihomo；4) 尽力注销主会话与副会话。返回 `202` 后通过 `GET /api/shutdown/status` 轮询进度与 `ok` / 错误明细；确认退出时再发送 `{"exit": true}` 通知服务进程退出（或在未确认退出前发送 `{"cancel": true}` 取消）。

## GET /api/proxy/status 与 POST /api/proxy/settings（按进程直连与自定义分流规则）

代理基础设置持久化在配置目录的 `proxy.json`，按进程直连名单独立持久化在配置目录的 `bypass_processes.txt`（UTF-8 文本，一行一个进程名，支持 `*` 与 `?` 通配符，允许空行与 `#` 注释行；代码中无内置默认名单，文件缺失时为空列表；仓库 `packaging/bypass_processes.txt` 提供网心云 PCDN 模板）。若 `bypass_processes.txt` 不存在但旧版 `proxy.json` 含 `bypass_processes` 数组，启动时自动一次性迁移到 `bypass_processes.txt`，此后始终以 `bypass_processes.txt` 为准（不再读写 `proxy.json` 的 `bypass_processes` 字段）。其余代理接口详见 [GUI API 合同](12-GUI-API.md)。

自定义分流规则独立保存在配置目录的 `rules.txt`（与 `config.json`、`proxy.json` 同目录，UTF-8 文本，每次生成 `proxy-mihomo.yaml` 时动态读取）：
- **语法**：采用 mihomo rule 语法，一行一条，支持空行与整行 `#` 注释；格式为 `TYPE,PAYLOAD,TARGET[,no-resolve|src]`（或终止规则 `MATCH,TARGET`），规则类型须为大写字母/数字/连字符（支持 `AND`/`OR`/`NOT` 括号复合规则）。
- **可用目标（`TARGET`）**：
  - 始终可用：`DIRECT`、`REJECT`、`REJECT-DROP`、`PASS`
  - 依赖当前模式的目标：`proxy-select`、`proxy-auto`（需 `network_proxy=true`）；`dual-direct`（需 `link_aggregation=true`）；`eth-direct`、`wifi-direct`（需对应物理网卡参与当前代理/聚合配置）。
- **校验与转义安全**：格式非法、含控制字符、括号不匹配、第四段非 `no-resolve`/`src`、目标无效或在当前开关模式下不可用、以及位于 `MATCH` 之后的行均记录 `WARN` 日志并跳过（单文件最多读取 4096 条规则、单行最长 1024 字节）。所有写入 `proxy-mihomo.yaml` 的自定义规则均采用 YAML 单引号转义（`'` 转为 `''`），避免注入或语法破坏。
- **无硬编码兜底**：代码中不再写死私网/本机直连规则与 TUN `100.64.0.0/10` 规则，均移至随包模板 `packaging/rules.txt`。当配置目录缺失 `rules.txt` 时不注入任何内置自定义规则，仅保留配置派生的门户 IP 直连与末尾自动 `MATCH` 兜底。

- `GET /api/proxy/status` 返回代理运行态及配置，包含字符串数组 `bypass_processes`（来自 `bypass_processes.txt`）。
- `POST /api/proxy/settings` 接收 `{link_aggregation?: bool, network_proxy?: bool, mode?: "rule"|"global"|"direct", bypass_processes?: string[]}`：
  - `bypass_processes` 省略时保留现有列表；传入后经校验写回 `bypass_processes.txt`（传入 `[]` 可清空）。
  - 校验规则：必须是字符串数组，每项自动去除首尾空白、去空、按大小写不敏感去重；最多 64 项、每项最长 128 字符，禁止逗号 `,`、路径分隔符 `/` `\`、控制字符、以 `#` 开头以及纯通配项（如 `*`、`?`、`?*`）；非法输入返回 `400`。加载文件时遇到损坏或非法条目记录 `WARN` 日志并跳过。
  - 当 `network_proxy=true` 且代理内核运行中时，修改 `bypass_processes` 会重新生成 `proxy-mihomo.yaml` 并重启 mihomo 生效（重启失败自动回滚）。
- 规则生成顺序与生效边界：
  - 生成的 `proxy-mihomo.yaml` 显式写入 `find-process-mode: strict`，`rules:` 严格按以下顺序组装：
    1. **按进程直连规则**（来自 `bypass_processes.txt`，仅 `network_proxy=true` 时生成）：`PROCESS-NAME,<name>,DIRECT`（含 `*` 或 `?` 时为 `PROCESS-NAME-WILDCARD,<name>,DIRECT`）。
    2. **门户 IP 直连规则**（配置派生，当 `portal` 非空时自动生成）：`IP-CIDR,<portal>/32,DIRECT,no-resolve`。
    3. **自定义分流规则**（来自配置目录 `rules.txt`，文件存在且校验通过的行按顺序写入）。
    4. **订阅规则**（仅 `network_proxy=true`、订阅文件存在 `rules:` 且前序未出现 `MATCH` 时动态写入；目标自动改写：`DIRECT` → `link_aggregation ? "dual-direct" : "DIRECT"`，`REJECT`/`REJECT-DROP`/`PASS` 保留，其余目标 → `proxy-select`）。
    5. **自动兜底 `MATCH`**（若前序未输出 `MATCH` 则自动追加在最后：`network_proxy=true` → `MATCH,proxy-select`；仅 `link_aggregation=true` → `MATCH,dual-direct`；其余 → `MATCH,DIRECT`）。
  - `mode: "global"` 下 mihomo 直接走 `GLOBAL`、跳过全部 `rules:`，按进程直连与自定义分流规则均**不生效**。
  - 进程识别依赖操作系统查询进程路径权限（管理员 / TUN 模式已满足）；非管理员系统代理模式下若目标进程为高权限/系统服务，或高频短连接在查表前已关闭导致识别失败，规则不命中并静默回落到后续规则 / `MATCH`。
  - `network_proxy=false` 时不生成按进程直连规则和订阅规则，但仍应用门户 IP 直连、`rules.txt`（自动跳过依赖 `proxy-select`/`proxy-auto` 的行）以及末尾 `MATCH`（`link_aggregation=true` 时为 `MATCH,dual-direct`，否则 `MATCH,DIRECT`）。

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
