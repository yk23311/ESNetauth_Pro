# mihomo 进程内 DLL 集成说明（v1.19.35）

## 目标与架构变化

此前 `ESNetauth_Pro.exe` 已把 Avalonia GUI 与 C11 本地后端合并为单进程（`ESNetauth_Pro.exe` + 进程内 `ESNetauthProHost.dll`），但代理内核仍通过 `CreateProcessW` 启动外部 `mihomo.exe` 子进程。

本改动将 mihomo Meta `v1.19.35`（`with_gvisor`）编译为 Go `-buildmode=c-shared` 动态库 `mihomo.dll`，由 C 后端 `src/apps/websrv/proxy.c` 通过 `GetFullPathNameW` + `LoadLibraryExW(LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32)` + `GetProcAddress` 在进程内加载并管理生命周期，彻底消除 `mihomo.exe` 子进程，普通桌面模式仅需一个客户端进程。自动热点共享会额外启动一个隔离的客户端工作进程，用独立的配置、规则库副本和 TUN。

## 仓库文件

| 文件 | 作用 |
| --- | --- |
| `src/mihomo_dll/mihomo_dll.go` | Go cgo 包装源码（导出 C ABI、日志重定向、完整停机与重启支持） |
| `src/mihomo_dll/mihomo_dll.h` | C 侧 ABI 函数指针定义头文件 |
| `src/mihomo_dll/stats/route.go` | 按出口累计直连与代理流量 |
| `src/mihomo_dll/loop/guard.go` | 内核出口套接字登记、Windows 接口绑定判断、TUN 防回环和命中统计 |
| `tools/build_mihomo_dll.ps1` | 可复现构建脚本，将产物输出至 `build/mihomo.dll` |
| `src/apps/websrv/proxy.c` | 移除 `CreateProcessW`/`TerminateProcess`，改为按需加载并调用 `mihomo.dll` |
| `tests/test_mihomo_dll.c` | 独立 CTest 验证程序（使用临时空闲端口，不触碰 7899/9099/8888） |

## 导出符号（C ABI）

所有字符串参数与返回值均为 UTF-8 编码：

| 符号 | 签名 | 说明 |
| --- | --- | --- |
| `mihomo_route_totals` | `void mihomo_route_totals(long long* direct, long long* proxied)` | 返回当前进程直连和代理的上下行累计字节，桌面和热点各自读数。统计不包含内部拨号和健康检查 |
| `mihomo_loop_stats` | `void mihomo_loop_stats(long long* blocked, long long* lastUnix)` | 两个指针均有效时写入当前进程的防回环命中次数与最后命中的 Unix 时间戳（秒）。首次命中前均为 0 |
| `mihomo_validate_provider` | `int mihomo_validate_provider(const char* provider)` | 使用上游 YAML 库、配置类型和结构解码器，检查非空节点、重复名称、类型和必填字段。成功返回 0，格式无效返回非 0。旧版 DLL 缺少此导出时拒绝覆盖订阅与节点 |
| `mihomo_set_log_file` | `int mihomo_set_log_file(const char* log_path)` | 将 mihomo 的 `logrus` 输出重定向到指定文件（追加写入，超过 5 MB 自动轮转为 `.1`）；传 `NULL` 或 `""` 关闭并释放文件句柄 |
| `mihomo_start` | `int mihomo_start(const char* home_dir, const char* config_path)` | 设置 HomeDir/ConfigPath，预检 `external-controller` 端口，先执行 `executor.ApplyConfig` 并校验 `mixed-port` 与 TUN（若启用）再启动 ExternalController，最后通过带 `Bearer <secret>` 的 `GET /version` 校验就绪后才置位运行标志；返回 `0` 成功，非 `0` 失败 |
| `mihomo_stop` | `int mihomo_stop(void)` | 挂起 tunnel、关闭活跃连接、关闭全部入站/TUN/DNS/NTP 监听、关闭并释放代理/proxy-providers/rule-providers、关闭 ExternalController 并等待 TCP 端口释放，调用 `executor.Shutdown()` 后清空 `resolver` 全局引用；幂等可重复调用 |
| `mihomo_is_running` | `int mihomo_is_running(void)` | 返回 `1` 表示内核运行中，`0` 表示已停止 |
| `mihomo_copy_last_error` | `int mihomo_copy_last_error(char* buf, int cap)` | 线程安全拷贝最近一次 UTF-8 错误信息（保证不截断多字节 UTF-8 字符），返回完整字节长度 |
| `mihomo_last_error` | `const char* mihomo_last_error(void)` | 将最近一次错误信息拷贝至调用线程的线程本地缓冲区（Windows FLS，线程退出自动释放）并返回（同一线程下一次调用前有效，无堆分配泄漏；仍建议优先使用 `mihomo_copy_last_error`） |
| `mihomo_version` | `const char* mihomo_version(void)` | 返回注入的内核版本字符串（如 `"v1.19.35"`） |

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

- 将 `src/mihomo_dll/mihomo_dll.go` 临时复制为 `$MihomoSrc\cmd\esnetauth_mihomo_dll_<进程号>_<随机串>\main.go`，复用上游的 `go.mod`、`go.sum` 和 `replace` 声明。脚本在该临时目录生成覆盖文件，核对插入点并在结束时清理。
- 使用 `CGO_ENABLED=1 GOOS=windows GOARCH=amd64`、`-buildmode=c-shared -tags with_gvisor -trimpath`。
- 通过 `-ldflags` 注入 `github.com/metacubex/mihomo/constant.Version=v1.19.35` 与 UTC 构建时间。
- 设置 `CGO_LDFLAGS="-static-libgcc -Wl,-Bstatic -lpthread -Wl,-Bdynamic"`，使 `mihomo.dll` 仅依赖 Windows 系统库（`KERNEL32.dll` + UCRT `api-ms-win-crt-*`），不依赖任何 MinGW 运行时 DLL。

构建成功后保留 DLL 同目录的 `mihomo.dll.build.json`。`installer/build_installer.ps1` 会核对版本、提交和五个 SHA-256 值。它们分别对应 DLL（`sha256`）、包装源码（`wrapperSha256`）、分流计数（`routeSha256`）、防回环源码（`loopSha256`）和构建脚本（`builderSha256`）。可用 `Get-FileHash -Algorithm SHA256` 对照本次构建记录。构建时间写入 DLL，因此分次构建的二进制哈希可能不同。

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
  - 如果启动失败后清理也未能确认端口释放，`mihomo_start` 返回 2。宿主会保留待复核状态。离线回归用例 `TestControllerReleaseTimeout` 使用模拟探针测试端口未释放与随后恢复的情况，`TestProviderValidation` 测试离线节点校验。将包装源码和同目录的 `mihomo_dll_test.go` 一并复制到上游源码树的独立 `cmd` 子目录，在该目录运行 `go test -tags with_gvisor -run '^Test(ControllerReleaseTimeout|ProviderValidation)$'`。这两项用例无需打开端口。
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
3. **`wintun.dll` 放置要求**：由于使用 `LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32` 加载 `mihomo.dll`，启用 TUN 模式时需将 `wintun.dll`（amd64）放置在 `mihomo.dll` / `ESNetauth_Pro.exe` 同目录或 `C:\Windows\System32`，并以管理员身份运行；若 `wintun.dll` 缺失或驱动创建失败，`mihomo_start` 会校验 `listener.GetTunConf().Enable` 并明确报错回滚，不再静默返回成功。
4. **`cachefile.Cache()` 单例**：mihomo 内部 `cachefile` 使用 `sync.Once` 首次打开 `HomeDir/cache.db`，同一进程切换不同 `homeDir` 时不会重新打开新的 `cache.db`；在 `ESNetauth_Pro.exe` 生产运行中 `homeDir` 始终固定，无影响。
5. **TUN 实机验证**：离线测试使用普通非特权临时端口验证启停/重启/REST API/端口冲突/非提权 TUN 报错；开启 TUN（`wintun.dll` + 管理员权限）下的多次 `start -> stop -> start` 仍需在部署后由用户实机确认。
