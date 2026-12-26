# mihomo 进程内 DLL 集成说明（v1.19.35）

## 目标与架构变化

此前 `ESNetauth_Pro.exe` 已把 Avalonia GUI 与 C11 本地后端合并为单进程（`ESNetauth_Pro.exe` + 进程内 `ESNetauthProHost.dll`），但代理内核仍通过 `CreateProcessW` 启动外部 `mihomo.exe` 子进程。

本改动将 mihomo Meta `v1.19.35`（`with_gvisor`）编译为 Go `-buildmode=c-shared` 动态库 `mihomo.dll`，由 C 后端 `src/apps/websrv/proxy.c` 通过 `GetFullPathNameW` + `LoadLibraryExW(LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32)` + `GetProcAddress` 在进程内加载并管理生命周期，彻底消除 `mihomo.exe` 子进程，实现运行时仅 `ESNetauth_Pro.exe` 单一进程。

## 仓库文件

| 文件 | 作用 |
| --- | --- |
| `src/mihomo_dll/mihomo_dll.go` | Go cgo 包装源码（导出 C ABI、日志重定向、完整停机与重启支持） |
| `src/mihomo_dll/mihomo_dll.h` | C 侧 ABI 函数指针定义头文件 |
| `tools/build_mihomo_dll.ps1` | 可复现构建脚本，将产物输出至 `build/mihomo.dll` |
| `src/apps/websrv/proxy.c` | 移除 `CreateProcessW`/`TerminateProcess`，改为按需加载并调用 `mihomo.dll` |
| `tests/test_mihomo_dll.c` | 独立 CTest 验证程序（使用临时空闲端口，不触碰 7899/9099/8888） |

## 导出符号（C ABI）

所有字符串参数与返回值均为 UTF-8 编码：

| 符号 | 签名 | 说明 |
| --- | --- | --- |
| `mihomo_set_log_file` | `int mihomo_set_log_file(const char* log_path)` | 将 mihomo 的 `logrus` 输出重定向到指定文件（追加写入，超过 5 MB 自动轮转为 `.1`）；传 `NULL` 或 `""` 关闭并释放文件句柄 |
| `mihomo_start` | `int mihomo_start(const char* home_dir, const char* config_path)` | 设置 HomeDir/ConfigPath，预检 `external-controller` 端口，先执行 `executor.ApplyConfig` 并校验 `mixed-port` 与 TUN（若启用）再启动 ExternalController，最后通过带 `Bearer <secret>` 的 `GET /version` 校验就绪后才置位运行标志；返回 `0` 成功，非 `0` 失败 |
| `mihomo_stop` | `int mihomo_stop(void)` | 挂起 tunnel、关闭活跃连接、关闭全部入站/TUN/DNS/NTP 监听、关闭并释放代理/proxy-providers/rule-providers、关闭 ExternalController 并等待 TCP 端口释放，调用 `executor.Shutdown()` 后清空 `resolver` 全局引用；幂等可重复调用 |
| `mihomo_is_running` | `int mihomo_is_running(void)` | 返回 `1` 表示内核运行中，`0` 表示已停止 |
| `mihomo_copy_last_error` | `int mihomo_copy_last_error(char* buf, int cap)` | 线程安全拷贝最近一次 UTF-8 错误信息（保证不截断多字节 UTF-8 字符），返回完整字节长度 |
| `mihomo_last_error` | `const char* mihomo_last_error(void)` | 将最近一次错误信息拷贝至调用线程的线程本地缓冲区（Windows FLS，线程退出自动释放）并返回（同一线程下一次调用前有效，无堆分配泄漏；仍建议优先使用 `mihomo_copy_last_error`） |
| `mihomo_version` | `const char* mihomo_version(void)` | 返回注入的内核版本字符串（如 `"v1.19.35"`） |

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

构建脚本要点：
- 临时将 `src/mihomo_dll/mihomo_dll.go` 放入 `$MihomoSrc\cmd\esnetauth_mihomo_dll\main.go`（结束后 `finally` 自动删除），直接复用上游 `v1.19.35` 的 `go.mod`/`go.sum` 与 `replace` 声明。
- 使用 `CGO_ENABLED=1 GOOS=windows GOARCH=amd64`、`-buildmode=c-shared -tags with_gvisor -trimpath`。
- 通过 `-ldflags` 注入 `github.com/metacubex/mihomo/constant.Version=v1.19.35` 与 UTC 构建时间。
- 设置 `CGO_LDFLAGS="-static-libgcc -Wl,-Bstatic -lpthread -Wl,-Bdynamic"`，使 `mihomo.dll` 仅依赖 Windows 系统库（`KERNEL32.dll` + UCRT `api-ms-win-crt-*`），不依赖任何 MinGW 运行时 DLL。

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
- **延迟加载 & 不卸载 Go DLL**：仅在首次实际启动代理内核时加载；Go `-buildmode=c-shared` 运行时在 Windows 上不可安全 `FreeLibrary`，因此进程内缓存唯一句柄，进程退出时由系统回收，启停/重启均通过 `mihomo_start` / `mihomo_stop` 完成。
- **多次启停/重启与关闭清理**：
  - 上游 `executor.Shutdown()` 仅关闭 TUN 并持久化 fake-ip，不会关闭 `mixed-port`、DNS、NTP、`ExternalController` 监听，也不会重置 `listener.LastTunConf`（会导致下次启用相同 TUN 配置时被 `Equal(LastTunConf)` 跳过）。
  - `mihomo_stop()` 显式调用各 listener 的 `ReCreate*(0/false)`、关闭活跃连接、`oldProxies`/`oldProviders`/`oldRuleProviders`、关闭 `ExternalController` 并等待 TCP 端口真正释放，随后调用 `executor.Shutdown()` 并清空 `resolver` 全局引用，确保连续 `start -> stop -> start` 复用相同端口（7899/9099）无 `EADDRINUSE` 竞态且不滞留旧 DNS/fake-ip 状态。
  - 关停与重启不再依赖 WinHTTP `PATCH /configs {"tun":{"enable":false}}` + 300ms 睡眠，由 `mihomo_stop()` 同步完成 TUN 关闭，消除瞬时 HTTP 失败导致的 `tun_closed: false` 误报并缩短关停耗时。
- **ExternalController 危险路由屏蔽**：`mihomo_dll.go` 通过 `route.Register` 在 `:9099` 上显式屏蔽 `POST /restart`、`/restart/*`、`/upgrade`、`/upgrade/*`（统一返回 HTTP `403`），避免第三方 Clash 面板误触发导致退出或覆盖宿主进程 `ESNetauth_Pro.exe`，同时保留 `PATCH /configs` 以支持模式切换。切勿将 `:9099` 与本机随机 `secret` 暴露给不可信面板或外部网络。
- **`/api/proxy/status` 兼容性**：保持全部既有 JSON 字段；运行中时 `pid` 返回宿主进程 PID（`GetCurrentProcessId()`），停止时返回 `0`。GUI 界面已标注为「宿主 PID（进程内）」并附 Tooltip 提醒。
- **日志重定向与轮转**：`proxy_start()` 前调用 `mihomo_set_log_file(p->log_path)` 将日志写入 `proxy-mihomo.log`（超过 5 MB 自动轮转为 `proxy-mihomo.log.1`），`proxy_terminate()` 后调用 `mihomo_set_log_file(NULL)` 释放文件句柄。

## 风险与注意事项

1. **DLL 体积**：`mihomo.dll` 含完整 Go 运行时 + mihomo + `with_gvisor`，体积约 60 MB（原 `mihomo.exe` 约 35-40 MB，c-shared 模式下附加了导出表与运行时静态代码）。
2. **进程内共享内存与隔离性**：代理内核与 GUI/C 后端在同一进程地址空间运行；如果未来 mihomo 内部发生无法 `recover` 的原生崩溃（如底层 CGO/WinTun 异常），会直接影响宿主进程（此前子进程崩溃仅退出 `mihomo.exe`）。Go 层 `mihomo_start`/`mihomo_stop`/`mihomo_set_log_file` 已加 `recover()` 防护。
3. **`wintun.dll` 放置要求**：由于使用 `LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32` 加载 `mihomo.dll`，启用 TUN 模式时需将 `wintun.dll`（amd64）放置在 `mihomo.dll` / `ESNetauth_Pro.exe` 同目录或 `C:\Windows\System32`，并以管理员身份运行；若 `wintun.dll` 缺失或驱动创建失败，`mihomo_start` 会校验 `listener.GetTunConf().Enable` 并明确报错回滚，不再静默返回成功。
4. **`cachefile.Cache()` 单例**：mihomo 内部 `cachefile` 使用 `sync.Once` 首次打开 `HomeDir/cache.db`，同一进程切换不同 `homeDir` 时不会重新打开新的 `cache.db`；在 `ESNetauth_Pro.exe` 生产运行中 `homeDir` 始终固定，无影响。
5. **TUN 实机验证**：离线测试使用普通非特权临时端口验证启停/重启/REST API/端口冲突/非提权 TUN 报错；开启 TUN（`wintun.dll` + 管理员权限）下的多次 `start -> stop -> start` 仍需在部署后由用户实机确认。
