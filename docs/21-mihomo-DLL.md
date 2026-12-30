# mihomo 进程内 DLL 集成说明（v1.19.35）

## 目标与架构变化

此前 `ESNetauth_Pro.exe` 已把 Avalonia GUI 与 C11 本地后端合并为单进程（`ESNetauth_Pro.exe` + 进程内 `ESNetauthProHost.dll`），但代理内核仍通过 `CreateProcessW` 启动外部 `mihomo.exe` 子进程。

本改动将 mihomo Meta `v1.19.35`（`with_gvisor`）编译为 Go `-buildmode=c-shared` 动态库 `mihomo.dll`，由 C 后端 `src/apps/websrv/proxy.c` 通过 `GetFullPathNameW` + `LoadLibraryExW(LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32)` + `GetProcAddress` 在进程内加载并管理生命周期，彻底消除 `mihomo.exe` 子进程，普通桌面模式仅需一个客户端进程。自动热点共享会额外启动一个隔离的客户端工作进程，使用独立配置和规则库副本。默认的「网卡直收」使用内存协议栈，只有「兼容模式」会使用第二个系统 TUN。

## 仓库文件

| 文件 | 作用 |
| --- | --- |
| `src/mihomo_dll/mihomo_dll.go` | Go cgo 包装源码（导出 C ABI、日志重定向、完整停机与重启支持） |
| `src/mihomo_dll/mihomo_dll.h` | C 侧 ABI 函数指针定义头文件 |
| `src/mihomo_dll/gateway.go`、`src/mihomo_dll/gateway_test.go` | 热点内存网关及 TCP、UDP、DNS 双向模拟测试 |
| `src/mihomo_dll/stats/route.go` | 按出口累计直连与代理流量 |
| `src/mihomo_dll/loop/guard.go` | 内核出口套接字登记、Windows 接口绑定判断、TUN 防回环和命中统计 |
| `src/mihomo_dll/stats/view.go` | 限定只读连接快照中可展示的进程、目标和分流路径 |
| `src/mihomo_dll/quality/quality.go`、`tools/overlay_quality.ps1` | 节点采样、评分、并发控制、自动选择和固定版本的 Go 构建覆盖 |
| `src/mihomo_dll/domestic/resolver.go`、`tools/overlay_dns.ps1` | 国内 DoH 地址引导、故障切换、并发请求合并和按出口缓存 |
| `tools/build_mihomo_dll.ps1` | 可复现构建脚本，将产物输出至 `build/mihomo.dll` |
| `src/apps/websrv/proxy.c` | 移除 `CreateProcessW`/`TerminateProcess`，改为按需加载并调用 `mihomo.dll` |
| `tests/test_mihomo_dll.c` | 独立 CTest 验证程序（使用临时空闲端口，不触碰 7899/9099/8888） |

## 导出符号（C ABI）

所有字符串参数与返回值均为 UTF-8 编码：

| 符号 | 签名 | 说明 |
| --- | --- | --- |
| `mihomo_gateway_open` | `int mihomo_gateway_open(int mtu)` | 在独立热点内核就绪后创建一个内存协议栈，成功返回 0，重复打开或初始化失败返回 -1 |
| `mihomo_gateway_input` | `int mihomo_gateway_input(void* data, int length)` | 每次传入一个无以太网头的 IPv4 包，接收返回 0，失败返回 -1 |
| `mihomo_gateway_output` | `int mihomo_gateway_output(void* data, int capacity)` | 调用方提供 65535 字节缓冲区，返回一个 IPv4 回包的字节数。等待 75 毫秒没有回包时返回 0，关闭或失败返回 -1 |
| `mihomo_gateway_close` | `void mihomo_gateway_close(void)` | 取消等待读取的调用并释放内存协议栈，允许重复调用 |
| `mihomo_route_totals` | `void mihomo_route_totals(long long* direct, long long* proxied)` | 返回当前进程直连和代理的上下行累计字节，桌面和热点各自读数。统计不包含内部拨号和健康检查 |
| `mihomo_loop_stats` | `void mihomo_loop_stats(long long* blocked, long long* lastUnix)` | 两个指针均有效时写入当前进程的防回环命中次数与最后命中的 Unix 时间戳（秒）。首次命中前均为 0 |
| `mihomo_connections` | `int mihomo_connections(char* buf, int cap)` | 读取当前进程活动连接的 UTF-8 JSON 快照，返回所需字节数，失败返回 -1 |
| `mihomo_cancel_delay` | `void mihomo_cancel_delay(void)` | 取消本进程正在进行的手动测速批次，无手测任务时直接返回。后台健康检查与业务连接保持原状 |
| `mihomo_validate_provider` | `int mihomo_validate_provider(const char* provider)` | 使用上游 YAML 库、配置类型和结构解码器，检查非空节点、重复名称、类型和必填字段。成功返回 0，格式无效返回非 0。旧版 DLL 缺少此导出时拒绝覆盖订阅与节点 |
| `mihomo_set_log_file` | `int mihomo_set_log_file(const char* log_path)` | 将 mihomo 的 `logrus` 输出重定向到指定文件（追加写入，超过 5 MB 自动轮转为 `.1`）；传 `NULL` 或 `""` 关闭并释放文件句柄 |
| `mihomo_start` | `int mihomo_start(const char* home_dir, const char* config_path)` | 设置 HomeDir/ConfigPath，预检 `external-controller` 端口，先执行 `executor.ApplyConfig` 并校验 `mixed-port` 与 TUN（若启用）再启动 ExternalController，最后通过带 `Bearer <secret>` 的 `GET /version` 校验就绪后才置位运行标志；返回 `0` 成功，非 `0` 失败 |
| `mihomo_stop` | `int mihomo_stop(void)` | 挂起 tunnel、关闭活跃连接、关闭全部入站/TUN/DNS/NTP 监听、关闭并释放代理/proxy-providers/rule-providers、关闭 ExternalController 并等待 TCP 端口释放，调用 `executor.Shutdown()` 后清空 `resolver` 全局引用；幂等可重复调用 |
| `mihomo_is_running` | `int mihomo_is_running(void)` | 返回 `1` 表示内核运行中，`0` 表示已停止 |
| `mihomo_copy_last_error` | `int mihomo_copy_last_error(char* buf, int cap)` | 线程安全拷贝最近一次 UTF-8 错误信息（保证不截断多字节 UTF-8 字符），返回完整字节长度 |
| `mihomo_last_error` | `const char* mihomo_last_error(void)` | 将最近一次错误信息拷贝至调用线程的线程本地缓冲区（Windows FLS，线程退出自动释放）并返回（同一线程下一次调用前有效，无堆分配泄漏；仍建议优先使用 `mihomo_copy_last_error`） |
| `mihomo_version` | `const char* mihomo_version(void)` | 返回注入的内核版本字符串（如 `"v1.19.35"`） |

## RC6 的热点内存网关

「网卡直收」由热点工作进程匹配移动热点适配器，使用电脑管理员[另行安装的 Windows Packet Filter x64 驱动](https://www.ntkernel.com/windows-packet-filter/download/)接收该接口的入站帧。客户端不分发驱动。回送帧使用同一热点接口。电脑和热点进程各自运行内核，网卡直收不创建系统 TUN、不修改默认路由或 ICS 共享源。

工作进程先启动热点内核，再调用 `mihomo_gateway_open`。独立的输入、输出线程使用调用方所有的缓冲区。内存网关复制输入的 IPv4 数据报，交给 gVisor 处理 TCP、UDP，端口 53 的普通 DNS 先交给热点解析器，其余请求沿用热点独立分流规则。内部连接元数据的 `TUN` 类型表示 mihomo 的处理入口，不能据此推断系统创建了虚拟网卡。停止时先关闭内存网关，再停止热点内核。

`gateway_test.go` 中的另一个 gVisor 协议栈模拟手机。测试用内存回显和模拟解析器检查 TCP、UDP、网关及外部地址的普通 DNS 请求与响应，还覆盖无效包和关闭期间的读取。它不加载驱动，不测试真实网卡收发或上游网络。

## RC2 的分流与统计

`tools/build_mihomo_dll.ps1` 通过 Go 构建覆盖文件在固定版本的 TCP 和 UDP 计数位置累加字节。每条连接只在创建时判断一次出口，代理节点的底层直连不会重复计数。构建时还限定 MMDB 使用 `geoip.metadb`，避免误读旧库。手动热点直连入口使用直连解析器，并按同一 IP 检查私网范围和拨号。所有覆盖只在本次构建生效，不改写上游源码。

可以从项目根目录执行 `go test src/mihomo_dll/stats/route.go src/mihomo_dll/stats/route_test.go` 离线验证计数分类。另可在已缓存依赖的固定上游仓库使用 `go run -mod=readonly <本项目绝对路径>/tests/RuleData/offline.go <GeoSite.dat路径> <geoip.metadb路径>` 检查内置域名和地址样本，程序只查询文件。

## RC3 的 TUN 防回环

同一内核的多个聚合出口和代理组共享一张活动套接字表。构建脚本用 Go `-overlay` 将 `loop/guard.go` 映射到 `component/esnloop`，在 `component/dialer` 的原生拨号、TCP 快速打开和 UDP 监听路径登记出口。在 `tunnel/tunnel.go` 的 TUN 入口，内核先检查是否重新捕获了自己的出站流量，再进行地址解析、分流或 UDP NAT 查表。命中时关闭这次 TCP 入站或丢弃该 UDP 包。规则模式和全局模式都执行此检查。

- **TCP 和已连接的 UDP** 按协议、本地地址和端口、对端地址和端口匹配。TCP 建连期间还会通过原始套接字核对本地端点。已关闭的套接字即使尚未被垃圾回收，也不能命中。
- **无连接 UDP** 允许一个套接字发往多个目的地，只核对活动的本地端点。绑定 `0.0.0.0` 或 `::` 时还要求源 IP 属于本机，避免仅凭端口拦截热点设备。无法确认源 IP 时跳过这项拦截。多个发送方实际共用同一通配端口时，无法仅凭入站包进一步区分它们。
- **出口绑定** 拒绝将 `ESNetauth-TUN` 和 `ESNetauth-Hotspot` 选作内核的拨号接口。Windows 使用双栈通配 UDP 套接字访问 IPv4 目标时，校验 IPv4 的接口绑定结果，保留物理网卡选择和原有拨号钩子。

检查范围限于当前进程中上述拨号路径登记的套接字。其他进程、自行创建套接字的第三方拨号器、回环地址及非 TUN 入口不在这项检查内。客户端更新、订阅和手动热点入口仍按各自原有策略处理，程序不会按整个 EXE 名称放行流量。

`blocked` 按被拦截的 TCP 入站次数和 UDP 包数累计，同一 UDP 会话可能多次命中。该值不参与流量字节统计。出口绑定失败、上游其他拦截和未进入 TUN 的流量均不计入。桌面与热点工作进程各自计数，同一进程内停启内核不会清零。旧 DLL 缺少此导出时，GUI 读取结果默认为两个 0，因此仅凭零值无法确认新版保护已加载。

### 离线模拟

在 Windows 项目根目录运行以下命令。测试使用模拟套接字和内存中的地址表，覆盖通配 UDP、本机与热点来源、端口复用、TCP 建连与失败清理、拨号钩子、双栈绑定和并发计数。测试不启动内核、不创建网卡，也不验证真实的系统路由。

```powershell
$env:GOPROXY = 'off'
$env:GOSUMDB = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOTELEMETRY = 'off'
go test -v src/mihomo_dll/loop/guard.go src/mihomo_dll/loop/guard_test.go
```

## RC4 的国内 DNS 容错

`Add-EsnDnsOverlay` 将 `domestic/resolver.go` 映射到固定内核的 `component/esndns`，在 `dns/resolver.go` 和 `dns/doh.go` 中接入。宿主的 `emit_dns` 与热点工作进程的 `GatewayPlan.Dns` 生成带 `esn=cn` 标记的国内 DoH 列表。只对指定的 HTTPS 服务使用此路径。普通境外解析仍由上游按 `#proxy-select` 或 `#selected` 处理。没有全局备用服务器，也不会在失败后降级到明文 DNS。

### 加密解析与重试

| 顺序 | TCP 连接目标 | TLS 和 HTTP 使用的域名 | 单次查询预算 |
| --- | --- | --- | --- |
| 首选 | `223.5.5.5` | `dns.alidns.com` | 1.1 秒 |
| 备用 | `1.12.12.12` | `doh.pub` | 1.1 秒 |
| 最后一次 | 通过独立加密引导得到的 IPv4 地址 | `dns.alidns.com` | 1.7 秒，含引导 |

前两个地址只用于 TCP 拨号。请求保留供应商域名作为 HTTP Host 和 TLS 服务器名，校验证书，禁止重定向。最后一次尝试通过 `default-nameserver` 顺序使用 `223.6.6.6` 与 `120.53.53.53` 查询服务域名，两者分别沿用上述两家服务的 TLS 域名。引导列表只含固定 IP，不会递归请求正在解析的服务。节点地址也有独立于代理选择器的解析路径。

每次共享查询预算为 4 秒。传输失败、超时、截断、问题不匹配或服务返回 `SERVFAIL`、`REFUSED` 等错误才尝试后续服务。正常回答和 `NXDOMAIN` 立即返回。备用固定地址接替首选成功后，接下来 15 秒优先尝试该备用。全部失败时返回错误。调用方取消后可立即结束等待，其他调用方仍可复用同一查询。

### 缓存和分流边界

同一配置内，出口名称和服务器列表均相同的解析器共享缓存。合并在途请求时保留 DNS 查询内容、标志和扩展选项，忽略请求 ID，返回副本时还原各自的 ID。每组最多保留 2,048 个普通地址回答，缓存时间取记录最短 TTL 与 300 秒的较小值。零 TTL、否定回答、包含附加记录的回答均不复用。重置连接或清空缓存会替换缓存状态，较早发出的查询无法写入新状态。

网易云音乐的 `music.163.com` 和 `music.126.net` 及其子域名随 `cn_domain` 使用国内 DNS。电脑规则模式下另有 `cloudmusic.exe` 进程规则，业务出口按国内聚合偏好选择，进程匹配不参与 DNS 域名判断。热点工作进程只按域名和 IP 分流。电脑与热点各自维护缓存，热点还区分 `uplink`、`primary` 和 `pinned` 出口。具体开关与优先级见 [本机 HTTP API 契约](04-WebAPI契约.md#网易云音乐的直连条件)。

### 离线验证国内 DNS

从项目根目录运行以下 PowerShell 命令，将 `$mh` 设为已缓存依赖的固定内核源码路径。测试使用内存中的模拟响应，覆盖顺序切换、错误码、取消、合并查询、缓存 TTL 和网络重置。不会启动客户端或连接 DNS 服务，因而不能验证实际线路连通性和供应商证书。

```powershell
$env:GOPROXY = 'off'
$env:GOSUMDB = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOTELEMETRY = 'off'
$mh = 'C:\Tools\mihomo'
$src = (Resolve-Path -LiteralPath '.\src\mihomo_dll\domestic').Path
go test -C $mh -mod=readonly -v "$src\resolver.go" "$src\resolver_test.go"
```

## RC4 的节点测速与自动优选

桌面默认测速和自动优选共用 `proxy-auto` 的订阅节点 `sub`，保留原有拨号路径。固定主网卡时从主卡拨出。聚合时新连接可以走不同的物理网卡，因此各节点的样本未必来自同一条线路。兼容请求 `delay-eth` 和 `delay-wifi` 分别使用 `sub-delay-eth` 和 `sub-delay-wifi` 的独立样本。它们不覆盖桌面列表或 `proxy-auto` 的评分。其他组、其他 URL 和热点独立节点沿用上游行为。

### 测量与失败判定

- 宿主向本地控制器请求 `/group/proxy-auto/delay`，整批上限 180 秒。手动和后台检测在同一个进程内合计最多同时测四个节点。手测时已开始的后台检测可完成，新后台检测暂缓。每个节点出队后最多用 5 秒完成建连、预热及三次采样。整批超时时，仍在排队的项也标为超时。
- 计时从调用代理拨号器开始。先对 `https://www.gstatic.com/generate_204` 发一次 HTTPS HEAD，记录首次响应耗时。随后在同一连接上再发三次 HEAD。禁用跳转，拒绝重新拨号。只有 HTTP 204 有效。这个值反映经节点到测试站的响应时间，和 ICMP 往返时间、业务站点的速度均可能不同。
- 首次请求须成功，三个后续请求中至少两个成功才有有效中位数。仅两个成功时取两者平均并向上取整。抖动是有效热样本的最大值减最小值。时间以毫秒表示，单次测量至少记 1 毫秒。传输中断会结束本次测量，缺失的样本仍计入三次计划次数。
- 组测速响应是节点名到中位数的映射。未达标、超时或取消的节点返回 0。控制器的 `/providers/proxies` 在有结果的节点上附带 `esnQuality`。该对象属于具体节点实例，订阅替换后同名的新实例不会继承历史读数。前端读取 `sub`，失败时清除旧中位数。

| 字段 | 含义 |
| --- | --- |
| `cold`、`median`、`jitter` | 首次响应耗时、热样本中位数和极差 |
| `success`、`total` | 成功热样本数与计划热样本数 3，均不含预热 |
| `at` | 采样完成的 Unix 时间戳，单位为秒 |
| `error` | 空串或 `timeout`、`canceled`、`dns`、`dial`、`tls`、`http`、`status`、`closed`、`invalid`。不返回原始异常。部分成功也可能有错误码 |
| `score` | 自动选优分数，越低越好。0 表示样本不足 |

### 自动选择

选优分数为 `median + jitter / 2 + max(0, cold - median) / 4 + 250 × (3 - success)`。除法取整数部分。优先使用 15 分钟内的有效结果。当现有节点仍有有效评分，且与最佳分数的差距不超过 50 时，继续使用当前节点。缺少新鲜有效样本时，优先保留未测或过期的候选，避免将最近失败当成低延迟。全部失败时保留当前实际节点或回退到首个实际节点，不代表连通成功。仅有策略动作时，自动选优拒绝转发。

手测过程中保留现有出口，批次结束时清除自动组的短时选择缓存。已有明确选择且仍在列表中的节点优先，测速不会清除该选择，也不会切换外层 `proxy-select`。后台轮次会复用本轮启动前十秒内或启动后已得到的样本，避免因后台队列滞后而重复检测。用户取消操作只影响手动批次。

### 离线复现

在 Windows 项目根目录使用已安装的 Go 工具链和已缓存的模块，运行纯模拟测试。用例提供虚拟时钟、响应、取消和超时信号，不访问测试站。

```powershell
$env:GOPROXY = 'off'
$env:GOSUMDB = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOTELEMETRY = 'off'
go test -v src/mihomo_dll/quality/quality.go src/mihomo_dll/quality/quality_test.go
```

若需独立验证质量覆盖层，可继续对本地固定版本源码执行下列编译检查。将 `$mh` 改为源码路径。使用全新临时目录存放覆盖文件，保留上游源码原样。该命令不运行内核或创建网络接口。

```powershell
$mh = 'C:\Tools\mihomo'
$stage = Join-Path $env:TEMP ('esn-quality-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
. .\tools\overlay_quality.ps1
$replace = @{}
Add-EsnQualityOverlay -MihomoSrc $mh -StageDir $stage -RepoRoot (Get-Location).Path -Replace $replace
$file = Join-Path $stage 'overlay.json'
[IO.File]::WriteAllText($file, (@{ Replace = $replace } | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
go build -C $mh -mod=readonly -overlay $file ./adapter ./adapter/provider ./adapter/outboundgroup ./hub/route
```

## RC4 的只读连接快照

`mihomo_connections` 提供当前进程内核跟踪的活动连接。每条记录含连接 ID、进程文件名、传输协议、可用的目标域名和地址、端口、开始时间、双向字节数，以及筛选过的内核路径和规则。仅保留允许的内部组或线路标识，隐藏进程完整路径、源地址、入站用户、订阅节点名称和任意规则原文。快照仍包含目标信息，请按需查看。未经过该进程内核的连接不会出现在结果中。

返回值为完整 UTF-8 JSON 长度，不含结尾零字节。仅当缓冲区非空且容量大于返回长度时才写入完整 JSON 和结尾零字节。两次调用之间连接数可能变化，调用方应复核长度。内核未运行、记录超过 20,000 条、JSON 超过 8 MiB 或生成失败时返回 -1。

## 可复现构建方法

### 1. 工具链与源码准备（放在仓库外）

- **Go 工具链**：`go1.26.12 windows/amd64`，解压至例如 `C:\Tools\go`。
- **MinGW-w64 GCC**：`C:\msys64\mingw64\bin\gcc.exe`（GCC 14.2，CGO 需要）。
- **mihomo 源码（v1.19.35 tag）**：

```powershell
$env:HTTP_PROXY = 'http://127.0.0.1:7899'
$env:HTTPS_PROXY = 'http://127.0.0.1:7899'
$env:NO_PROXY = '127.0.0.1,localhost'
git clone --depth 1 --branch v1.19.35 https://github.com/MetaCubeX/mihomo.git C:\Tools\mihomo
```

### 2. 构建 `build/mihomo.dll`

```powershell
powershell -NoProfile -ExecutionPolicy Bypass `
  -File .\tools\build_mihomo_dll.ps1 `
  -GoBin 'C:\Tools\go\bin' `
  -MingwBin 'C:\msys64\mingw64\bin' `
  -MihomoSrc 'C:\Tools\mihomo' `
  -OutDll '.\build\mihomo.dll' `
  -Version 'v1.19.35' `
  -Proxy 'http://127.0.0.1:7899'
```

使用已缓存的依赖离线构建时，可保留上一节的 Go 环境变量并省略 `-Proxy`。脚本要求上游 Git 工作区干净，标签为 `v1.19.35`，提交为 `af0c8cd6fe314e01cad8bb6bfbe3df717262a1a0`。构建过程如下。

- 将 `src/mihomo_dll/mihomo_dll.go` 临时复制为 `$MihomoSrc\cmd\esnetauth_mihomo_dll_<进程号>_<随机串>\main.go`，复用上游的 `go.mod`、`go.sum` 和 `replace` 声明。脚本还把 `src/mihomo_dll/gateway.go` 复制至同一临时目录，生成覆盖文件，核对插入点并在结束时清理。
- 使用 `CGO_ENABLED=1 GOOS=windows GOARCH=amd64`、`-buildmode=c-shared -tags with_gvisor -trimpath`。
- 通过 `-ldflags` 注入 `github.com/metacubex/mihomo/constant.Version=v1.19.35` 与 UTC 构建时间。
- 设置 `CGO_LDFLAGS="-static-libgcc -Wl,-Bstatic -lpthread -Wl,-Bdynamic"`，使 `mihomo.dll` 仅依赖 Windows 系统库（`KERNEL32.dll` + UCRT `api-ms-win-crt-*`），不依赖任何 MinGW 运行时 DLL。

构建成功后保留 DLL 同目录的 `mihomo.dll.build.json`。`installer/build_installer.ps1` 会核对版本、提交和以下十一个 SHA-256 值。可用 `Get-FileHash -Algorithm SHA256` 对照本次构建记录。构建时间写入 DLL，因此分次构建的二进制哈希可能不同。

| 构建记录字段 | 校验对象 |
| --- | --- |
| `sha256`、`wrapperSha256`、`builderSha256` | `mihomo.dll`、`src/mihomo_dll/mihomo_dll.go`、`tools/build_mihomo_dll.ps1` |
| `gatewaySha256` | 热点内存网关 `src/mihomo_dll/gateway.go` |
| `routeSha256`、`loopSha256`、`viewSha256` | 分流计数 `stats/route.go`、防回环 `loop/guard.go`、连接快照 `stats/view.go` |
| `qualitySha256`、`qualityOverlaySha256` | 节点质量采样 `quality/quality.go` 和 `tools/overlay_quality.ps1` |
| `dnsSha256`、`dnsOverlaySha256` | DNS 解析 `domestic/resolver.go` 和 `tools/overlay_dns.ps1` |

### 3. 构建宿主 DLL 与 GUI

```powershell
cmake --build .\build
dotnet build .\gui\ESNetauthPro.Gui\ESNetauthPro.Gui.csproj -c Release
```

`ESNetauthPro.Gui.csproj` 已配置自动拷贝：当 `build/mihomo.dll` 存在时会复制到 GUI 输出目录，缺失时输出构建警告；发布构建可传入 `-p:RequireMihomoDll=true` 强制校验存在性。

## C 后端集成与行为说明

- **安全查找顺序与提权隔离**：
  - `proxy.c` 的 `detect_mihomo()` **始终优先查找主程序同目录**（`<exe_dir>\mihomo.dll`、`<exe_dir>\mihomo\mihomo.dll`）。
  - **管理员（提权）模式下**：仅允许从主程序同目录加载，**拒绝**配置目录与环境变量（防止低权限可写目录或环境变量向高权限 TUN 进程注入任意 DLL）。
  - **非提权模式下**：回退查找配置目录（`<config_dir>\mihomo.dll`、`<config_dir>\mihomo\mihomo.dll`）及环境变量 `NA_MIHOMO_DLL_PATH`（严格校验 `.dll` 后缀；已移除旧版指向 `.exe` 的 `NA_MIHOMO_PATH` 回退）。
  - 加载时通过 `GetFullPathNameW` 规范化绝对路径，再调用 `LoadLibraryExW(full, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32)` 收紧依赖搜索路径；若缺少必要导出符号会先 `FreeLibrary` 防止句柄泄漏。
- **延迟加载**。首次校验节点或启动代理时加载可用的 DLL。节点校验本身不启动监听、代理或健康检查。进程内缓存唯一句柄，退出时由系统回收。重复启停调用 `mihomo_start` 与 `mihomo_stop`。
- **多次启停/重启与关闭清理**：
  - 上游 `executor.Shutdown()` 仅关闭 TUN 并持久化 fake-ip，不会关闭 `mixed-port`、DNS、NTP、`ExternalController` 监听，也不会重置 `listener.LastTunConf`（会导致下次启用相同 TUN 配置时被 `Equal(LastTunConf)` 跳过）。
  - `mihomo_stop()` 关闭各监听、活跃连接和提供者，停止控制器，调用 `executor.Shutdown()` 后清空解析器全局引用。控制器 TCP 端口在 1.5 秒内无法确认释放时，停止函数返回非零并保留地址与错误。再次停止或启动都会先复核该地址。仅凭 `mihomo_is_running() == 0` 无法确认清理完成，宿主必须检查停止返回值。
  - 如果启动失败后清理也未能确认端口释放，`mihomo_start` 返回 2。宿主会保留待复核状态。离线回归用例 `TestControllerReleaseTimeout` 使用模拟探针测试端口未释放与随后恢复的情况，`TestProviderValidation` 测试离线节点校验。包装源码依赖构建时映射的组件。在隔离副本中复现这两个测试时，需要使用主构建脚本生成的完整 `-overlay` 映射和 `with_gvisor` 标记，并将 `mihomo_dll_test.go` 与包装源码放在同一临时包下。这两项用例无需打开端口。
  - 关停与重启不再依赖 WinHTTP `PATCH /configs {"tun":{"enable":false}}` + 300ms 睡眠，由 `mihomo_stop()` 同步完成 TUN 关闭，消除瞬时 HTTP 失败导致的 `tun_closed: false` 误报并缩短关停耗时。
- **ExternalController 危险路由屏蔽**：`mihomo_dll.go` 通过 `route.Register` 在 `:9099` 上显式屏蔽 `POST /restart`、`/restart/*`、`/upgrade`、`/upgrade/*`（统一返回 HTTP `403`），避免第三方 Clash 面板误触发导致退出或覆盖宿主进程 `ESNetauth_Pro.exe`，同时保留 `PATCH /configs` 以支持模式切换。切勿将 `:9099` 与本机随机 `secret` 暴露给不可信面板或外部网络。
- **状态兼容性**。`/api/proxy/status` 的 `pid` 在运行中返回宿主进程 PID，停止时返回 0。`subscription_url` 为空字符串，改用 `subscription_configured` 和 `subscription_host` 展示来源。
- **日志重定向与轮转**：`proxy_start()` 前调用 `mihomo_set_log_file(p->log_path)` 将日志写入 `proxy-mihomo.log`（超过 5 MB 自动轮转为 `proxy-mihomo.log.1`），`proxy_terminate()` 后调用 `mihomo_set_log_file(NULL)` 释放文件句柄。

## v3 多网卡聚合

客户端按新建的出站连接分配线路。校园认证和普通上网线路可以混用，支持多张同类型网卡。已有连接保持原来的出口，某条线路断开时，使用它的连接可能需要应用自行重连。单条 TCP 连接无法叠加多张网卡的带宽。连接大小、连接复用和远端限速都会影响各卡的实际流量比例。

### 线路与权重

每次更新时，`na_links_routes` 只提供已启用、参与聚合且可用的网卡。自动模式按网卡报告的链路速率估算权重，手动模式读取每卡设置的 1 至 100。协商速率仅表示本地连接能力，实际互联网吞吐量可能更低。代理模块按最大公约数约分，按各线路在一轮中等分区间的中点交错排序，生成独立的 `type: direct` 节点。每个节点名称唯一，`interface-name` 绑定 Windows 网卡名称。例如三张卡权重为 30、10、20 时，每轮六个位置按 A、C、A、B、C、A 分配。单卡时仅生成一个位置。线路列表动态分配，每卡最多贡献 100 个位置。

主配置 `proxy-mihomo.yaml` 继续使用 `dual-direct` 作为聚合组名，订阅节点的 `dialer-proxy` 与订阅中的直连分流均可使用该组。该组采用 `load-balance` 的 `round-robin` 策略，通过文件提供者 `na-links` 读取私有文件 `proxy-links.yaml`。线路可用性由网卡会话管理器负责，聚合组不再单独对每个轮询位置发起外网健康检查。订阅节点自身原有的健康检查保留。仅开启网络代理时，优先绑定已选且可用的主网卡。主卡尚未就绪时沿用旧版同类接口选择方式，主卡恢复后切换回选定接口。

### 热更新与故障恢复

- 线路数量减少时立即处理。新增线路和权重变化在 350 毫秒内合并，连续变化不会延长这段等待时间。生成内容相同则跳过写入和加载。
- 宿主先用 DLL 的 `mihomo_validate_provider` 离线校验，再原子写入文件。首次启动和更新时均通过有令牌保护的本地控制器 `PUT /providers/proxies/na-links` 确认加载成功。成功热更新保留内核、已有连接和系统代理。热更新失败时尝试还原原文件，恢复系统代理并暂停内核，之后按最新线路重试。
- 暂无可用线路时保留开关意图，先恢复原系统代理，再停止内核。若系统代理恢复写入失败且仍指向本机，暂时保留监听并重试恢复。任意合格线路恢复后自动启动，待模式和控制器就绪后再按用户设置启用系统代理。`/api/proxy/status` 的 `waiting_for_links` 表示正在等待线路，`aggregation_count` 表示内核当前使用的网卡数。
- `eth-direct`、`wifi-direct` 仍可供原有规则和分类测速使用。它们筛选各自类型的可用网卡。明确指定的类型没有可用出口时，该目标拒绝连接。所有已配置认证门户的直连规则优先于用户规则和订阅规则，原有进程直连和 TUN 配置保持兼容。

### 离线验证范围

在独立构建目录运行 `ctest -R '^proxy.offline$' --output-on-failure`。该用例模拟网卡、代理控制器、注册表和 DLL，覆盖超过 64 张卡、权重比例、热插拔、无线路等待、启动及热更新失败回滚、精确主网卡绑定和规则兼容。TUN 只检查生成配置。该用例不会启动实际内核，也无法验证真实网卡的吞吐量或实际 TUN 路由。

实现依据为本地 v1.19.35 源码中的 `adapter/provider/provider.go`（按名称去重与版本更新）、`adapter/outboundgroup/groupbase.go`（按提供者版本刷新）、`adapter/outboundgroup/loadbalance.go`（轮询）、`adapter/outbound/direct.go` 与 `component/dialer/bind_windows.go`（接口绑定），以及 `hub/route/provider.go`（提供者重载）。无需额外 Go 导出。

## 风险与注意事项

1. **DLL 体积**：`mihomo.dll` 含完整 Go 运行时 + mihomo + `with_gvisor`，体积约 60 MB（原 `mihomo.exe` 约 35-40 MB，c-shared 模式下附加了导出表与运行时静态代码）。
2. **进程内共享内存与隔离性**：代理内核与 GUI/C 后端在同一进程地址空间运行；如果未来 mihomo 内部发生无法 `recover` 的原生崩溃（如底层 CGO/WinTun 异常），会直接影响宿主进程（此前子进程崩溃仅退出 `mihomo.exe`）。Go 层 `mihomo_start`/`mihomo_stop`/`mihomo_set_log_file` 已加 `recover()` 防护。
3. **内嵌 Wintun**　本版固定依赖 `github.com/metacubex/sing-tun v0.4.30`。其 `internal/wintun/dll_windows_amd64.go` 通过 `go:embed` 嵌入 x64 `wintun.dll`，`dll_windows.go` 通过 `memmod.LoadLibrary` 从内存加载。发布包无需额外分发独立的 Wintun DLL，也无需复制到系统目录。启用 TUN 仍需管理员权限和允许加载驱动的系统环境。启动时若 TUN 未就绪，`mihomo_start` 会报错并尝试回滚。
4. **`cachefile.Cache()` 单例**：mihomo 内部 `cachefile` 使用 `sync.Once` 首次打开 `HomeDir/cache.db`，同一进程切换不同 `homeDir` 时不会重新打开新的 `cache.db`；在 `ESNetauth_Pro.exe` 生产运行中 `homeDir` 始终固定，无影响。
5. **验证范围**　模拟测试和静态编译可检查策略、采样、接口和错误处理。它们无法确认实际驱动兼容性、真实节点延迟及多次启停后的系统路由。
