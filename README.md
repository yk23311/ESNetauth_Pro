# ESNetauth_Pro

**湖南电信校园网 Windows 客户端** · v3.1.0-rc3 · Windows 10/11 x64 · MIT

每张网卡独立探测、认证和保持会话。多张以太网卡、Wi-Fi 网卡和无需认证的普通网络可以同时使用。内置 mihomo 支持按新连接加权分流、订阅节点、进程直连和 TUN。

> 校园网认证仅支持湖南省（`province: hunan`）。普通网络无需校园账号。

## 特性

- **多网卡管理**　从「概览」查看每张网卡的连接状态、IPv4 和生效权重。按网卡选择网络类型、认证账号、认证方式和是否参与聚合。网卡数量没有固定上限，实际并发能力取决于系统资源。
- **账号与认证**　可保存 1–64 条账号记录。每个校园账号同时最多使用一个 Windows 端和一个安卓端。各卡独立探测门户、取票、认证、心跳及注销，普通网络只探测连通性。
- **加权聚合**　自动参考网卡协商速率，或逐卡指定 1–100 的权重。掉线的出口移出分流列表，可用后重新加入。
- **网络代理**　支持订阅链接、导入 Clash 节点、节点切换与测速、规则分流。网络代理和链路聚合分别控制，默认均关闭。
- **国内直连**　规则模式默认按中国大陆域名和目标 IP 识别直连流量。开启聚合后，多张网卡按权重分配新连接。电脑和热点可独立切换分流模式。
- **Windows 热点共享**　自动共享让手机无需配置代理。热点可独立使用聚合和代理节点，支持 IPv4 TCP、UDP，保留手动代理。
- **系统代理与 TUN**　按需让应用使用代理。TUN 使用自动路由、fake-ip 和 DNS 劫持，需要管理员权限及系统支持的 Wintun 驱动。
- **分流与进程直连**　可编辑 `rules.txt` 和 `bypass_processes.txt`。后者默认包含网心云 PCDN 相关进程。随包提供 `*.default.txt` 恢复模板。
- **桌面与托盘**　侧栏底部可切换浅色、深色模式。支持最小化到托盘和通过 Windows 计划任务在登录时以最高权限自启。
- **安装与更新**　可选 Inno Setup 安装版或绿色版。内置更新程序会校验 SHA-256，安全关闭服务后替换程序文件并重启。
- **运行方式**　Avalonia 界面、C11 宿主 `ESNetauthProHost.dll` 和代理内核 `mihomo.dll` 在同一进程运行。启动时请求 UAC 提权，另有 `--headless` 命令行入口。

## 系统要求

| 项目 | 说明 |
| --- | --- |
| 系统 | Windows 10 / 11 x64 |
| 权限 | 每次启动会弹 UAC（`requireAdministrator`）；TUN、禁用系统代理、替换程序文件都需要管理员 |
| TUN | 本版代理内核已内嵌 x64 Wintun 组件，系统需允许加载驱动 |
| 运行库 | 自带 .NET 运行时（self-contained 单文件 exe），无需另装 |
| 其它 | 无需安装，绿色包解压即用 |

## 下载与校验

[GitHub 最新正式版](https://github.com/yk23311/ESNetauth_Pro/releases/latest) · [v3.1.0-rc3 测试版](https://github.com/yk23311/ESNetauth_Pro/releases/tag/v3.1.0-rc3) · 使用本地构建时，安装包、ZIP 和更新清单请取自同一输出目录。

当前分支源码为测试版 **3.1.0-rc3**。请使用同一构建中的 GUI、宿主 DLL 和 mihomo DLL。安装包和 ZIP 的实际 SHA-256 见各自随附的 `.sha256` 文件，ZIP 内的 `SHA256SUMS.txt` 列出各文件的校验值。旧版本的校验值不能用于新包。

## 安装

### 安装版（推荐）
1. 双击 `ESNetauth_Pro-Setup-3.1.0-rc3-win-x64.exe` → UAC 选「是」；
2. 按向导装到 `Program Files\ESNetauth_Pro`（开始菜单 + 桌面快捷方式）；
3. 安装完成 → 启动（还会弹一次 UAC）；
4. 卸载：Windows 设置 → 应用，或安装目录的 `unins000.exe`。

- 安装器带 `AppMutex`：**更新/重装前需先退出正在运行的 ESNetauth_Pro**，否则会提示程序正在运行；
- 覆盖安装时 `rules.txt` / `bypass_processes.txt` 只在不存在时才写入（不会覆盖用户自定义）；
- 安装到 Program Files 属全局安装，需要管理员。

### 绿色版
解压 `ESNetauth_Pro-v3.1.0-rc3-win-x64.zip` 到任意目录，运行 `ESNetauth_Pro.exe`（会弹 UAC）。

### 升级与迁移

升级需要停止当前会话和代理，可能短暂中断联网。请在允许中断时退出后使用新版 Setup 覆盖安装，或在「设置 → 关于 → 软件更新」中更新。计划回退时，请事先把运行目录中的配置安全备份到仅自己能访问的位置。

- 首次使用 v3 时，客户端根据旧版 `sessions.json`、`wifi.json` 和实际网卡建立 `links.jsonl`，尽量沿用原主网卡、认证方式和默认账号分配。请在「设置 → 网卡设置」中核对具体接口，尤其是有多张同类网卡的电脑。
- 原主、副会话沿用 `session.json` 和 `session-wifi.json`。已有票据须通过校验并匹配原网卡，新增线路按编号保存到 `session-link-N.json`。请保留旧文件，勿手动将票据复制给其他网卡。
- 从 2.3.0 之前的版本升级时，首次读取有效配置会将密码、订阅地址和控制密钥迁移至当前 Windows 用户的 DPAPI 保护字段。旧版无法直接读取这些字段。

### 首次使用

1. **管理账号和密码。** 打开「设置 → 账号与认证」，编辑已有账号或点「新增账号」。填写用户名、密码、认证门户主机和门户端口。省份选择「hunan（湖南）」，MSCG IP 可留空自动探测。编辑已有账号时，密码留空保留原密码，勾选「清除密码」才会清除。点「选用」可切换默认账号。
2. **允许校园认证。** 打开「启用认证」并点「保存并应用」。此开关默认关闭，关闭时所有网卡均停止校园认证。「自动认证与重连」默认开启，关闭后可在「概览」逐卡点「连接」。只使用普通网络时可跳过前两步。
3. **逐卡选择网络类型。** 打开「设置 → 网卡设置」，或在「概览 → 网络接口」点网卡右侧的「•••」。打开「启用此网卡」，按下表选择网络类型，最后点「保存网卡设置」。网卡设置与账号设置分别保存。
4. **选择主网卡。** 保存后重新打开该卡的「•••」，点「设为主网卡」。「概览」顶部的快捷操作优先作用于主网卡。仅开启网络代理时优先使用可用的主卡，主卡暂不可用时沿用旧版同类接口选择方式。其他启用的网卡仍独立工作。
5. **检查连接。** 「概览」的每一行都可单独操作。点击「连接」「探测」或「断开」只影响对应网卡。「•••」中提供「重新认证」和「强制注销」。切换已连接网卡的认证设置可能需要先注销原会话。

| 网络类型 | 适用情况与设置 |
| --- | --- |
| 自动识别 | 先检查能否直接联网。需要认证时，仅对与账号配置匹配的校园门户发起认证。可选择「跟随默认账号」、指定账号或「不分配账号」。 |
| 校园网认证 | 为这张网卡指定认证账号，选择「Windows 端」或「安卓端」。仍会校验门户。 |
| 普通网络 · 无需认证 | 例如家用宽带或手机热点。只检查连通性，不发送校园账号密码，不占用认证名额，也可以参与聚合。 |

**同一账号的并发限制按用户名判断。** 两张校园网卡共用一个账号时，一张选「Windows 端」，另一张选「安卓端」。重复保存同一用户名不会增加名额。若第三张网卡也需要校园认证，请换用其他账号，或先断开占用相同认证方式的网卡。注销尚未确认时，客户端会保留该名额及原票据。删除账号前，应先将引用它的网卡改用其他账号并确认旧会话已注销。

默认优先显示物理网卡。「设置 → 网卡设置 → 显示虚拟网卡」只改变列表显示，隐藏不会停用已配置线路。环回和客户端自身隧道不会加入。启动、托盘和关闭行为在「设置 → 通用」中配置。

### 链路聚合与代理

1. 在每张目标网卡的「•••」中打开「参与链路聚合」并保存。可以混用多张同类网卡、校园网和普通网络。
2. 在「设置 → 网卡设置 → 聚合权重」选择「自动分配」或「手动设置」。自动模式参考 Windows 报告的接收链路协商速率，已知速率中最快的权重为 100，其余按比例取整，最低为 1。速率未知时取 1，所有速率未知时均分。相对该卡参考速率不足 10% 的波动不会更新参考值。手动模式可在每张参与网卡的「•••」中填写 1–100 的整数。
3. 在「概览 → 快捷开关」或「代理 → 代理控制」打开「链路聚合」。可单独使用，无需订阅。只剩一张可用网卡时仍可转发，全部不可用时暂停代理并尝试恢复原系统代理。线路恢复后重新加入。
4. 如需使用代理节点，在「代理 → 订阅管理」填写订阅地址后点「保存并更新」，或用「导入 Clash 配置」仅导入节点。打开「网络代理」后，在「节点选择」中选节点或点「全部测速」。网络代理和链路聚合可以同时开启。
5. 让需要分流的应用使用本机代理。内核就绪后可在「代理 → 代理控制」开启「系统代理」，将 Windows 代理指向 `127.0.0.1:7899`。仅遵循系统代理的应用受影响。需要接管其他程序流量时可按需开启「TUN 模式」，需要管理员权限及系统支持的 Wintun 驱动，可能改变系统路由。通常选择一种即可。

**权重控制新建出站连接的分配比例。** 例如两张卡的权重分别为 30 和 10，每轮四个连接分配约为三个和一个。单条 TCP 连接只使用一个出口，已有连接不会迁移。掉线时应用可能需要重连。实际速度与互联网带宽、远端限速、连接复用和每条连接传输的数据量有关，不能保证达到各卡标称速率之和。只有进入代理内核且命中聚合路径的流量才会分配到多张网卡。

### 国内网站与 IP 直连

1. 在「代理 → 代理控制」把分流模式设为「规则」。如需多网卡分流，开启「链路聚合」，确保至少两张参与聚合的网卡在线。
2. 在「代理 → 分流规则」核对下表中的三个开关。初次使用和从旧版本升级时，缺失的设置默认开启。修改会自动保存，运行中的连接可能短暂中断。
3. 查看「分流统计」。今日直连和今日代理分别累计电脑与热点内核实际转发的 TCP、UDP 上下行字节，直连占比为直连流量除以两者之和。未经过内核的流量不计入。统计只在本机保存当天总量，不保存访问记录。退出软件或停止热点时，最后一次采样可能略有偏差。

| 开关 | 在规则模式下的作用 |
| --- | --- |
| 国内网站直连 | 匹配域名库中的中国大陆网站以及 `.cn`、`.中国`、`.公司`、`.网络` 后缀。 |
| 国内 IP 直连 | 直接访问 IP 或域名未命中时，按目标 IP 所属地区判断。域名可能需要先解析。 |
| 国内直连参与链路聚合 | 同时开启对应出口的链路聚合后，按权重分配国内直连的新连接。关闭此项后，电脑按系统路由直连，自动共享的热点经主网卡直连。 |

未命中上述规则的电脑流量继续匹配自定义兜底或订阅规则。全局模式跳过国内直连。要让特定网站始终走节点，可在 `rules.txt` 中添加具体的域名规则，例如 `DOMAIN-SUFFIX,example.com,proxy-select`。

**规则库**　桌面程序内置 `GeoSite.dat` 和 `geoip.metadb`，首次启动自动释放，无需先下载。在「国内规则库」查看状态和更新日期。点「手动更新」从 [MetaCubeX/meta-rules-dat](https://github.com/MetaCubeX/meta-rules-dat/releases/tag/latest) 获取两份数据并校验 SHA-256。点「恢复默认」可换回内置版本，保留自定义规则和进程名单。两种操作均需完全退出并重新启动软件才生效。

### Windows 与 TUN

在「代理 → 分流规则」中，**Windows 系统服务直连** 和 **Windows 更新参与链路聚合** 默认开启。电脑规则模式将识别到的联网探测、校时和 Teredo 通信交给单一出口，局域网发现走本地。系统更新下载可在开启电脑聚合时按权重分配新连接。关闭更新聚合可让下载使用单一出口。关闭系统服务直连后，两类流量都回到常规分流。全局模式和热点独立策略不受这两个开关影响。具体自定义规则仍优先。

防回环随 TUN 工作。电脑和热点内核分别核对本进程拨出的套接字，拦截重新进入该 TUN 的匹配流量，同时保留正常节点拨号和其他应用的连接。页面合计今日拦截次数和最近时间，按 TCP 入站和 UDP 数据包计数。仅支持内核原生拨号器可识别的连接，未覆盖所有第三方网络库。

### 代理为什么可能占两个设备名额

如果节点连接和健康检查轮流经 Wi-Fi、以太网拨出，服务商可能看到同一订阅使用两个公网 IP。按网卡测速也可能产生第二个来源。这与校园账号的 Windows 端和安卓端名额无关。部分服务商会保留近期 IP，或按客户端和会话计数。

在「代理 → 代理控制」开启 **代理固定主网卡**，使电脑和自动共享的节点拨号、节点探测使用同一主网卡，停用按网卡分别测速。固定后代理流量受这张卡的带宽限制，直连仍能聚合。主网卡不可用时，电脑节点暂停，使用节点的自动共享会停止。请等待主卡恢复后重新开启自动共享。此选项不能保证服务商只计一个设备，也不固定订阅下载等系统请求。

### 让手机或平板使用电脑热点

1. 在「代理 → 热点共享」点「热点诊断」查看热点地址、当前 Windows 共享源和在线线路。**Windows 已开启热点时，直接进行第 2 步。** 未开启时可点「开启 Windows 热点」并确认，沿用默认网络与现有设置。也可点「热点设置」在系统里选择共享来源、名称、密码和频段。手机原先配置过手动代理时，先将该 Wi-Fi 的代理设为「无」。
2. 选择 **自动共享**。默认开启「热点链路聚合」，按参与聚合的在线网卡权重分配新连接。关闭聚合后走主网卡。手机无需安装应用。
3. 「热点网络代理」默认关闭。打开后可自动选点或指定已导入的节点。默认「规则模式」沿用「分流规则」中的三个国内直连开关，未命中时走热点节点。「全局模式」跳过国内直连。两种模式都保留热点入口防护，不套用电脑的进程名单、自定义规则或订阅规则。热点的模式、聚合和节点可独立于电脑选择。
4. 打开「自动共享」并确认切换。手机连上 Wi-Fi 后即可尝试上网。运行中修改选项需点「应用」，可能造成热点重连。开关仅本次运行有效。

| 热点出口 | IPv4 TCP 和 UDP |
|---|---|
| 关闭热点网络代理 | 聚合直连，关闭热点聚合时从主网卡直连 |
| 开启代理，兼容优先 | 节点声明不支持 UDP 时，待代理的 UDP 流量可改走直连出口 |
| 开启代理，严格代理 | 节点声明不支持 UDP 时拒绝待代理的 UDP 流量，部分游戏或通话可能不可用 |

节点声明支持 UDP 但实际不可用时，不会因超时而改走直连。策略针对进入专用 TUN 的业务流量，不能保证系统 DNS、IPv6 或未经过该接口的流量使用代理。UDP 可能复用同一源端口的会话，目标过滤不能替代网络隔离。仅允许可信设备接入。

**Windows 热点已开但自动共享暂停**　先看提示中的失败阶段。专用网卡默认用 `198.19.254.1/30`，与现有网卡冲突时自动选择未占用的备用网段。路由校验允许 Windows 返回链路上的目标地址，仍独立检查路由归属、源地址和电脑出口。可点「重试共享」再次确认。若出现「恢复原共享源」，请先处理恢复。

**共享与恢复**　专用网卡 `ESNetauth-Hotspot` 与电脑的 `ESNetauth-TUN` 分开运行。确认后程序会添加低优先级、短期有效的 IPv4 路由，尝试把 Windows Internet 连接共享（ICS）的来源切换到专用网卡。需要管理员权限、可识别的移动热点和可恢复的共享来源。网段冲突、已有端口映射或无法确认电脑仍有更优出口时会拒绝接管。停止时尝试恢复原共享源，异常退出后如有提示，请核对原网卡和热点并点击「恢复原共享源」。第三方已更改共享设置时不会强制覆盖。

**兼容性**　不同 Windows 版本、驱动和 VPN 对 ICS 的支持不同。专用网卡的流量统计可能包括系统流量，无法证明手机已使用聚合。若手机无流量、无法解析域名或电脑出口异常，请停止自动共享并检查 Windows 热点。切换或上行突变时可能短暂影响连接。

**手动代理**　与自动共享互斥。电脑先启用链路聚合或网络代理，开启「向热点设备共享」。手机手动填写页面显示的代理地址及端口（首选 TCP 7898，占用时自动更换）。可跟随电脑分流模式，或关闭「热点使用网络代理」只用聚合或主出口。仅处理使用代理的 TCP 应用，支持 HTTPS 隧道。此模式不切换 ICS，Windows 已共享的 TUN 流量仍由系统转发。停止后请清除手机的手动代理。客户端不主动添加防火墙规则，无需对热点开放管理端口。

## 配置文件与规则

桌面版默认在程序目录读写文件。账号、密码和网卡设置请通过「设置」管理。自定义分流和直连进程使用纯文本文件。

| 文件 | 说明 |
| --- | --- |
| `config.json` | 账号、默认账号、当前用户 DPAPI 保护的密码、认证开关及服务设置 |
| `links.jsonl` | 按稳定网卡标识保存主网卡、网络类型、账号引用、认证方式、聚合和权重等 |
| `sessions.json` / `wifi.json` | 旧版主副会话分配与副会话设置，供迁移和兼容使用 |
| `session.json` / `session-wifi.json` / `session-link-N.json` | 每张网卡独立的会话票据，N 为本地编号 |
| `proxy.json` | 代理设置、受保护的订阅地址及控制密钥、节点统计和系统代理恢复信息 |
| `GeoSite.dat` / `geoip.metadb` | 国内域名库和 IP 库，可在「代理 → 分流规则」中更新或恢复 |
| `rule-data.active.json` / `rule-data.pending` | 当前规则库的日期和校验值，以及下次启动时应用的数据包 |
| `route-traffic.json` | 本地日期和当天直连、代理流量总量 |
| `rules.txt` | 自定义分流规则，mihomo 语法，一行一条 |
| `bypass_processes.txt` | 不走代理的进程，一行一个，可用 `*` 和 `?` 通配 |
| `rules.default.txt` / `bypass_processes.default.txt` | 缺失时自动恢复用的模板 |
| `gui-settings.json` | 深浅色外观、更新源、托盘及关闭行为等 |
| `proxy-nodes.yaml` / `proxy-subscription.yaml` / `proxy-mihomo.yaml` | 节点、订阅缓存与生成的内核配置，请勿手改 |
| `proxy-links.yaml` | 由当前可用网卡及权重生成的私有聚合出口列表，自动更新 |
| `netauth.log` / `proxy-mihomo.log` / `update-trace.log` | 认证、代理内核及更新日志 |

> 请勿分享或提交运行目录中的配置、会话票据、订阅链接、运行时 YAML 和日志。

### `rules.txt` —— 自定义分流规则

放在配置目录，mihomo 规则语法：一行一条，`#` 开头为注释，空行忽略。

```text
# 例子：
DOMAIN-SUFFIX,example.com,proxy-select
DOMAIN-KEYWORD,ads,REJECT
IP-CIDR,10.0.0.0/8,DIRECT,no-resolve
PROCESS-NAME,somegame.exe,dual-direct
```

- **电脑规则模式的匹配顺序**。内置热点入口防护、手动代理出口和模式选择先执行，之后依次匹配以下规则。
  1. 认证门户、本机、私网和保留网段直连。
  2. `rules.txt` 中具体的 `REJECT` 和 `REJECT-DROP` 拒绝规则。
  3. `bypass_processes.txt` 的进程直连名单，仅在「网络代理」开启时生效。
  4. `rules.txt` 中其余具体规则，按文件顺序匹配。
  5. Windows 系统服务直连和更新下载分流。
  6. 国内域名和后缀、国内 IP，按开关选择是否直连和参与聚合。
  7. 自定义 `MATCH`。若没有自定义 `MATCH`，再匹配订阅规则。订阅中的 `DIRECT` 随聚合开关使用 `dual-direct` 或 `DIRECT`，保留拒绝和 `PASS`，其他目标改为 `proxy-select`。
  8. 若尚无 `MATCH`，自动追加兜底规则。开启网络代理时使用所选节点，仅开聚合时使用 `dual-direct`。
- **可用目标（TARGET）**：`DIRECT`、`REJECT`、`REJECT-DROP`、`PASS`、`proxy-select`（当前节点）、`proxy-auto`、`dual-direct`（链路聚合）、`eth-direct`、`wifi-direct`
- 写法：`TYPE,PAYLOAD,TARGET[,no-resolve]`；支持 `AND`/`OR`/`NOT` 括号复合规则；`MATCH,TARGET` 兜底规则。
- 无效行或当前模式未定义的目标会跳过并记录警告。聚合开启时，`dual-direct` 仍是多卡聚合组名。`eth-direct` 和 `wifi-direct` 只在各自类型的可用线路中选择，指定类型全部掉线时会拒绝该连接。
- 若 `rules.txt` 缺失，程序会尝试从 `rules.default.txt` 恢复。即使模板也缺失，规则模式仍保留本机、私网和 `100.64.0.0/10` 等网段的直连保护。
- 在「代理 → 分流规则」点「编辑 rules.txt」。保存文件后，重新开关网络代理或链路聚合使主配置重新生成。使用订阅并已开启网络代理时，也可以刷新订阅。

### `bypass_processes.txt` —— 不走代理的进程

- 一行一个进程名，可 `#` 注释，支持 `*` / `?` 通配（如 `plugin_*.exe`）；
- 这些进程的流量 → `DIRECT`（不走节点）——在 TUN 下也直连；
- 默认模板 = 网心云 PCDN 进程：`OneThingPcLite.exe`、`guluplugin.exe`、`copy-guluplugin.exe`、`plugin_activate/controller/datacollect/proxy/storage/tunnel.exe`、`natclient.exe`、`supervisord.exe`、`plugin_*.exe`；
- 只在「网络代理」开启时生成规则；`network_proxy=false` 时全部直连，无需名单；
- 也可在「代理 → 分流规则 → 不走代理的进程（直连）」中编辑，点「保存」写回 `bypass_processes.txt`。
- 进程名识别依赖管理员权限（TUN/管理员已满足）；规则仅 `rule` 分流模式生效（`global` 模式跳过进程和自定义规则，仍保留热点防护）。

## 本地 API 端口

在「设置 → 通用 → 本地 API 端口」输入 1–65535 的首选端口，点击「保存并应用」。点击「默认 8888」可填回默认值。单独修改端口无需重新认证。代理内核另用 7899 和 9099，建议避开这两个端口。

启动或应用配置时，若首选端口被占用或被 Windows 保留，程序自动使用系统分配的空闲回环端口。设置页的「当前地址」和主窗口顶部显示实际监听地址。程序保留首选值，重新启动或再次「保存并应用」时重试原端口。仍被占用时继续用当前备用端口。

## 内置更新程序

在「设置 → 关于 → 软件更新」选择通道。首次默认选择**正式版**。选择后点「检查更新」即可查询当前通道，点「保存更新源」记住所选通道及两路地址。仅手动检查时访问更新源。

| 通道 | GitHub 默认清单 | 接收的版本 |
| --- | --- | --- |
| 正式版 | [最新正式版](https://github.com/yk23311/ESNetauth_Pro/releases/latest/download/update.json) | 正式发布的版本 |
| 测试版 | [最新预发布版](https://raw.githubusercontent.com/yk23311/ESNetauth_Pro/beta/updates/beta.json) | 仅预发布版本，例如 `3.1.0-rc3` |

从旧版本升级会保留原有地址作为正式版源。「恢复默认」仅重置当前通道，保存后生效。切换通道需重新检查更新，不会自动安装或降级。测试版暂未发布时不会转查正式版。版本顺序为 `3.1.0-rc1` → `3.1.0-rc2` → `3.1.0-rc3` → `3.1.0`。RC1 和 RC2 用户可在测试版通道检查 RC3，正式版发布后可切回正式版。

旧版客户端如需接收测试版，可手动填写以下清单地址并保存。如果已使用本地 `3.1.0` 构建，更新器不会降级到 RC。

```text
https://raw.githubusercontent.com/yk23311/ESNetauth_Pro/beta/updates/beta.json
```

**离线更新**请把本地构建的 `update.json` 或 GitHub 发布页的 `update-local.json` 与对应版本的绿色 ZIP 放在同一目录，保留原文件名。点「从本地更新包…」并选择该清单。GitHub 发布页的 `update.json` 使用在线下载地址。

确认版本后点「立即更新」。检查和下载阶段可以取消。应用更新会暂停认证和代理，请在允许短暂断网时操作。

### 更新清单 `update.json`
```json
{
  "version": "3.1.0-rc3",
  "url": "ESNetauth_Pro-v3.1.0-rc3-win-x64.zip",
  "sha256": "<zip 的 sha256>",
  "notes": "更新说明",
  "date": "2026-12-30"
}
```
- `url` 可相对 `update.json` 同目录，也可是绝对 HTTPS URL；
- **远程必须是 HTTPS**（仅 `127.0.0.1` / `localhost` / `::1` 回环允许 HTTP，方便本地测试/自建内网源）；HTTPS→HTTP 降级重定向会被拒绝；
- `sha256` 必须是 zip 的 64 位十六进制 SHA-256；
- 本地清单不支持 UNC 共享路径（`\\host\share`）。

### 更新流程
1. 下载 zip 到**管理员独占 ACL** 的临时目录 `.esn-update-<guid>`（在安装目录内）；
2. 校验 SHA-256 → 解压（防路径穿越 / 大小上限）→ 校验必需文件；
3. 停止 host/代理/注销 → **只替换白名单程序文件**：`ESNetauth_Pro.exe`、`ESNetauthProHost.dll`、`mihomo.dll`、`geoip.metadb`、`rules.default.txt`、`bypass_processes.default.txt`、`使用说明.txt`、`SHA256SUMS.txt`、`LICENSE`、`THIRD-PARTY-NOTICES.txt`。
4. 更新程序保留 `config.json`、`links.jsonl`、`proxy.json`、`gui-settings.json`、`wifi.json`、`session*`、`rules.txt`、`bypass_processes.txt`、`proxy-*.yaml` 和 `*.log`，包括每卡票据与聚合出口文件。
5. 改名旧文件 → 拷新文件（旧文件成 `*.old-upd-*` 备份，失败自动回滚）；
6. 拉起 helper 等待旧进程退出 → 启动新 exe → **自动重启**（继承管理员令牌，不重复弹 UAC）；
7. 新版界面与宿主就绪后才清理本次备份。启动未确认时保留备份并写入日志。**更新需要停止网络服务，会短暂影响联网**，请在允许中断时更新。

**注意**：更新包只做 SHA-256 校验，**没有代码签名**（请只信任你配置的 HTTPS 更新源）。
更新出错可看安装目录的 `update-trace.log`；若自动重启失败会弹窗提示手动重启。

## 无界面命令行（--headless）

> 因 exe 带 `requireAdministrator` 清单，**命令行模式也需要在管理员终端中运行**。

```text
ESNetauth_Pro.exe --headless --help
ESNetauth_Pro.exe --headless --check-config <config.json>
ESNetauth_Pro.exe --headless once [<config.json>]
ESNetauth_Pro.exe --headless run   [<config.json>]
```
- `once` / `run` 可加 `--probe-url <http-url>` 指定探测入口；
- 默认探测 `http://connect.rom.miui.com/generate_204`，主请求失败且预算有剩余时尝试 IP 直连探测（223.5.5.5 / 1.1.1.1 / 119.29.29.29）；
- `once` 和 `run` 共用配置中的连接与操作超时，默认分别为 7 秒和 10 秒。主探测和回退共享时间预算。
- 日志写到 `log_dir` 下的 `netauth.log`（默认程序目录）。

## 开发与构建（Windows）

需要：CMake 3.20+、MinGW-w64 GCC 14.2、Ninja、.NET 10 SDK；构建 `mihomo.dll` 另需 Go 1.26.12 与 mihomo v1.19.35 源码（见 [docs/21-mihomo-DLL.md](docs/21-mihomo-DLL.md)）。

```powershell
# 产品构建（不含测试）
cmake -S . -B build -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build build
# 需要代理内核时，从外部 mihomo v1.19.35 源码构建 build/mihomo.dll：
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build_mihomo_dll.ps1 -MihomoSrc <mihomo 源码目录>
# 按 packaging/rule-data.json 获取并校验 GUI 内置的两份规则库
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\prepare_rule_data.ps1
dotnet build gui/ESNetauthPro.Gui/ESNetauthPro.Gui.csproj -c Release

# 测试构建（独立目录）
cmake -S . -B build-tests -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_TESTING=ON
cmake --build build-tests
ctest --test-dir build-tests --output-on-failure --timeout 30
```

- C11、`-Wall -Wextra -Werror`；宿主 DLL / mihomo.dll / 测试 exe 不依赖 MinGW 运行时 DLL；
- 仅做离线模拟时运行 `ctest --test-dir build-tests -E "single_exe|mihomo_dll" --output-on-failure`。`proxy.offline` 使用假注册表、假内核和模拟 HTTP，不修改系统代理。
- `single_exe.headless_cli` 需要管理员权限。`mihomo_dll.*` 会加载真实内核，默认不请求 TUN。仅当显式指定环境变量 `NA_EXPLICIT_TUN_TEST` 时才在非提权环境尝试 TUN 错误处理。
- CMake 测试与安装使用同一 `NA_MIHOMO_DLL_PATH`。自定义路径打包时将相同文件传给 `-MihomoDllPath`。

### 发布打包（安装包 + 绿色包）

需要 Inno Setup 6 的 `ISCC.exe`、由本仓库脚本生成的 `build/mihomo.dll` 与同目录 `mihomo.dll.build.json`。构建脚本要求干净的上游 `v1.19.35` 源码，提交 `af0c8cd6fe314e01cad8bb6bfbe3df717262a1a0`。打包会核对上游版本、提交、包装源码和 DLL 的 SHA-256。`-StagingDir` 只作父目录，每次打包均使用独立子目录。

`tools/prepare_rule_data.ps1` 按 `packaging/rule-data.json` 准备 `build/GeoSite.dat` 和 `build/geoip.metadb`，发布时内嵌到 EXE。可传 `-SourceDirectory` 从本地目录读取这两份文件，仍需匹配清单中的校验值。为兼容旧版更新器的文件白名单，ZIP 同时保留独立的 `geoip.metadb`。打包时仍可通过 `-GeoIpPath` 指定 IP 库，若与清单不同，必须用 `-GeoIpSha256` 提供可信摘要。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\build_installer.ps1
```

发布到 GitHub Releases 时追加 `-GitHubRelease`，随 ZIP 上传带固定版本下载地址的 `update.json` 和保留相对路径的 `update-local.json`。常规构建只生成使用相对路径的 `update.json`。测试版在 GitHub 标为预发布，核对已上传的版本化 ZIP 后，将在线 `update.json` 同步至 `beta` 分支的 `updates/beta.json`。

自动完成：单文件 self-contained 发布（`PublishSingleFile`）→ UAC 清单校验 → 组装 staging → 生成 `ESNetauth_Pro-v3.1.0-rc3-win-x64.zip` / `update.json` → 用 Inno Setup 编译安装包。

### 目录结构

```text
src/core/       纯可移植核心（协议、加密、配置、会话、引擎）
src/port/win32/ Windows 平台适配
src/apps/       应用壳（host DLL / websrv 本地 API / console CLI）
src/mihomo_dll/ mihomo.dll 的 Go c-shared 包装与 C ABI 头
gui/            Avalonia/C# 桌面 GUI（app.manifest + 内置更新程序）
installer/      Inno Setup 脚本与 build_installer.ps1
packaging/      随包模板：rules.txt、bypass_processes.txt、使用说明.txt
tests/          C 测试 + tests/UpdaterTests (C# 更新程序单测)
tools/         辅助脚本（mihomo 构建、向量生成、网络诊断）
android/       安卓端源码（暂停开发）
docs/          对外技术文档（见下）
```

### 文档

- [本机 HTTP API 契约](docs/04-WebAPI契约.md)
- [GUI API](docs/12-GUI-API.md)
- [链路聚合 / 网络代理独立开关（早期双网卡设计）](docs/10-链路聚合与网络代理独立开关.md)
- [mihomo 进程内 DLL 集成说明](docs/21-mihomo-DLL.md)
- [安装包与更新程序](docs/24-安装包与更新程序.md)

## 安全与隐私

| 功能 | 发起请求的条件与目标 |
|---|---|
| 校园网认证 | 连接、心跳、状态检查及注销访问所选门户。静态通道认证前还会向 `218.77.121.110:9000` 发送 UDP 注册，动态通道跳过该步骤。门户支持 IPv4 或可解析到 IPv4 的域名。 |
| 连通性探测 | 默认访问 `http://connect.rom.miui.com/generate_204`。失败且有剩余时间时按顺序尝试 `223.5.5.5`、`1.1.1.1`、`119.29.29.29` 的 HTTP 根路径。回环测试不会访问这些回退地址。 |
| 代理与聚合 | 订阅操作请求用户填写的地址，代理流量使用所选节点。节点健康检查与手动测速分别使用 HTTPS 和 HTTP 访问 `www.gstatic.com/generate_204`。聚合复用每张网卡的可用状态，自动权重读取本机链路速率。 |
| 内核 DNS | 电脑用 `223.5.5.5` 和 `119.29.29.29` 引导解析。节点、直连和命中的国内域名使用 `dns.alidns.com`、`doh.pub` 的 DoH。热点的节点和直连解析使用前述两个国内 DNS 地址。使用代理时，其他域名可经所选节点向 `1.1.1.1` 和 `8.8.8.8` 发起 DoH 请求。 |
| 国内规则库 | 仅在手动更新时访问 GitHub 上的 MetaCubeX/meta-rules-dat 发布信息和数据文件，核对发布信息中的 SHA-256。恢复默认使用本地内置数据。 |
| 热点共享 | 自动共享经确认后创建专用 TUN 和临时路由，切换并记录 ICS 来源。手动代理仅绑定热点 IPv4 并接收同子网的 TCP 代理请求。两种模式均不向局域网开放本地 API。 |
| 软件更新 | 手动检查时读取所选更新清单，下载时访问该清单指定的包地址。 |

Windows 首次读取有效旧配置时会将账号密码、订阅 URL 和控制密钥迁移到当前用户的 DPAPI 保护字段。请使用同一 Windows 用户运行，并选择支持私有访问权限的文件系统。迁移后的凭据无法直接供旧版或其他 Windows 用户使用。账号名、会话票据、订阅缓存、生成的 YAML 和日志仍可能含敏感内容，请勿分享运行目录。

本机 API 只监听回环地址，校验 `Host`、`Origin` 和每次启动生成的 `X-ESNetauth-Token`。GUI 从本进程宿主获取实际端口与凭据。

- 只对与本卡账号配置的门户主机及端口一致的认证跳转发起登录。重定向中若带有用户 IPv4 地址，还会确认它与当前网卡地址一致。
- 关闭「启用认证」会停止所有网卡的校园认证。已启用的普通网络仍可独立检查连通性。

## 常见问题

- **为什么每次启动都弹 UAC？** exe 内嵌 `requireAdministrator`（TUN/系统代理/替换程序文件都需要管理员）。
- **显示“无需认证”但能上网？** 该卡探测到可以直接联网，无需再次提交校园账号。检查当前网卡的网络类型即可。
- **显示“认证账号冲突”？** 请检查是否有其他网卡占用了相同用户名的同一端。可以改用另一端或另一账号，也可先断开占用的线路。若仍提示原会话未确认注销，请接回原网卡重试注销并检查「日志」。
- **已开启聚合但应用仍只走一张卡？** 检查至少两张卡显示有效聚合权重、应用已使用代理且当前分流规则命中聚合组。单连接下载通常只使用一个出口。
- **TUN 打不开？** 请确认管理员权限和系统驱动策略。本版内核已内嵌 Wintun 组件。
- **更新后没有自动重启？** 请查看安装目录的 `update-trace.log`，确认旧进程已退出，再按提示手动启动。保留启动尚未确认的更新备份。
- **为什么 `single_exe.headless_cli` 显示 Skipped？** 非管理员终端无法启动要求 UAC 的 exe，属预期（SKIP 77）。
- **`*.old-upd-*` 是什么？** 更新时保留的旧文件。若新版启动未确认，请保留备份，查阅更新日志后再决定是否恢复。

## License

[MIT](LICENSE) © 2026 yk23311。第三方组件见 [组件声明](THIRD-PARTY-NOTICES.txt)。
