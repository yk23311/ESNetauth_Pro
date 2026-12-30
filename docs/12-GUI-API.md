# ESNetauth_Pro GUI API 合同（Avalonia，3.1.0-rc6）

GUI 从当前进程的宿主 DLL 获取实际回环端口和实例凭据。每个 `/api/*` 请求带 `X-ESNetauth-Token`，不使用系统代理，不跟随重定向。宿主未就绪或已停止时禁用相关操作。JSON 使用 UTF-8，非 2xx 响应携带错误信息。

## 通用状态（建议每 2 秒轮询）

### GET /api/status/sys
`version`, `active_revision`, `preferred_web_port`, `listening_web_port`, `apply_pending`, `ip_changed`, `uptime_ms`, `program_enabled`(bool), `configured`, `config_corrupt`, `account_count`, `portal_live`, `portal_live_port`, `portal_source`, `force_auth_pending`

### 网卡与认证状态

以 `GET /api/links` 为准，按稳定接口 ID 更新列表。只显示 `physical` 或用户已打开 `show_virtual` 的项目，切换显示不改变运行状态。`state=open` 时显示“无需认证”，仅 `state=online` 代表已认证。速率和权重只作网卡信息展示，不汇总为实测带宽。

- `POST /api/links` 携带 `revision` 和修改字段。配置在服务端保存。202 表示等待原网卡注销，须等到 `pending=false` 再核对分配与修订号。
- `POST /api/links/command` 携带 `id` 及 `command`，支持连接、断开、重新认证、强制注销。可用条件和示例见 [本机 HTTP API 契约](04-WebAPI契约.md)。
- 账号使用 `GET /api/v2/config` 的投影。跟随默认账号用 `@default`，清空绑定用空串。实际认证名额由宿主管理。设置页修改账号、口令后调用 `POST /api/applyConfigs`，等待 `active_revision` 更新。
- 主题持久化在本地 `gui-settings.json`，无需更改网卡或重启服务。

## 安全退出保护
- `POST /api/shutdown` `{exit?: bool, cancel?: bool}`
  - `{exit: false}`（或 `{}`）：返回 `202`，依次关闭系统代理（恢复原注册表值）→ 关闭 TUN → 停止 mihomo → 注销所有网卡会话，结果汇总在 main_logout_ok 和 main_logout_error；不立即退出进程。
  - `{exit: true}`：若已完成清理则确认退出进程（约 200ms 后退出）；否则在清理完成后直接退出进程。
  - `{cancel: true}`：在未确认退出时复位关闭状态，恢复正常运行。
- `GET /api/shutdown/status` → `{state:"idle"|"running"|"done", ok, pid, exit_requested, system_proxy_closed, tun_closed, mihomo_stopped, main_logout_ok, secondary_logout_ok, main_logout_error, secondary_logout_error, message}`

## 热点共享

「代理 → 热点共享」提供自动共享和手动代理，互斥且默认均不启动。会话选项不新增 HTTP 接口，不改变电脑的代理或聚合开关。两种模式均不向热点开放后台 API。

「热点诊断」只读取当前热点接口、ICS 共享源和客户端线路状态，超时后提示检查权限，不进行外部连通测试。确认「开启 Windows 热点」后，若已识别到热点则保留现状，否则通过系统 Windows PowerShell 5.1 调用 WinRT。仅当系统允许且热点处于关闭状态时请求开启，沿用默认上网配置和已有热点设置。该操作独立于自动共享，退出程序不会关闭系统热点。「热点设置」仍打开 Windows 设置。

### 自动共享

- `GatewayOptions.Legacy=false` 默认使用「网卡直收」。设为 `true` 时使用「兼容模式」。两种引擎互斥，切换前先停止自动共享。网卡直收失败不自动切换到兼容模式。
- `GatewayOptions` 控制热点侧 `Aggregate`（默认开）、`UseProxy`（默认关）、`StrictUdp`（默认关）、`Node`（空字符串表示自动选择）和 `Global`（默认关）。开启后修改需点「应用」。按网卡的 `effective_weight` 分配新连接，未启用聚合时使用主网卡。电脑和热点共用 `pin_proxy` 偏好，但各自选择是否启用节点。
- `UseProxy=true` 时展示热点分流模式。`Global=false` 的规则模式读取 `cn_domain`、`cn_ip` 和 `cn_aggregate`。国内直连仅在 `Aggregate` 和 `cn_aggregate` 同时开启时走加权聚合组 `uplink`，否则绑定主网卡。其余流量交给 `selected`。`Global=true` 跳过国内分流，仍保留热点入口防护和 UDP 策略。热点不读取电脑的 `mode`、进程名单或 `rules.txt`。
- 热点规则模式沿用网易云音乐专属域名与通用国内域名的开关，不查询手机端进程。开启热点代理时，节点地址经 `pinned` 或 `uplink` 做加密解析，国内域名经其直连出口解析，其他普通域名经 `selected` 查询境外 DoH。热点全局模式跳过国内域名策略。关闭热点代理后使用 `uplink` 做国内加密解析。
- 经用户确认后，由同一可执行文件启动独立热点工作进程，使用仅当前用户可访问的随机命名管道，校验父子进程。专用内核的控制器绑定随机回环端口并使用随机密钥。专用配置位于受保护的临时目录，正常停止时清理。热点只复制已导入的节点，不导入订阅内的规则。切换节点、更新订阅或策略变化可能重建热点会话。
#### 网卡直收

- 「官方驱动」打开 [NT Kernel 下载页](https://www.ntkernel.com/windows-packet-filter/download/)。首次使用须由电脑管理员单独安装 Windows Packet Filter x64 驱动（`ndisrd`）。安装可能短暂中断网络。客户端不分发或安装驱动。
- 父进程识别 Windows 移动热点，向工作进程传入当前热点信息。通过热点接口 GUID 和 MAC 地址定位驱动中的接收接口。在地址转换前，来自该热点子网的 IPv4 TCP、UDP 数据交给独立内核的 gVisor 内存协议栈，回包由同一热点接口送回对应设备。普通 DNS（TCP 和 UDP 53 端口）进入热点解析器。ARP 和 DHCP 等仍由系统处理。IPv6 不在接管范围内，设备使用的 DoH 和 DoT 不按普通 DNS 处理。
- 热点配置关闭系统 TUN，不创建临时路由、不切换 ICS 共享源。驱动不可用或无法唯一识别热点接口时暂停。仅对接收到的流量执行热点策略。实际兼容性需在对应网卡、驱动和系统上验证。
- 运行状态区分等待设备、已收到流量和已回送数据。`GatewayStats.Ingress` 记录 TCP、UDP、DNS、回包、丢弃及设备数。回送数据只表示已向热点设备发送数据，不能证明每个应用都可访问互联网。

#### 兼容模式

- `ESNetauth-Hotspot` 默认使用 IPv4 `198.19.254.1/30`，和已配置地址冲突时从七个备用 /30 中选择可用网段，主进程在切换前核对工作进程返回的实际地址，与桌面 `ESNetauth-TUN` 分离。不开启自动路由。仅在存在更优外部出口时创建跃点数 9999、有效期 25 秒的临时默认路由。独立检查出口，依赖父进程轮询续期。路由变动时存在短暂的检测窗口。
- 该路径沿用 RC5 的启动、续期和后台巡检，检查两段 IPv4 选路。使用显式源地址调用 `GetBestRoute2` 时，若源地址正确但命中原电脑出口，且确认其为 `ESNetauth-TUN`（驱动、GUID 转换所得 LUID、索引和连接状态均一致），则单独传入热点接口 LUID、索引 0 和空源地址指针，重新查询**两个**目标。只有两个目标在同一轮同一方法下均返回本次专用源地址、接口和正确直连路径才通过。查询前后独立核对租约和桌面出口。此操作只查本机路由，不发送探测包。
- 启动阶段仅对已识别的桌面 TUN 冲突及 Windows 暂未就绪等暂态错误进行有界只读重查，最多 4 轮，间隔 200 毫秒。不会反复创建路由或提高其优先级。其他网卡、错误源地址、异常前缀、网关、租约或出口变化均中止。运行期不等待重试。出现持续冲突时拒绝切换共享源；若已切换，先尝试恢复原共享再关闭工作进程。
- 「热点诊断」在启用时显示当前专用地址、接口号、选路校验方式和启动重查次数（如有），暂停时保留失败阶段和原因。点「重试共享」需再次确认。存在未恢复记录时优先处理恢复。
- 仅在热点评估结果、ICS 私网、原公共网卡、专用接口及端口映射检查通过后切换。原连接标识写入 `%LOCALAPPDATA%\ESNetauthPro\hotspot-sharing.v1`。停止时先复核和恢复 ICS，再释放专用网卡。遇到外部变更保留恢复记录。上一进程的记录需要点击「恢复原共享源」处理。
- 支持进入专用网卡的 IPv4 TCP 和 UDP。节点不支持 UDP 时，兼容模式允许需代理的 UDP 流量直连，严格模式拒绝这部分流量。DNS、IPv6 和未经过专用网卡的流量不在此保证内。UDP 同源会话可能复用原策略。专用接口计数以切换前为基线，可包含系统流量，不能确认具体手机已使用该出口。

### 手动代理

仅绑定热点 IPv4 地址并接受同子网设备，首选 TCP 7898。支持 HTTP、HTTPS CONNECT、SOCKS5 TCP，不中继 UDP。上游固定为 `127.0.0.1:7899`。来源 `127.0.0.2` 跟随电脑策略，`127.0.0.3` 跳过节点，两者均先执行热点目标过滤。此模式只读 ICS，不能改变 Windows 正在共享 TUN 的流量。退出前释放监听和活动连接。

## 代理 / 聚合

### GET /api/proxy/status
`available`, `running`, `api_ready`, `pid`, `mode`("rule"|"global"|"direct"), `system_proxy`, `system_proxy_now`, `tun`, `elevated`(bool 管理员), `link_aggregation`, `network_proxy`, `pin_proxy`, `cn_domain`, `cn_ip`, `cn_aggregate`, `waiting_for_primary`, `enabled`, `main_nic`("ethernet"|"wifi"), `proxy_port`(7899), `api_port`(9099), `subscription_configured`, `subscription_host`, `updated_at`, `node_count`, `upload`, `download`, `total`, `expire`(unix 秒), `import_name`(空=订阅节点来源), `bypass_processes`(string[] 不走代理的进程列表), `last_error`

完整订阅地址不再回传，兼容字段 `subscription_url` 保留为空字符串。`mode`、`system_proxy` 和 `tun` 表示设置值，实际生效状态分别查看 `mode_now`、`system_proxy_now` 和 `tun_now`。内核未就绪时 `mode_now` 为空字符串。`rules_warning` 提供规则加载警告。

`stop_unconfirmed=true` 表示尚未确认内核停止，服务将继续检查。再次提交全关请求也会复核。若设置已应用但无法保存，接口返回 500 并给出当前运行状态，调用方应重新读取状态。

### POST /api/proxy/settings
`{link_aggregation?: bool, network_proxy?: bool, pin_proxy?: bool, cn_domain?: bool, cn_ip?: bool, cn_aggregate?: bool, mode?: "rule"|"global"|"direct", bypass_processes?: string[]}` （可任意组合）
- `windows_direct` 与 `windows_update_aggregate` 默认开启。仅作用于电脑规则模式，在特定自定义规则之后、国内直连之前执行。后者需电脑聚合和系统服务直连均已开启才生效。
- `cn_domain`、`cn_ip`、`cn_aggregate` 均为可选布尔值，旧配置缺失时默认为 `true`。UI 分别对应「国内网站直连」「国内 IP 直连」「国内直连参与链路聚合」。每次点击只提交变更的字段，轮询回填不会触发保存。失败时恢复开关并请求最新状态。两项识别开关可分别调整，聚合开关需配合电脑或热点各自的链路聚合开关使用。
- `pin_proxy` 为可选布尔值，默认关闭，持久化到 `proxy.json`。开启后，节点拨号、健康检查及节点测速只绑定主网卡，停用分网卡测速。`waiting_for_primary=true` 表示电脑节点等待主网卡，直连聚合可继续运行。订阅下载不受此选项控制。
- 电脑的链路聚合与网络代理独立，无 `proxy.json` 时**默认均关闭（`link_aggregation=false`、`network_proxy=false`）**，需要手动开启：全关→内核停；仅链路聚合时直连分配到参与聚合的线路，仅网络代理时使用单路节点。两者均开启时，节点可用聚合或固定在主网卡。
- `bypass_processes`（独立持久化于配置目录 `bypass_processes.txt`，UTF-8，一行一个进程名，允许空行与 `#` 注释行）：不走代理的进程名列表。代码中无硬编码默认名单，文件缺失时为空列表（仓库 `packaging/bypass_processes.txt` 提供网心云 PCDN 模板）；若 `bypass_processes.txt` 不存在而旧 `proxy.json` 含 `bypass_processes` 字段，启动时自动一次性迁移至 `bypass_processes.txt`，此后不再读写 `proxy.json` 中的该字段。校验：最多 64 项、每项最长 128 字符，自动去首尾空白/去空/大小写不敏感去重，禁止 `,`、`/`、`\`、控制字符、以 `#` 开头与纯通配项（如 `*`、`?*`），非法输入返回 `400`。
- 「编辑 rules.txt」打开与 `proxy.json` 同目录的 UTF-8 文本，支持 `TYPE,PAYLOAD,TARGET[,no-resolve|src]` 和 `MATCH,TARGET`，每行一条，允许空行与 `#` 注释行。保存后重新开关代理或刷新订阅生效。缺少规则文件时会尝试从 `rules.default.txt` 恢复。无论模板是否存在，规则模式仍保护本机和私网直连。语法、可用目标和优先级详见[本机 HTTP API 契约](04-WebAPI契约.md)。
- 电脑先执行热点目标过滤、手动代理出口和模式选择。在规则模式下，匹配顺序为门户和本地直连 → 自定义拒绝规则 → 进程直连名单 → 其他具体自定义规则 → Windows 系统服务与更新 → 网易云音乐专属规则 → 国内域名和 IP → 自定义 `MATCH` 或订阅规则 → 自动兜底。若自定义 `MATCH` 有效，就不再追加订阅规则。全局模式跳过电脑业务规则，仍保留热点入口防护。内核使用 `find-process-mode: strict`。权限不足或短连接识别失败时，继续匹配后续规则。
- 切换开关或在 `network_proxy=true` 运行态修改 `bypass_processes` 会重新生成配置并重启 mihomo，`api_ready` 短暂 false（约 1–2s），之后自动恢复。

### 网易云音乐与国内解析

「分流规则 → 国内网站直连」同时控制 `music.163.com`、`music.126.net` 及其子域名。电脑开启「网络代理」并使用规则模式时也会按 `cloudmusic.exe` 匹配，覆盖无域名的连接。关闭「国内网站直连」后，网易云音乐专属匹配随之关闭，仍可按「国内 IP 直连」等后续规则分流。

要让这些连接参与聚合，应同时启用电脑「链路聚合」和「国内直连参与链路聚合」。专属规则命中时可在连接列表看到聚合直连。手动添加到「不走代理的进程」的应用优先走普通 `DIRECT`，会跳过后续聚合分配。已有连接可能继续复用原出口，核对策略时应看新连接及其命中规则。

国内 DoH 自动切换备用服务，复用同一出口的有效结果，无需填写 DNS 地址。代理节点可用时，未命中域名策略的普通查询继续通过代理节点解析。电脑的应用进程匹配不会改写独立 DNS 查询。细节见 [本机 HTTP API 契约](04-WebAPI契约.md#内核-dns-策略)。

### GUI 内的规则库与统计

- `ProxyView.SetRuleDataStatus(domains, addresses, updated, busy)` 分别填充域名库、IP 库和更新日期。`RuleDataRequested(false)` 请求手动更新，`RuleDataRequested(true)` 请求恢复内置数据。操作期间禁用更新、恢复和国内分流开关。更换规则库后需重启软件，保留 `rules.txt` 与 `bypass_processes.txt`。
- `ProxyView.SetLoopStatus(blocked, lastUnix)` 汇总当天电脑与热点内核拦截的 TCP 入站、UDP 数据包次数和最近时间。由已加载模块的 `mihomo_loop_stats` 采样，按进程分别计算增量。热点工作进程变更时重置其基线。数据保存在本地 `route-traffic.json`，不写入端点。
- `ProxyView.SetRouteTraffic(direct, proxied)` 接收当天直连和代理字节总数，按两者之和计算直连占比。合计为 0 时占比显示为「—」。数据来自电脑和自动共享内核的 TCP、UDP 上下行累计值，独立于订阅的 `upload`、`download` 和热点接口计数。只在本地保存当天总量，统计不记录访问目标。退出或停止热点时最后一次采样可能略有偏差。
- 规则库操作和流量统计不新增 Web API。

### 其它 POST
`enabled` 必须是 JSON 布尔值。缺失、类型错误或无效请求体返回 400，原有开关保持不变。
- `/api/proxy/system_proxy` `{enabled: bool}`（需 api_ready；enabled=true 失败会 400）
- `/api/proxy/tun` `{enabled: bool}`（内核未就绪时启用返回 409，非管理员启用返回 400）
- `/api/proxy/subscribe` `{url}` → 提交下载任务，最多 4 MiB，验证成功后更新节点和地址
- `/api/proxy/refresh` `{}` → 根据已保存的地址提交下载任务
- `/api/proxy/import` `{name: "file.yaml", text: "<整个 Clash YAML 文本>"}` → 只取 `proxies:` 节点（改 proxy-nodes.yaml 并设 import_name）；无 proxies 返回 400
- `/api/proxy/select` `{group: "proxy-select", name: "<节点名>"}` → 切换当前节点
- `/api/proxy/delay` 接收 `{}`、`{"group":"main"}` 或 `{"group":"proxy-auto"}`。默认手测使用 `proxy-auto` 和实际的 `sub` 节点。任务完成后读取节点列表获取各项质量指标。

### 订阅与测速的异步结果

- `subscribe`、`refresh`、`delay` 受理时返回 202 和 `{"job_id":1}`。服务一次处理一个任务，忙时返回 409。下载等待上限为 30 秒。手测组时限 180 秒，宿主任务时限 190 秒，GUI 最多等待 200 秒。校验、落盘和内核重启另需时间。
- 轮询 `GET /api/proxy/job` 返回 `{"job_id":1,"pending":false,"error":"","result":{}}`。先核对编号，再检查 `pending`。服务只保留最近一次任务的结果，编号不同表示任务已过期。
- 完成后，`error` 为空表示成功。测速的 `result` 为节点名与请求延迟中位数（毫秒）的映射，0 表示未取得有效值，订阅任务的 `result` 为空对象。订阅成功后重新读取 `GET /api/proxy/status`。
- 发送 `POST /api/proxy/job` 和 `{"job_id":1}` 可以取消尚未提交结果的任务。成功返回 200 和 `{}`，任务不存在、已结束或编号不符时返回 409。退出时自动取消后台任务。取消后尚未结束的网络请求仍占用唯一的后台线程名额，此时提交后续任务返回 409。

### GET /api/proxy/nodes

「代理 → 节点选择」读取 `{main_nic, mihomo:{proxies:{…}}, providers:{providers:{…}}}`。

- `mihomo.proxies["proxy-select"]` 中，`all` 是可选项，`now` 为当前选择。选中 `proxy-auto` 时，实际节点见 `mihomo.proxies["proxy-auto"].now`。手动选择具体节点后，测速不会自动覆盖该选择。
- `mihomo.proxies["dual-direct"]` 按聚合权重为新连接选择出口。默认测速跟随节点拨号策略，开启「代理固定主网卡」时也遵守该设置。
- 列表使用 `providers.providers.sub.proxies[].esnQuality`。按节点名关联同一提供者的采样，忽略旧的分网卡历史值。`main_nic` 仅标识主网卡类型，不能用来推断本次测速经过哪一张物理网卡。
- 「请求延迟」展示预热后复用同一 HTTPS 连接的请求耗时中位数。另列首次访问耗时、抖动、成功率和本地采样时间。成功率按 3 次计划复用请求计算，不含预热。少于两次成功时显示失败原因或样本不足。约 15 分钟后样本过期，不继续显示旧数值。
- 手测和后台检测共用同一套指标。自动选优兼顾首次访问、延迟中位数、抖动和失败次数，并对当前节点保留 50 分容差。具体计分与返回值见[节点测速与自动选优](04-WebAPI契约.md#节点测速与自动选优)。

### GET /api/proxy/connections

「代理 → 实时连接」通过 `ApiClient.GetConnectionsAsync` 读取电脑内核的活跃连接。窗口处于前台且该页可见时，每 3 秒刷新一次，单次请求超时为 10 秒。已有请求未完成时跳过下一次轮询。切走页签、最小化或退出时停止轮询并取消在途请求。「暂停更新」仅暂停列表刷新，暂停期间可以手动刷新。

- 列表按连接开始时间倒序排列，每页 10 条。显示应用、协议、目标及端口、命中规则、出口和本连接累计上传、下载量。可按应用、域名、IP、协议、规则或出口搜索，并筛选直连、代理和未识别的连接。
- 「网易云音乐」和 `cloudmusic.exe` 均可搜索到对应进程。聚合直连计入直连。若代理节点自身通过聚合组拨号，该连接仍计入代理。未能确认的出口单独统计。
- 快照仅用于当前页面，不保存访问历史。电脑内核不可用时清空旧列表并提示检查代理或聚合。无活跃连接、搜索无结果和读取失败分别显示。字段及范围见[实时连接接口](04-WebAPI契约.md#get-apiproxyconnections)。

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
- 「设置 → 通用 → 本地 API 端口」保存首选值，冲突时自动选择空闲端口。GUI 根据实际宿主端口发送请求，按已生效修订和首选值确认保存结果。只改端口时提交 `set.web_port`，保留账号和会话。
- 隐藏到任务栏托盘：不停止进程内核心服务、不注销认证。
- 正常退出（X 选退出 / 托盘退出 / Windows 关机注销 / 外部触发 `POST /api/shutdown {"exit":true}`）：先通过 `POST /api/shutdown` 执行关闭保护（关系统代理 → 关 TUN → 停 mihomo → 注销所有网卡会话，结果汇总在 main_logout_ok 和 main_logout_error）；确认退出后发送 `POST /api/shutdown {"exit":true}`（内嵌模式不调用 `ExitProcess`，仅标记 `exit_requested` 并退出后台线程），GUI（含托盘隐藏态）在主动退出或轮询检测到 `exit_requested` 后调用 `esnetauth_host_stop_timeout()` 有界等待清理完成，最后执行 `Application.Shutdown()`。
- GUI 本地偏好（`close_behavior`、`start_minimized_to_tray`）保存于 `gui-settings.json`；开机自启动写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ESNetauth_Pro`（开启/关闭时自动清理旧 `ESNetauth_Pro_Gui` 键值；若旧键仍指向旧 GUI 路径则视为未启用）。
