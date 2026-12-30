using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace ESNetauthPro.Gui.Services;

public sealed class GuiSettings
{
    public const string CloseAsk = "ask";
    public const string CloseTray = "tray";
    public const string CloseExit = "exit";

    [JsonPropertyName("dark_mode")]
    public bool DarkMode { get; set; }

    [JsonPropertyName("close_behavior")]
    public string CloseBehavior { get; set; } = CloseAsk;

    [JsonPropertyName("start_minimized_to_tray")]
    public bool StartMinimizedToTray { get; set; }

    // Remember only the chosen uplink policy. An active mobile hotspot session is never persisted.
    [JsonPropertyName("hotspot_aggregate")]
    public bool HotspotAggregate { get; set; } = true;
    [JsonPropertyName("hotspot_proxy")]
    public bool HotspotProxy { get; set; }
    [JsonPropertyName("hotspot_strict_udp")]
    public bool HotspotStrictUdp { get; set; }
    [JsonPropertyName("hotspot_global")]
    public bool HotspotGlobal { get; set; }
    [JsonPropertyName("hotspot_node")]
    public string HotspotNode { get; set; } = "";

    public const string DefaultUpdateUrl = "https://github.com/yk23311/ESNetauth_Pro/releases/latest/download/update.json";
    public const string DefaultBetaUpdateUrl = "https://raw.githubusercontent.com/yk23311/ESNetauth_Pro/beta/updates/beta.json";
    public const string Stable = "stable";
    public const string Beta = "beta";
    private string _updateUrl = DefaultUpdateUrl;
    private string _betaUpdateUrl = DefaultBetaUpdateUrl;
    private string _updateChannel = Stable;

    [JsonPropertyName("update_channel")]
    public string UpdateChannel
    {
        get => _updateChannel;
        set => _updateChannel = string.Equals(value?.Trim(), Beta, StringComparison.OrdinalIgnoreCase) ? Beta : Stable;
    }

    [JsonPropertyName("beta_update_url")]
    public string BetaUpdateUrl
    {
        get => _betaUpdateUrl;
        set => _betaUpdateUrl = string.IsNullOrWhiteSpace(value) ? DefaultBetaUpdateUrl : value.Trim();
    }

    // Keep update_url bound to the stable channel even when beta is selected.
    // This also lets an older client read its original preference.

    [JsonPropertyName("update_url")]
    public string UpdateUrl
    {
        get => _updateUrl;
        set => _updateUrl = string.IsNullOrWhiteSpace(value) ? DefaultUpdateUrl : value.Trim();
    }

    public static string NormalizeCloseBehavior(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            CloseTray => CloseTray,
            CloseExit => CloseExit,
            _ => CloseAsk
        };
    }
}

public static class GuiSettingsService
{
    private const string SettingsFileName = "gui-settings.json";
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "ESNetauth_Pro";
    private const string LegacyRunValueName = "ESNetauth_Pro_Gui";
    public const string AutoStartTaskName = "ESNetauth_Pro_AutoStart";

    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;

    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object SyncLock = new();

    public static event Action<GuiSettings>? SettingsChanged;

    public static GuiSettings Load()
    {
        lock (SyncLock)
        {
            var existingPaths = GetCandidatePaths()
                .Where(File.Exists)
                .OrderByDescending(path =>
                {
                    try { return File.GetLastWriteTimeUtc(path); }
                    catch { return DateTime.MinValue; }
                })
                .ToList();

            foreach (var path in existingPaths)
            {
                try
                {
                    var text = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<GuiSettings>(text, JsonOptions);
                    if (parsed is not null)
                    {
                        parsed.CloseBehavior = GuiSettings.NormalizeCloseBehavior(parsed.CloseBehavior);
                        return parsed;
                    }
                }
                catch
                {
                    // Ignore corrupt file and fall back to next candidate / defaults
                }
            }

            return new GuiSettings();
        }
    }

    internal static GuiSettings Normalize(GuiSettings settings) => new()
        {
            DarkMode = settings.DarkMode,
            HotspotAggregate = settings.HotspotAggregate,
            HotspotProxy = settings.HotspotProxy,
            HotspotStrictUdp = settings.HotspotStrictUdp,
            HotspotGlobal = settings.HotspotGlobal,
            HotspotNode = settings.HotspotNode ?? "",
            CloseBehavior = GuiSettings.NormalizeCloseBehavior(settings.CloseBehavior),
            StartMinimizedToTray = settings.StartMinimizedToTray,
            UpdateChannel = settings.UpdateChannel,
            UpdateUrl = settings.UpdateUrl,
            BetaUpdateUrl = settings.BetaUpdateUrl
        };

    public static bool Save(GuiSettings settings, out string? error)
    {
        error = null;
        var normalized = Normalize(settings);
        var json = JsonSerializer.Serialize(normalized, JsonOptions) + Environment.NewLine;
        var saved = false;

        lock (SyncLock)
        {
            foreach (var path in GetCandidatePaths())
            {
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    saved = true;
                    break;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }
        }

        if (saved)
            SettingsChanged?.Invoke(normalized);

        return saved;
    }

    /// <summary>
    /// Checks whether the highest-privilege logon scheduled task is registered for the current executable.
    /// If a legacy HKCU\...\Run entry is found, migrates it to the scheduled task and removes the obsolete registry entry.
    /// Always reflects the actual scheduled task registration state.
    /// </summary>
    public static bool IsAutoStartEnabled()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe))
            return false;

        var taskRegistered = QueryScheduledTaskMatchesExe(currentExe);
        if (taskRegistered)
        {
            // Clean up any leftover legacy HKCU Run keys silently
            TryRemoveLegacyRunEntries();
            return true;
        }

        if (HasLegacyRunEntryForCurrentInstall(currentExe))
        {
            if (RegisterScheduledTask(currentExe, out _))
            {
                TryRemoveLegacyRunEntries();
                return QueryScheduledTaskMatchesExe(currentExe);
            }
        }

        return false;
    }

    public static void MigrateLegacyAutoStartIfNeeded()
    {
        try
        {
            _ = IsAutoStartEnabled();
        }
        catch
        {
            // Best-effort startup migration
        }
    }

    public static bool SetAutoStartEnabled(bool enabled, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "仅在 Windows 系统支持开机自启动";
            return false;
        }

        if (enabled)
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                error = "无法获取当前可执行文件路径";
                return false;
            }

            if (!RegisterScheduledTask(exePath, out error))
                return false;

            // Remove obsolete HKCU Run entries (ineffective under requireAdministrator UAC)
            TryRemoveLegacyRunEntries();
            return true;
        }
        else
        {
            var taskDeleted = DeleteScheduledTask(out error);
            TryRemoveLegacyRunEntries();
            return taskDeleted;
        }
    }

    public static string BuildAutoStartTaskXml(string exePath, string userId, string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            throw new ArgumentException("可执行文件路径不能为空", nameof(exePath));
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("用户标识不能为空", nameof(userId));

        var fullExe = Path.GetFullPath(exePath);
        var workDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? (Path.GetDirectoryName(fullExe) ?? Environment.CurrentDirectory)
            : Path.GetFullPath(workingDirectory);

        var commandValue = fullExe.Contains(' ') ? $"\"{fullExe}\"" : fullExe;

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(TaskNs + "Task",
                new XAttribute("version", "1.2"),
                new XElement(TaskNs + "RegistrationInfo",
                    new XElement(TaskNs + "Description", "ESNetauth_Pro 开机自启动（登录触发，最高权限）")
                ),
                new XElement(TaskNs + "Triggers",
                    new XElement(TaskNs + "LogonTrigger",
                        new XElement(TaskNs + "Enabled", "true"),
                        new XElement(TaskNs + "UserId", userId)
                    )
                ),
                new XElement(TaskNs + "Principals",
                    new XElement(TaskNs + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(TaskNs + "UserId", userId),
                        new XElement(TaskNs + "LogonType", "InteractiveToken"),
                        new XElement(TaskNs + "RunLevel", "HighestAvailable")
                    )
                ),
                new XElement(TaskNs + "Settings",
                    new XElement(TaskNs + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(TaskNs + "DisallowStartIfOnBatteries", "false"),
                    new XElement(TaskNs + "StopIfGoingOnBatteries", "false"),
                    new XElement(TaskNs + "AllowHardTerminate", "true"),
                    new XElement(TaskNs + "StartWhenAvailable", "false"),
                    new XElement(TaskNs + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(TaskNs + "IdleSettings",
                        new XElement(TaskNs + "StopOnIdleEnd", "false"),
                        new XElement(TaskNs + "RestartOnIdle", "false")
                    ),
                    new XElement(TaskNs + "AllowStartOnDemand", "true"),
                    new XElement(TaskNs + "Enabled", "true"),
                    new XElement(TaskNs + "Hidden", "false"),
                    new XElement(TaskNs + "RunOnlyIfIdle", "false"),
                    new XElement(TaskNs + "WakeToRun", "false"),
                    new XElement(TaskNs + "ExecutionTimeLimit", "PT0S"),
                    new XElement(TaskNs + "Priority", "7")
                ),
                new XElement(TaskNs + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(TaskNs + "Exec",
                        new XElement(TaskNs + "Command", commandValue),
                        new XElement(TaskNs + "WorkingDirectory", workDir)
                    )
                )
            )
        );

        var sb = new StringBuilder();
        using (var writer = XmlWriter.Create(sb, new XmlWriterSettings
        {
            Indent = true,
            Encoding = Encoding.Unicode,
            OmitXmlDeclaration = false
        }))
        {
            doc.Save(writer);
        }
        return sb.ToString();
    }

    public static bool ParseAutoStartTaskXmlMatchesExe(string? xml, string expectedExePath)
    {
        if (string.IsNullOrWhiteSpace(xml) || string.IsNullOrWhiteSpace(expectedExePath))
            return false;

        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null)
                return false;

            var ns = root.Name.Namespace;

            // Task must be enabled
            var enabledText = root.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value?.Trim();
            if (string.Equals(enabledText, "false", StringComparison.OrdinalIgnoreCase))
                return false;

            // Must have an active LogonTrigger
            var logonTriggers = root.Element(ns + "Triggers")?.Elements(ns + "LogonTrigger").ToList();
            if (logonTriggers is null || logonTriggers.Count == 0)
                return false;
            var hasEnabledLogonTrigger = logonTriggers.Any(t =>
                !string.Equals(t.Element(ns + "Enabled")?.Value?.Trim(), "false", StringComparison.OrdinalIgnoreCase));
            if (!hasEnabledLogonTrigger)
                return false;

            // Must run with HighestAvailable privileges
            var runLevel = root.Element(ns + "Principals")?
                .Elements(ns + "Principal")
                .Select(p => p.Element(ns + "RunLevel")?.Value?.Trim())
                .FirstOrDefault(v => !string.IsNullOrEmpty(v));
            if (!string.Equals(runLevel, "HighestAvailable", StringComparison.OrdinalIgnoreCase))
                return false;

            // Exec command must match expected executable path
            var command = root.Element(ns + "Actions")?
                .Elements(ns + "Exec")
                .Select(e => e.Element(ns + "Command")?.Value?.Trim())
                .FirstOrDefault(v => !string.IsNullOrEmpty(v));
            if (string.IsNullOrWhiteSpace(command))
                return false;

            var parsedExe = ExtractExecutablePath(command);
            if (string.IsNullOrWhiteSpace(parsedExe))
                return false;

            return PathsEqual(parsedExe, expectedExePath);
        }
        catch
        {
            return false;
        }
    }

    private static bool QueryScheduledTaskMatchesExe(string currentExe)
    {
        object? service = null;
        object? folder = null;
        object? task = null;
        try
        {
            service = CreateAndConnectTaskService();
            if (service is null)
                return false;

            folder = InvokeMethod(service, "GetFolder", @"\");
            if (folder is null)
                return false;

            try
            {
                task = InvokeMethod(folder, "GetTask", AutoStartTaskName);
            }
            catch (Exception ex) when (IsTaskNotFoundException(ex))
            {
                return false;
            }

            if (task is null)
                return false;

            var enabledObj = GetProperty(task, "Enabled");
            if (enabledObj is bool enabled && !enabled)
                return false;

            var xml = GetProperty(task, "Xml") as string;
            return ParseAutoStartTaskXmlMatchesExe(xml, currentExe);
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComObject(task);
            ReleaseComObject(folder);
            ReleaseComObject(service);
        }
    }

    private static bool RegisterScheduledTask(string exePath, out string? error)
    {
        error = null;
        object? service = null;
        object? folder = null;
        object? registered = null;
        try
        {
            var userId = GetCurrentUserSidOrAccount();
            var xml = BuildAutoStartTaskXml(exePath, userId);

            service = CreateAndConnectTaskService();
            if (service is null)
            {
                error = "无法连接 Windows 任务计划程序服务（Schedule.Service）";
                return false;
            }

            folder = InvokeMethod(service, "GetFolder", @"\");
            if (folder is null)
            {
                error = "无法打开任务计划程序根目录";
                return false;
            }

            registered = InvokeMethod(
                folder,
                "RegisterTask",
                AutoStartTaskName,
                xml,
                TaskCreateOrUpdate,
                null,
                null,
                TaskLogonInteractiveToken,
                null);

            return registered is not null;
        }
        catch (Exception ex)
        {
            var inner = UnwrapInvocationException(ex);
            if (inner is UnauthorizedAccessException ||
                (inner is COMException comEx && unchecked((uint)comEx.HResult) == 0x80070005))
            {
                error = "创建开机自启动计划任务需要管理员权限，请以管理员身份运行程序。";
            }
            else
            {
                error = $"创建计划任务失败：{inner.Message}";
            }
            return false;
        }
        finally
        {
            ReleaseComObject(registered);
            ReleaseComObject(folder);
            ReleaseComObject(service);
        }
    }

    private static bool DeleteScheduledTask(out string? error)
    {
        error = null;
        object? service = null;
        object? folder = null;
        try
        {
            service = CreateAndConnectTaskService();
            if (service is null)
            {
                error = "无法连接 Windows 任务计划程序服务（Schedule.Service）";
                return false;
            }

            folder = InvokeMethod(service, "GetFolder", @"\");
            if (folder is null)
            {
                error = "无法打开任务计划程序根目录";
                return false;
            }

            try
            {
                _ = InvokeMethod(folder, "DeleteTask", AutoStartTaskName, 0);
            }
            catch (Exception ex) when (IsTaskNotFoundException(ex))
            {
                // Already absent -> success
            }

            return true;
        }
        catch (Exception ex)
        {
            var inner = UnwrapInvocationException(ex);
            if (inner is UnauthorizedAccessException ||
                (inner is COMException comEx && unchecked((uint)comEx.HResult) == 0x80070005))
            {
                error = "删除开机自启动计划任务需要管理员权限，请以管理员身份运行程序。";
            }
            else
            {
                error = $"删除计划任务失败：{inner.Message}";
            }
            return false;
        }
        finally
        {
            ReleaseComObject(folder);
            ReleaseComObject(service);
        }
    }

    private static object? CreateAndConnectTaskService()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var type = Type.GetTypeFromProgID("Schedule.Service");
        if (type is null)
            return null;
        var service = Activator.CreateInstance(type);
        if (service is null)
            return null;
        InvokeMethod(service, "Connect");
        return service;
    }

    private static object? InvokeMethod(object target, string methodName, params object?[] args)
        => target.GetType().InvokeMember(methodName, BindingFlags.InvokeMethod, null, target, args);

    private static object? GetProperty(object target, string propName)
        => target.GetType().InvokeMember(propName, BindingFlags.GetProperty, null, target, null);

    private static Exception UnwrapInvocationException(Exception ex)
        => ex is TargetInvocationException tie && tie.InnerException is not null
            ? tie.InnerException
            : ex;

    private static bool IsTaskNotFoundException(Exception ex)
    {
        var inner = UnwrapInvocationException(ex);
        if (inner is FileNotFoundException or DirectoryNotFoundException)
            return true;
        if (inner is COMException comEx)
        {
            var hr = unchecked((uint)comEx.HResult);
            return hr is 0x80070002 or 0x80070003; // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
        }
        return false;
    }

    private static void ReleaseComObject(object? obj)
    {
        if (obj is not null && OperatingSystem.IsWindows() && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); }
            catch { /* ignore */ }
        }
    }

    private static string GetCurrentUserSidOrAccount()
    {
        if (OperatingSystem.IsWindows() && TryGetCurrentUserSid(out var sid) && !string.IsNullOrWhiteSpace(sid))
            return sid;

        var domain = Environment.UserDomainName;
        var user = Environment.UserName;
        return string.IsNullOrWhiteSpace(domain) ? user : $@"{domain}\{user}";
    }

    private static bool TryGetCurrentUserSid(out string sidString)
    {
        sidString = string.Empty;
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var tokenHandle))
            return false;

        try
        {
            _ = GetTokenInformation(tokenHandle, TokenInformationClassUser, IntPtr.Zero, 0, out var needed);
            if (needed == 0 || needed > 65536)
                return false;

            var buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!GetTokenInformation(tokenHandle, TokenInformationClassUser, buf, needed, out _))
                    return false;

                var sidPtr = Marshal.ReadIntPtr(buf);
                if (sidPtr == IntPtr.Zero)
                    return false;

                if (!ConvertSidToStringSidW(sidPtr, out var strPtr) || strPtr == IntPtr.Zero)
                    return false;

                try
                {
                    sidString = Marshal.PtrToStringUni(strPtr) ?? string.Empty;
                    return !string.IsNullOrWhiteSpace(sidString);
                }
                finally
                {
                    _ = LocalFree(strPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            _ = CloseHandle(tokenHandle);
        }
    }

    private static bool HasLegacyRunEntryForCurrentInstall(string currentExe)
    {
        var rc = RegOpenKeyExW(HkeyCurrentUser, RunSubKey, 0, KeyQueryValue, out var hKey);
        if (rc != 0 || hKey == IntPtr.Zero)
            return false;

        try
        {
            return QueryRunValueMatchesInstall(hKey, RunValueName, currentExe) ||
                   QueryRunValueMatchesInstall(hKey, LegacyRunValueName, currentExe);
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    private static void TryRemoveLegacyRunEntries()
    {
        var rc = RegOpenKeyExW(HkeyCurrentUser, RunSubKey, 0, KeySetValue | KeyQueryValue, out var hKey);
        if (rc != 0 || hKey == IntPtr.Zero)
            return;

        try
        {
            _ = RegDeleteValueW(hKey, RunValueName);
            _ = RegDeleteValueW(hKey, LegacyRunValueName);
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    private static bool QueryRunValueMatchesInstall(IntPtr hKey, string valueName, string currentExe)
    {
        uint type = 0;
        uint cbData = 0;
        var q = RegQueryValueExW(hKey, valueName, IntPtr.Zero, ref type, null, ref cbData);
        if (q != 0 || (type != RegSz && type != RegExpandSz) || cbData <= sizeof(char) || cbData > 65536)
            return false;

        var buffer = new byte[cbData];
        q = RegQueryValueExW(hKey, valueName, IntPtr.Zero, ref type, buffer, ref cbData);
        if (q != 0 || cbData <= sizeof(char))
            return false;

        var rawValue = Encoding.Unicode.GetString(buffer, 0, (int)cbData).TrimEnd('\0').Trim();
        if (string.IsNullOrWhiteSpace(rawValue))
            return false;

        var regExe = ExtractExecutablePath(rawValue);
        if (string.IsNullOrWhiteSpace(regExe))
            return false;

        if (PathsEqual(regExe, currentExe))
            return true;

        // Also match legacy ESNetauth_Pro_Gui.exe in the same installation directory for clean migration
        try
        {
            var curDir = Path.GetDirectoryName(Path.GetFullPath(currentExe));
            var regDir = Path.GetDirectoryName(Path.GetFullPath(regExe));
            var regName = Path.GetFileName(regExe);
            if (!string.IsNullOrEmpty(curDir) &&
                string.Equals(curDir, regDir, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(regName, "ESNetauth_Pro.exe", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(regName, "ESNetauth_Pro_Gui.exe", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        catch
        {
            // Ignore malformed registry path
        }

        return false;
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string ExtractExecutablePath(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 1 ? trimmed[1..endQuote] : trimmed.Trim('"');
        }

        var firstSpace = trimmed.IndexOf(' ');
        if (firstSpace <= 0)
            return trimmed;

        // If unquoted path contains spaces (e.g. C:\Program Files\...\app.exe), check .exe boundary
        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
            return trimmed[..(exeIdx + 4)];

        return trimmed[..firstSpace];
    }

    private static IEnumerable<string> GetCandidatePaths()
    {
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
            yield return Path.Combine(baseDir, SettingsFileName);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            yield return Path.Combine(localAppData, "ESNetauth_Pro", SettingsFileName);
    }

    private static readonly IntPtr HkeyCurrentUser = new(unchecked((int)0x80000001));
    private const uint KeyQueryValue = 0x0001;
    private const uint KeySetValue = 0x0002;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;
    private const uint TokenQuery = 0x0008;
    private const int TokenInformationClassUser = 1;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(IntPtr pSid, out IntPtr ptrSid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        ref uint lpType,
        byte[]? lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValueW(IntPtr hKey, string lpValueName);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);
}
