# ESNetauth_Pro

**湖南电信校园网 Windows 客户端** · v2.2.0 · Windows 10/11 x64 · MIT

自动完成校园网门户认证（探测 → 取票 → 认证 → 心跳 → 注销），并内置进程内代理内核（mihomo）、分流规则、双网卡链路聚合、TUN、按进程直连与安全更新程序。

> 仅支持湖南省（`province: hunan`）。

## 特性

- **自动认证**：门户探测、取票、RN 注册、认证、心跳、注销全自动；掉线/失败自动重试。
- **两个开关**：「认证启用」控制是否允许认证（关掉后自动+手动都被拒）；「自动认证与重连」控制是否自动发起认证（关掉后只能手动「连接 / 重新认证」）。
- **主/副双会话**：主网卡 + Wi-Fi 副会话（移动端动态通道），可分别指定认证方式。
- **代理**：订阅链接导入 / Clash 节点导入、节点切换与测速、规则分流；「网络代理」默认关闭。
- **链路聚合**：双网卡（以太网 + Wi-Fi）轮询分流直连/叠加。
- **系统代理 / TUN**：TUN 为 auto-route + fake-ip + DNS 劫持（`find-process-mode: strict`），需要管理员权限与 `wintun.dll`。
- **规则可编辑、不硬编码**：`rules.txt`（自定义分流规则）与 `bypass_processes.txt`（不走代理的进程名单）都是纯文本配置文件，随包附带模板与 `*.default.txt` 自动恢复。
- **按进程直连**：默认模板含网心云 PCDN 相关进程（`OneThingPcLite.exe`、`guluplugin.exe`、`plugin_*.exe` 等）。
- **内置更新程序**：设置页「软件更新」→ 检查更新 → 下载 → SHA-256 校验 → 停止核心 → 替换文件 → **自动重启**（自动重新认证）。
- **启动自带管理员**：exe 内嵌 `requireAdministrator` 清单，双击即请求 UAC 提权。
- **开机自启动**：Windows 计划任务（登录触发 + 最高权限），不依赖会被 UAC 忽略的 `Run` 注册表项。
- **单进程**：Avalonia 桌面 GUI + 进程内 C11 后端（`ESNetauthProHost.dll`）+ 进程内代理内核（`mihomo.dll`）。
- **无界面命令行**（`--headless`）。
- **安装包**：Inno Setup 安装向导（开始菜单/桌面快捷方式、卸载、升级）。

## 系统要求

| 项目 | 说明 |
| --- | --- |
| 系统 | Windows 10 / 11 x64 |
| 权限 | 每次启动会弹 UAC（`requireAdministrator`）；TUN、禁用系统代理、替换程序文件都需要管理员 |
| TUN | 需要 `wintun.dll`（放在程序目录或 `System32`） |
| 运行库 | 自带 .NET 运行时（self-contained 单文件 exe），无需另装 |
| 其它 | 无需安装，绿色包解压即用 |

## 下载（GitHub Releases）

| 文件 | 大小 | SHA-256 |
| --- | ---: | --- |
| `ESNetauth_Pro-Setup-2.2.0-win-x64.exe`（推荐） | 50.1 MB | `dbbe6859f3964b670a28d72019cd42aeb03afe16e0e747cc83c9236a39d5f0dc` |
| `ESNetauth_Pro-v2.2.0-win-x64.zip`（绿色包） | 66.6 MB | `952397f524a97a0234069cdc7d9a7cf95d6d147b7076f78414c5b458e1822644` |

安装后程序本体约 164 MB（单文件 exe 97.6 MB + `mihomo.dll` 58.1 MB + `geoip.metadb` 8.2 MB + host 0.5 MB + 文本）。

## 安装

### 安装版（推荐）
1. 双击 `ESNetauth_Pro-Setup-2.2.0-win-x64.exe` → UAC 选「是」；
2. 按向导装到 `Program Files\ESNetauth_Pro`（开始菜单 + 桌面快捷方式）；
3. 安装完成 → 启动（还会弹一次 UAC）；
4. 卸载：Windows 设置 → 应用，或安装目录的 `unins000.exe`。

- 安装器带 `AppMutex`：**更新/重装前需先退出正在运行的 ESNetauth_Pro**，否则会提示程序正在运行；
- 覆盖安装时 `rules.txt` / `bypass_processes.txt` 只在不存在时才写入（不会覆盖用户自定义）；
- 安装到 Program Files 属全局安装，需要管理员。

### 绿色版
解压 `ESNetauth_Pro-v2.2.0-win-x64.zip` 到任意目录，运行 `ESNetauth_Pro.exe`（会弹 UAC）。

### 升级安装
直接运行新版 Setup 覆盖安装；或者用程序内置的「软件更新」（见下文），它会退出→替换文件→自动重启。

### 首次启动
1. **设置 → 账号管理**：新增/编辑账号（用户名、密码、门户 `portal`、`portal_port`、省份 `hunan`、MSCG IP 可空）→ 保存并应用；
2. 勾选「认证启用」（默认开）→ 概览点「连接」，或等它自动认证；
3. 设置 → 会话分配：选主会话网卡（以太网 / Wi-Fi），给两张网卡分别选认证方式（两者不能相同，冲突会自动交换）；
4. 可选：设置 → 启动与托盘（开机自启动、启动时最小化到托盘、关闭窗口行为）。

### 代理（可选）
- **代理**页填订阅链接 → 保存并更新；或「导入 Clash 配置」（只导节点）。
- 「网络代理」默认关闭：需要走节点时手动打开。
- 「链路聚合」= 双网卡轮询直连；可单独开，也可与网络代理一起开。
- 「系统代理」= 写 `127.0.0.1:7899` 到 Windows 系统代理设置（只影响读系统代理的软件）。
- 「TUN」= 接管全部流量（含不读系统代理的程序）；需要管理员 + wintun.dll。
- 系统代理与 TUN 可同时开（重叠接管、互不冲突）；一般只开一种即可。

## 配置文件与规则（可编辑，不在代码里硬编码）

配置都在程序目录（与 `ESNetauth_Pro.exe` 同级），**运行时生成、不会进 git**：

| 文件 | 说明 |
| --- | --- |
| `config.json` | 账号/密码（**明文**）、开关等 |
| `proxy.json` | 代理设置、订阅 URL、节点统计、secret 等（**含敏感信息**） |
| `rules.txt` | **自定义分流规则**（mihomo 语法，一行一条） |
| `bypass_processes.txt` | **不走代理的进程**（一行一个，可 `*`/`?` 通配） |
| `rules.default.txt` / `bypass_processes.default.txt` | 缺失时自动恢复用的模板 |
| `gui-settings.json` | 界面设置（更新源 `update_url`、关闭行为等） |
| `wifi.json` / `session*.json` | 副会话/会话票据（**不要分享**） |
| `proxy-nodes.yaml` / `proxy-subscription.yaml` / `proxy-mihomo.yaml` | 订阅缓存与生成的 mihomo 配置（自动生成，不要手改） |
| `netauth.log` / `proxy-mihomo.log` / `update-trace.log` | 日志（更新排障用 trace） |

> 这些文件在 `.gitignore` 里全部被忽略。**请不要提交 `config.json`、`proxy.json`、`session*.json` 或任何订阅链接/日志**。

### `rules.txt` —— 自定义分流规则

放在配置目录，mihomo 规则语法：一行一条，`#` 开头为注释，空行忽略。

```text
# 例子：
DOMAIN-SUFFIX,example.com,proxy-select
DOMAIN-KEYWORD,ads,REJECT
IP-CIDR,10.0.0.0/8,DIRECT,no-resolve
PROCESS-NAME,somegame.exe,dual-direct
```

- **生成顺序**（`proxy-mihomo.yaml` 的 `rules:`）：
  1. `bypass_processes.txt` 的 `PROCESS-NAME` / `PROCESS-NAME-WILDCARD` → `DIRECT`（仅「网络代理」开时）
  2. 门户 IP `/32` → `DIRECT`（由账号配置自动生成）
  3. **`rules.txt` 的规则**
  4. 订阅里的 `rules:`（自动改写：`DIRECT`→`dual-direct`/`DIRECT`、`REJECT*`/`PASS` 保留、其余→`proxy-select`）
  5. 兜底 `MATCH`（自动追加在最后，若前文没有 MATCH）
- **可用目标（TARGET）**：`DIRECT`、`REJECT`、`REJECT-DROP`、`PASS`、`proxy-select`（当前节点）、`proxy-auto`、`dual-direct`（链路聚合）、`eth-direct`、`wifi-direct`
- 写法：`TYPE,PAYLOAD,TARGET[,no-resolve]`；支持 `AND`/`OR`/`NOT` 括号复合规则；`MATCH,TARGET` 兜底规则。
- 非法行/当前模式不可用的目标会 `WARN` 跳过并写日志；GUI 代理页有「编辑分流规则 (rules.txt)」按钮。
- 模板 `packaging/rules.txt`（随包为 `rules.txt` / `rules.default.txt`）包含 6 条默认直连：`DOMAIN-SUFFIX,local`、`127.0.0.0/8`、`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`、`100.64.0.0/10`（TUN 保留段）→ `DIRECT`。**删掉 `rules.txt` 会失去这些直连保护**（会自动从 `rules.default.txt` 恢复）。
- 改完在代理页保存设置/重启代理即重新生成配置（`rules.txt` 在生成时重新读取）。

### `bypass_processes.txt` —— 不走代理的进程

- 一行一个进程名，可 `#` 注释，支持 `*` / `?` 通配（如 `plugin_*.exe`）；
- 这些进程的流量 → `DIRECT`（不走节点）——在 TUN 下也直连；
- 默认模板 = 网心云 PCDN 进程：`OneThingPcLite.exe`、`guluplugin.exe`、`copy-guluplugin.exe`、`plugin_activate/controller/datacollect/proxy/storage/tunnel.exe`、`natclient.exe`、`supervisord.exe`、`plugin_*.exe`；
- 只在「网络代理」开启时生成规则；`network_proxy=false` 时全部直连，无需名单；
- 也可在 **代理页「不走代理的进程（直连）」** 文本框里改 + 保存（写回 `bypass_processes.txt`）；
- 进程名识别依赖管理员权限（TUN/管理员已满足）；规则仅 `rule` 分流模式生效（`global` 模式会绕过 `rules:`，界面有提示）。

## 内置更新程序

**设置 → 软件更新**：当前版本、「更新源 URL」、（保存更新源）、「检查更新」、「从本地更新包…」、「立即更新」、进度与「取消」。

### 更新清单 `update.json`
```json
{
  "version": "2.2.0",
  "url": "ESNetauth_Pro-v2.2.0-win-x64.zip",
  "sha256": "<zip 的 sha256>",
  "notes": "更新说明",
  "date": "2026-12-26"
}
```
- `url` 可相对 `update.json` 同目录，也可是绝对 HTTPS URL；
- **远程必须是 HTTPS**（仅 `127.0.0.1` / `localhost` / `::1` 回环允许 HTTP，方便本地测试/自建内网源）；HTTPS→HTTP 降级重定向会被拒绝；
- `sha256` 必须是 zip 的 64 位十六进制 SHA-256；
- 本地清单不支持 UNC 共享路径（`\\host\share`）。

### 更新流程
1. 下载 zip 到**管理员独占 ACL** 的临时目录 `.esn-update-<guid>`（在安装目录内）；
2. 校验 SHA-256 → 解压（防路径穿越 / 大小上限）→ 校验必需文件；
3. 停止 host/代理/注销 → **只替换白名单程序文件**：`ESNetauth_Pro.exe`、`ESNetauthProHost.dll`、`mihomo.dll`、`geoip.metadb`、`rules.default.txt`、`bypass_processes.default.txt`、`使用说明.txt`、`SHA256SUMS.txt`；
4. **绝不覆盖用户数据**：`config.json`、`proxy.json`、`gui-settings.json`、`wifi.json`、`session*`、`rules.txt`、`bypass_processes.txt`、`proxy-*.yaml`、`*.log`；
5. 改名旧文件 → 拷新文件（旧文件成 `*.old-upd-*` 备份，失败自动回滚）；
6. 拉起 helper 等待旧进程退出 → 启动新 exe → **自动重启**（继承管理员令牌，不重复弹 UAC）；
7. 重启后自动重新认证（**会短暂断网几秒**，属预期）。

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
- 默认探测 `http://connect.rom.miui.com/generate_204`，TUN fake-ip 下自动回退 IP 直连探测（223.5.5.5 / 1.1.1.1 / 119.29.29.29）；
- 日志写到 `log_dir` 下的 `netauth.log`（默认程序目录）。

## 开发与构建（Windows）

需要：CMake 3.20+、MinGW-w64 GCC 14.2、Ninja、.NET 10 SDK；构建 `mihomo.dll` 另需 Go 1.26.12 与 mihomo v1.19.35 源码（见 [docs/21-mihomo-DLL.md](docs/21-mihomo-DLL.md)）。

```powershell
# 产品构建（不含测试）
cmake -S . -B build -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build build
# 需要代理内核时，从外部 mihomo v1.19.35 源码构建 build/mihomo.dll：
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build_mihomo_dll.ps1 -MihomoSrc <mihomo 源码目录>
dotnet build gui/ESNetauthPro.Gui/ESNetauthPro.Gui.csproj -c Release

# 测试构建（独立目录）
cmake -S . -B build-tests -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_TESTING=ON
cmake --build build-tests
ctest --test-dir build-tests --output-on-failure --timeout 30
```

- C11、`-Wall -Wextra -Werror`；宿主 DLL / mihomo.dll / 测试 exe 不依赖 MinGW 运行时 DLL；
- 测试约 **146 项**（含 C 单元/API 测试、`host_dll.*`、`mihomo_dll.*`、C# 更新程序 `updater.unit_tests` 17 项、单 exe `single_exe.headless_cli` 端到端）；
- `single_exe.headless_cli` 在非管理员终端下因 UAC 清单会自动 **SKIP**（返回 77），属正常；
- 测试全部离线（本地文件、回环地址、假时钟）。

### 发布打包（安装包 + 绿色包）

需要 Inno Setup 6 的 `ISCC.exe` 与 `build/mihomo.dll`：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\build_installer.ps1
```

自动完成：单文件 self-contained 发布（`PublishSingleFile`）→ UAC 清单校验 → 组装 staging → 生成 `ESNetauth_Pro-v2.2.0-win-x64.zip` / `update.json` → 用 Inno Setup 编译安装包。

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
- [链路聚合 / 网络代理独立开关](docs/10-链路聚合与网络代理独立开关.md)
- [mihomo 进程内 DLL 集成说明](docs/21-mihomo-DLL.md)
- [安装包与更新程序](docs/24-安装包与更新程序.md)

## 安全与隐私

- **不收集、不上传**：无遥测；只有你配置的认证门户 / 代理订阅 / 更新源会被访问。
- `config.json` 里的密码是**明文**；`session*.json` 含门户票据；`proxy.json` 含订阅 URL 与 secret。请勿分享、勿提交。
- 本仓库的 `.gitignore` 已忽略所有这些运行时文件；公开历史中不含任何配置文件/订阅链接。
- 本地 API 只监听回环（`127.0.0.1:8888` / `[::1]:8888`），校验 `Host` / `Origin`；
- 门户 302 跳转只信 `portal`/`portal_port` 与配置一致的地址，账号密码不会跟随重定向；
- 认证停用（`enabled=false`）时，`/api/connect`、`/api/restartAuth`、`/api/wifi/command` 都返回 409。

## 常见问题

- **为什么每次启动都弹 UAC？** exe 内嵌 `requireAdministrator`（TUN/系统代理/替换程序文件都需要管理员）。
- **显示“未认证”但能上网？** 门户可能还保留着上次会话（状态 OPEN）。点「强制注销」→「连接」即可回到已认证。
- **TUN 打不开？** 需要管理员 + `wintun.dll`（放程序目录或 System32）。
- **更新后没有自动重启？** 看 `update-trace.log`；旧版（≤ v2.2.0 早期 build）有退出死锁，升级到 2026-12-26 后的 build 已修。
- **为什么 `single_exe.headless_cli` 显示 Skipped？** 非管理员终端无法启动要求 UAC 的 exe，属预期（SKIP 77）。
- **`*.old-upd-*` 是什么？** 更新时旧文件备份；被旧进程占用时暂时删不掉，结束旧进程或重启后可删。

## License

[MIT](LICENSE) © 2026 yk23311
