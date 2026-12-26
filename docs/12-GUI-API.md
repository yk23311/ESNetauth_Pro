# ESNetauth_Pro GUI API 合同（给 Avalonia UI）

Base URL: `http://127.0.0.1:8888`（C 核心 websrv，已实现；UI 只消费）
所有请求/响应 JSON 为 UTF-8。错误响应：非 2xx + `{"error":"…","message":"中文说明"}`。无登录鉴权。

## 通用状态（建议每 2 秒轮询）

### GET /api/status/sys
`version`, `uptime_ms`, `program_enabled`(bool), `configured`, `config_corrupt`, `account_count`, `portal_live`, `portal_live_port`, `portal_source`, `force_auth_pending`

### GET /api/status/auth
`status`(bool 已认证), `reachable`, `offline`, `logout_pending`, `force_logout_pending`, `force_logout_ok`, `probe`(ok/timeout/…), `network`: {`internet`("up"/…), `probe`, `stale`}

## 认证动作（POST，body 可为 `{}`）
- `POST /api/connect`
- `POST /api/disconnect`
- `POST /api/restartAuth`
- `POST /api/forceLogout`
成功返回 2xx；随后可重新 GET /api/status/auth。

## 副会话（原 Wi‑Fi 第二会话）
- `GET /api/wifi/status` → `enabled`, `link_up`, `inited`, `online`, `nic`("wifi"|"ethernet"), `auth`("mobile"|"windows"), `force_logout_pending`, `ip`, `state`（未启用/链路断开/已认证/空闲/…）, `status_code`, `last_error`
- `POST /api/wifi/enable` `{enabled: bool}`
  - 勾选启用时仅在 `link_up && config.enabled && config.auto_auth` 时自动拉起副会话认证；否则仅保存启用态并保持「待启动」。
- `POST /api/wifi/command` `{command: "connect"|"disconnect"|"reauth"|"force_logout"}`
  - 当全局 `config.enabled=false` 时，`connect`/`reauth` 返回带原因的 `409`；全局 `enabled=true` 时 `connect`/`reauth` 在副会话未启用或未初始化时会自动启用/初始化并发起认证；`force_logout` 是异步排队（status.force_logout_pending=true → 完成后变 false 并更新 state）。

## 会话分配（主/副网卡与认证方式，持久化于 `sessions.json`）
- `GET /api/sessions/config` → `{main_nic:"ethernet"|"wifi", secondary_nic:"wifi"|"ethernet", auth:{ethernet:"windows"|"mobile", wifi:"windows"|"mobile"}, main_auth, secondary_auth, reinit_pending, last_error}`
- `POST /api/sessions/config` `{main_nic?, auth?:{ethernet?, wifi?}, changed_nic?}`
  - 两网卡认证方式不能相同；冲突时自动交换另一张网卡，并在响应返回 `swapped: true` 与 `swap_message`。
  - 修改生效后在后台异步尽力注销旧的主/副会话 → 按新网卡与通道重新初始化 → 仅在 `config.enabled && config.auto_auth` 时自动触发重新认证（否则仅完成重新初始化，等待手动连接；如代理内核运行中，一并重启以更新主会话腿配置）；可轮询 `GET /api/sessions/config` 观察 `reinit_pending` 与 `last_error`。

## 安全退出保护
- `POST /api/shutdown` `{exit?: bool, cancel?: bool}`
  - `{exit: false}`（或 `{}`）：返回 `202`，依次关闭系统代理（恢复原注册表值）→ 关闭 TUN → 停止 mihomo → 注销主+副会话；不立即退出进程。
  - `{exit: true}`：若已完成清理则确认退出进程（约 200ms 后退出）；否则在清理完成后直接退出进程。
  - `{cancel: true}`：在未确认退出时复位关闭状态，恢复正常运行。
- `GET /api/shutdown/status` → `{state:"idle"|"running"|"done", ok, pid, exit_requested, system_proxy_closed, tun_closed, mihomo_stopped, main_logout_ok, secondary_logout_ok, main_logout_error, secondary_logout_error, message}`

## 代理 / 聚合

### GET /api/proxy/status
`available`, `running`, `api_ready`, `pid`, `mode`("rule"|"global"|"direct"), `system_proxy`, `system_proxy_now`, `tun`, `elevated`(bool 管理员), `link_aggregation`, `network_proxy`, `enabled`, `main_nic`("ethernet"|"wifi"), `proxy_port`(7899), `api_port`(9099), `subscription_url`, `updated_at`, `node_count`, `upload`, `download`, `total`, `expire`(unix 秒), `import_name`(空=订阅节点来源), `bypass_processes`(string[] 不走代理的进程列表), `last_error`

### POST /api/proxy/settings
`{link_aggregation?: bool, network_proxy?: bool, mode?: "rule"|"global"|"direct", bypass_processes?: string[]}` （可任意组合）
- 两个开关独立，无 `proxy.json` 时**默认均关闭（`link_aggregation=false`、`network_proxy=false`）**，需要手动开启：全关→内核停；仅链路聚合→直连双路；仅网络代理→节点(单腿)；都开→节点+直连都双路。
- `bypass_processes`（独立持久化于配置目录 `bypass_processes.txt`，UTF-8，一行一个进程名，允许空行与 `#` 注释行）：不走代理的进程名列表。代码中无硬编码默认名单，文件缺失时为空列表（仓库 `packaging/bypass_processes.txt` 提供网心云 PCDN 模板）；若 `bypass_processes.txt` 不存在而旧 `proxy.json` 含 `bypass_processes` 字段，启动时自动一次性迁移至 `bypass_processes.txt`，此后不再读写 `proxy.json` 中的该字段。校验：最多 64 项、每项最长 128 字符，自动去首尾空白/去空/大小写不敏感去重，禁止 `,`、`/`、`\`、控制字符、以 `#` 开头与纯通配项（如 `*`、`?*`），非法输入返回 `400`。
- 自定义分流规则（独立文件 `rules.txt`，位于配置目录、与 `proxy.json` 同级，UTF-8）：mihomo rule 语法，一行一条（`TYPE,PAYLOAD,TARGET[,no-resolve|src]` 或 `MATCH,TARGET`），支持空行与 `#` 注释行；可用目标包括 `DIRECT` / `REJECT` / `REJECT-DROP` / `PASS` / `proxy-select` / `proxy-auto` / `dual-direct` / `eth-direct` / `wifi-direct`（格式不合法或当前模式下目标不可用的行记录 `WARN` 日志并跳过，输出采用 YAML 单引号转义）。代码中不再硬编码私网兜底规则和 TUN `100.64.0.0/10` 规则，随包模板见 `packaging/rules.txt`；文件缺失时仅保留配置派生的门户 IP 直连与末尾自动 `MATCH` 兜底。代理页提供「编辑分流规则 (rules.txt)」快捷按钮打开文件（保存后重新开关代理或刷新订阅生效）。
- 规则生成顺序与生效边界：生成的 `proxy-mihomo.yaml` 显式写入 `find-process-mode: strict`，`rules:` 按 **1) `bypass_processes.txt` 进程直连规则（仅 `network_proxy=true`）→ 2) 门户 IP `/32` 直连 → 3) `rules.txt` 自定义分流规则 → 4) 订阅 `rules:`（仅 `network_proxy=true` 且有订阅规则，目标自动改写：`DIRECT`→`dual-direct`/`DIRECT`、`REJECT`/`REJECT-DROP`/`PASS` 保留、其余→`proxy-select`）→ 5) 末尾自动兜底 `MATCH`** 顺序生成。`mode="global"` 下 mihomo 跳过全部 `rules:`，按进程直连与自定义分流规则均不生效。进程识别依赖系统权限（管理员 / TUN 模式已满足），非管理员系统代理模式下若目标为高权限/服务进程或短连接查询失败，将静默回落到后续规则。
- 切换开关或在 `network_proxy=true` 运行态修改 `bypass_processes` 会重新生成配置并重启 mihomo，`api_ready` 短暂 false（约 1–2s），之后自动恢复。

### 其它 POST
- `/api/proxy/system_proxy` `{enabled: bool}`（需 api_ready；enabled=true 失败会 400）
- `/api/proxy/tun` `{enabled: bool}`（`elevated=false` 时返回 400「需要管理员」）
- `/api/proxy/subscribe` `{url}` → 抓订阅、写节点
- `/api/proxy/refresh` `{}` → 重新抓订阅
- `/api/proxy/import` `{name: "file.yaml", text: "<整个 Clash YAML 文本>"}` → 只取 `proxies:` 节点（改 proxy-nodes.yaml 并设 import_name）；无 proxies 返回 400
- `/api/proxy/select` `{group: "proxy-select", name: "<节点名>"}` → 切换当前节点
- `/api/proxy/delay` `{}`（或 `{group: "proxy-auto"}`）→ 默认只测**主会话腿**专用组（`delay-eth` / `delay-wifi`，分别绑定 `eth-direct` / `wifi-direct`），并将带前缀节点名映射回统一节点名返回 `{ "节点名": 毫秒, ... }`（约 5 秒；超时值 0）

### GET /api/proxy/nodes（统一节点的数据，最多每 15s 拉一次即可）
返回 `{main_nic, mihomo:{proxies:{…}}, providers:{providers:{…}}}`：
- **统一节点组**：`mihomo.proxies["proxy-select"]` → `{ type:"Selector", now:<当前节点名>, all:[<节点名>…] }`
  - `all[0]` 固定是 `"proxy-auto"`（整组自动选择）；后面是 provider 里的节点（含 4 个信息节点：官网/更新时间/剩余时长/…，可照常显示）。
- `mihomo.proxies["proxy-auto"]` → url-test 组（`all` 22 个真实节点，`now` 为最快节点）
- `mihomo.proxies["dual-direct"]` → load-balance（eth-direct/wifi-direct；链路聚合用，一般不显示给用户）
- 主会话腿延迟历史：优先读取 `providers.providers["sub-delay-eth"]`（`main_nic=ethernet`，去 `[E] ` 前缀）或 `providers.providers["sub-delay-wifi"]`（`main_nic=wifi`，去 `[W] ` 前缀）；兼容旧后端时回退 `providers.providers["sub"]`。

⚠️ 旧的 leg-eth / leg-wifi / dual-proxy 分组已删除（不再分有线/Wi‑Fi 节点）。

## 日志
- `GET /api/logs` → `{dir, current, files:[{name, size, mtime, current}]}`
- `GET /api/logs?file=<urlencoded name>` → text/plain 文本

## 设置（v2 配置）
- `GET /api/v2/config` → `{api_version, revision, selected_account_id, config:{enabled, auto_auth, web_external_acc, log_lv, log_dir, conn_timeout, op_timeout, web_port, accounts:[{id, username, province, portal, portal_port, mscgip, password_set}]}}`
  - `enabled`（认证启用，默认 `false`）：总开关；关闭后既不自动连接，也拒绝手动 `/api/connect`、`/api/restartAuth`（409）。
  - `auto_auth`（自动认证与重连，默认 `true`，旧配置无此字段时默认 `true`）：开启时启动/应用/会话切换自动连接且失败/掉线/过期自动重试恢复；关闭时仅支持手动连接（在线期间心跳与状态轮询照常）。
  - `province` 仅支持 `"hunan"`。
- 保存：把 GET 的 JSON 原样取来，改 `config.enabled` / `config.auto_auth`（或其它字段）→ `POST /api/v2/config`（同一 JSON）→ `POST /api/applyConfigs` `{"apply":true}`

## 核心服务托管与退出保护
- 单 exe 架构：`ESNetauth_Pro.exe`（Avalonia GUI）在同进程内通过 P/Invoke 加载 `ESNetauthProHost.dll`。
- 启动顺序：定位 `config.json` 并切换工作目录 → 调用 `esnetauth_host_start(configPath, null)` 在后台线程拉起本地回环 HTTP API（默认 `127.0.0.1:8888`）→ 轮询 `GET /api/status/sys` 建立连接。
- 隐藏到任务栏托盘：不停止进程内核心服务、不注销认证。
- 正常退出（X 选退出 / 托盘退出 / Windows 关机注销 / 外部触发 `POST /api/shutdown {"exit":true}`）：先通过 `POST /api/shutdown` 执行关闭保护（关系统代理 → 关 TUN → 停 mihomo → 注销主+副会话）；确认退出后发送 `POST /api/shutdown {"exit":true}`（内嵌模式不调用 `ExitProcess`，仅标记 `exit_requested` 并退出后台线程），GUI（含托盘隐藏态）在主动退出或轮询检测到 `exit_requested` 后调用 `esnetauth_host_stop_timeout()` 有界等待清理完成，最后执行 `Application.Shutdown()`。
- GUI 本地偏好（`close_behavior`、`start_minimized_to_tray`）保存于 `gui-settings.json`；开机自启动写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ESNetauth_Pro`（开启/关闭时自动清理旧 `ESNetauth_Pro_Gui` 键值；若旧键仍指向旧 GUI 路径则视为未启用）。