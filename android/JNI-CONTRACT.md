# Android JNI 契约（C 层 ↔ Kotlin 层）

两端必须严格按本文件实现，互不改动对方文件。

## 包与类

- 包名：`com.esnetauth.hunan`
- Java 类：`com.esnetauth.hunan.NativeClient`（Kotlin 与 JNI 注册名一致）
- 动态库：`libnetauth.so`（`System.loadLibrary("netauth")`）

## 原生方法（全部 static）

```java
public final class NativeClient {
    static { System.loadLibrary("netauth"); }

    /** 设置当前链路，确认上次绑定错误已处理。 */
    public static native void setLinkInfo(String ipv4, String gateway, String mac, int ifindex, String ifname);

    /** 只校验候选文件，允许核心补齐 client_id。成功返回 null。 */
    public static native String validateConfig(String stagedPath);

    /** 创建引擎；configPath、logDir 必须是绝对路径。失败返回 0。 */
    public static native long create(String configPath, String logDir, String probeUrl);
    public static native void destroy(long handle);

    public static native void connect(long handle);      // NA_COMMAND_CONNECT
    public static native void disconnect(long handle);   // NA_COMMAND_DISCONNECT（注销）
    public static native void reauth(long handle);       // NA_COMMAND_REAUTH（强制重认证）

    /** 推进引擎一次；由后台线程约每 1000 ms 调用。可能阻塞到网络超时（最长 op_timeout）。 */
    public static native void tick(long handle);

    /** 状态快照 JSON，见下。 */
    public static native String statusJson(long handle);

    /** 最近 N 行日志（UTF-8，换行分隔）。 */
    public static native String logTail(long handle, int lines);

    /** 强制注销残留会话；返回结果 JSON：{"ok":true|false,"cleaned":true|false,"message":"..."} */
    public static native String forceLogout(long handle);
}
```

## statusJson 字段

```json
{
  "state": "idle|probing|online|retry|manual|stopped",
  "authenticated": true,
  "internet": "up|captive|down|unknown",
  "probe": "ok|timeout|failed|stale",
  "linkIp": "100.67.x.x",
  "linkName": "wlan0",
  "server": "175.12.104.1:10001",
  "sessionSeconds": 1234,
  "message": "中文状态说明",
  "logoutPending": false,
  "forceLogoutPending": false,
  "linkRefreshRequired": false
}
```

字段缺失时 Kotlin 侧按空字符串/false 处理。数值字段用 JSON number。

## 配置与日志

- 配置文件：`<filesDir>/config.json`，格式与 Windows 端一致（`enabled`、`portal`、`portal_port`、`province`、`accounts[]`、`conn_timeout`、`op_timeout`、`log_dir`、`log_lv`）。`web_port` 可省略。
- 日志目录：`<filesDir>/logs`，文件名 `netauth.log`。
- Kotlin 负责在首次启动时写出默认配置（门户 `175.12.104.1:10001`，province `hunan`，`enabled=false`，`auto_auth=true`）。只有开启认证后才允许手动连接或重新认证，启动、清理后连接与自动重试还要求 `auto_auth=true`。
- 保存时先写入同目录临时文件并通过 `na_config_load` 校验。运行中的引擎继续使用旧配置，候选引擎创建成功且文件原子替换完成后才交接。校验、创建或替换失败时保留旧文件和旧引擎。

## 线程与生命周期

- Service 的 HandlerThread 串行调用同一 handle，主线程只读缓存快照。每次 `tick` 和 `forceLogout` 的所有网络操作共享 `op_timeout` 预算。普通断开注销最多使用 2 秒网络预算。
- Android 15 及以上开机时仅在用户允许通知后提醒打开应用。更早系统在允许自动认证时启动服务。系统触发 `onTimeout` 时立即 `stopSelf`，跳过联网注销和主线程等待。正在运行的 JNI 操作返回后由工作线程释放句柄，保留磁盘会话用于后续清理。

## Android 平台层要求（C 侧）

- `na_pf_tcp_connect_from`：`socket()` + `setsockopt(IPPROTO_IP, IP_UNICAST_IF, htonl(ifindex))` + 绑定源 IPv4 + 非阻塞 connect（超时控制）。
- `na_pf_udp_send`：同样设置 `IP_UNICAST_IF`，绑定源地址。
- 接口或源地址绑定失败时关闭套接字并停止发送。状态中的 `linkRefreshRequired` 会要求工作线程重新采集链路，直至收到新链路提示。
- 网卡选择：优先 `wlan0`（或默认路由所在接口）；通过 `getifaddrs()` 取 IPv4/MAC，解析 `/proc/net/route` 取默认网关；找不到就失败并报错，不静默。
- 时间：`clock_gettime(CLOCK_MONOTONIC)` 与 `gettimeofday`。
- 文件：`open/read/write/rename/unlink/stat`，原子替换用 `rename` 到同目录临时名再 `rename`。
- 不使用任何第三方库；只链接 `log`、`android`（如需）与 C 运行库。

## 构建布局（文件所有权）

| 路径 | 负责人 |
| --- | --- |
| `android/app/src/main/cpp/**`（CMakeLists.txt、*.c、*.h） | Codex（C/NDK） |
| `android/settings.gradle.kts`、`android/build.gradle.kts`、`android/gradle.properties`、`android/gradle/**`、`android/app/build.gradle.kts`、`android/app/src/main/AndroidManifest.xml`、`android/app/src/main/java/**`、`android/app/src/main/res/**` | Gemini（Kotlin/App） |
| 集成、真机测试 | 主代理 |

Gradle 关键参数：`compileSdk=36`、`minSdk=26`、`targetSdk=36`、`ndkVersion="28.2.13676358"`、`abiFilters += "arm64-v8a"`、`externalNativeBuild.cmake.path = "src/main/cpp/CMakeLists.txt"`。

## 本地离线回归

从仓库根目录执行以下命令。原生测试使用 `CC` 指定的 C11 编译器，默认为 `cc`。测试只使用模拟传输和临时配置，无需 Android 设备。

```sh
python -B tests/test_roam_report.py
python -B android/tests/test_native.py
kotlinc android/app/src/main/java/com/esnetauth/hunan/ConfigTransaction.kt android/tests/Regression.kt -include-runtime -d android-regression.jar
java -jar android-regression.jar
```
