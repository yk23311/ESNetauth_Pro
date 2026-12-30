using System.Collections;
using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using static ESNetauthPro.Gui.Services.WindowsHotspotPlatform;

namespace ESNetauthPro.Gui.Services;

internal interface IHotspotSharing
{
    bool Pending { get; }
    void Restore();
}

internal sealed record SharingBinding(Guid Previous, Guid Private, Guid Tun)
{
    public bool Valid => Previous != Guid.Empty && Private != Guid.Empty && Tun != Guid.Empty &&
                         Previous != Private && Previous != Tun && Private != Tun;
}

internal interface ISharingJournal
{
    bool Pending { get; }
    SharingBinding Load();
    void Clear();
}

internal interface ISharingConnections
{
    SharingState Inspect();
    void EnablePublic(Guid target, Action<SharingState> confirm);
}

internal sealed record SharingState(Adapter[] Adapters, Guid[] Connections, Guid[] Public,
    Guid[] Private, bool HasMappings = false)
{
    private static bool TunCandidate(Adapter adapter) =>
        adapter.Name.Equals(GatewayPlan.Device, StringComparison.OrdinalIgnoreCase);

    // These subnets identify a previous version's adapter during explicit recovery only.
    private static readonly string[] PreviousAddresses = ["198.19.254.1", "198.19.253.1", "198.19.192.1",
        "198.19.128.1", "198.19.64.1", "198.19.32.1", "198.19.16.1", "198.19.1.1"];

    // A disabled or renamed interface, or one still waiting for IPv4, can
    // disappear from Adapters while retaining its identity in Windows.
    public IReadOnlySet<Guid>? AllInterfaceIds { get; init; }
    public bool TunGone(Guid id) => AllInterfaceIds is { Count: > 0 } all && !all.Contains(id) &&
        Adapters.All(a => all.Contains(a.Id) && !TunCandidate(a));

    // Require a driver-identified hotspot, the ICS private binding and a unique subnet.
    public HotspotNetwork? Hotspot => WindowsHotspotPlatform.Select(Adapters, new(Public,Private)).Network;

    public Guid? Tun
    {
        get
        {
            var matches = Adapters.Where(TunCandidate).ToArray();
            if (matches is not [var tun] || tun.HasGateway || tun.PrefixLength != 30 ||
                !PreviousAddresses.Contains(tun.Address.ToString()) ||
                Adapters.Any(a => a.Id != tun.Id && Overlaps(tun.Address,30,a.Address,a.PrefixLength)) ||
                !Connections.Contains(tun.Id)) return null;
            // Wintun's device description may include the caller's tunnel type.
            return new[] { "Wintun", "sing-tun", "mihomo", "Clash", "Meta Tunnel" }
                .Any(s => tun.Description.Contains(s, StringComparison.OrdinalIgnoreCase)) ? tun.Id : null;
        }
    }

    public bool MatchesPrivate(Guid id) => Private is [var current] && current == id &&
        Connections.Contains(id) && Guid.TryParse(Hotspot?.Id, out var hotspot) && hotspot == id;

    public bool IsPublic(Guid id) => Public is [var current] && current == id;

    public bool HasUplink(Guid id) => Connections.Contains(id) && Adapters.Any(a => a.Id == id);
}

// The controller serializes these calls on a worker. Neither construction nor
// Pending activates HNetShare. A journal from a prior run needs explicit recovery.
internal sealed class HotspotSharing(ISharingConnections connections, ISharingJournal journal,
    TimeProvider clock, Action wait) : IHotspotSharing
{
    private const int VerificationAttempts = 10;

    internal HotspotSharing() : this(new WindowsSharingConnections(), new SharingJournal(),
        TimeProvider.System, () => Thread.Sleep(150)) { }

    public bool Pending => journal.Pending;

    public void Restore()
    {
        if (!Pending) return;
        try { RestoreCore(journal.Load()); }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("无法恢复 Windows 共享，请检查热点和原上行网卡。",ex);
        }
    }

    private void RestoreCore(SharingBinding saved)
    {
        if (!saved.Valid)
            throw new InvalidOperationException("热点共享恢复记录无效，未更改网络。");
        var started = clock.GetTimestamp();
        bool Restored(SharingState state) => state.IsPublic(saved.Previous) && state.MatchesPrivate(saved.Private);
        var current = InspectInTime(started);
        // After a failed call or restart, the old pair can still be visible
        // while the PUBLIC switch is propagating. Keep the journal through a
        // full observation window, including retries after an interrupted read.
        for (int i = 1; i < VerificationAttempts; i++)
        {
            if (!Restored(current)) break;
            wait();
            current = InspectInTime(started);
        }
        if (!Restored(current))
        {
            void RequireOwnership(SharingState state)
            {
                // A terminated kernel can leave just the original private role.
                // A missing public role with a live TUN can be an intentional
                // edit. Never try to replace that edit.
                bool gone = state.TunGone(saved.Tun);
                bool absent = gone && !state.Connections.Contains(saved.Tun);
                bool ours = state.IsPublic(saved.Tun) && (state.Tun == saved.Tun || gone);
                bool interrupted = state.Public.Length == 0 && absent;
                if ((!ours && !interrupted) || state.HasMappings || !state.HasUplink(saved.Previous) ||
                    !state.MatchesPrivate(saved.Private))
                    throw new InvalidOperationException("共享配置已变化或原网卡不可用，未覆盖当前设置。请手动核对后重试恢复。");
                CheckTime(started);
            }
            RequireOwnership(current);
            connections.EnablePublic(saved.Previous, RequireOwnership);
            Verify(Restored, started);
        }
        journal.Clear();
    }

    // No detached writes on timeout. A COM call may block, so check again on
    // return, including immediately before requesting restoration.
    private void CheckTime(long started)
    {
        if (clock.GetElapsedTime(started) >= TimeSpan.FromSeconds(8))
            throw new InvalidOperationException("Windows 共享操作超时。");
    }

    private SharingState InspectInTime(long started)
    {
        CheckTime(started);
        var state = connections.Inspect();
        CheckTime(started);
        return state;
    }

    private void Verify(Func<SharingState, bool> matches, long started)
    {
        int count = 0;
        for (int i = 0; i < VerificationAttempts; i++)
        {
            if (i > 0) wait();
            count = matches(InspectInTime(started)) ? count + 1 : 0;
            if (count >= 3) return;
        }
        throw new InvalidOperationException("无法确认 Windows 已完成共享切换。");
    }
}

internal sealed class WindowsSharingConnections : ISharingConnections
{
    public SharingState Inspect() => Read(null, null);

    public void EnablePublic(Guid target, Action<SharingState> confirm) => Read(target, confirm);

    private static SharingState Read(Guid? target, Action<SharingState>? confirm)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("仅支持 Windows 移动热点。");

        object? manager = null, all = null, destination = null;
        IEnumerator? enumerator = null;
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.HNetShare", throwOnError: true)!;
            manager = Activator.CreateInstance(type) ?? throw new COMException();
            if (Property(manager, "SharingInstalled") is not true)
                throw new InvalidOperationException("Windows Internet 连接共享不可用。");
            all = Property(manager, "EnumEveryConnection");
            enumerator = ((IEnumerable)all).GetEnumerator();
            var ids = new HashSet<Guid>();
            var upstream = new List<Guid>();
            var downstream = new List<Guid>();
            bool hasMappings = false;
            while (enumerator.MoveNext())
            {
                object? connection = enumerator.Current, config = null, props = null;
                try
                {
                    props = Property(manager, "NetConnectionProps", connection);
                    var id = Guid.Parse((string)Property(props, "Guid"));
                    if (id == Guid.Empty || !ids.Add(id))
                        throw new InvalidOperationException("Windows 共享连接标识无效或重复。");
                    config = Property(manager, "INetSharingConfigurationForINetConnection", connection);
                    if ((bool)Property(config, "SharingEnabled"))
                    {
                        switch (Convert.ToInt32(Property(config, "SharingConnectionType")))
                        {
                            case 0:
                                upstream.Add(id);
                                if (confirm != null) hasMappings |= HasMappings(config);
                                break;
                            case 1: downstream.Add(id); break;
                            default: throw new InvalidOperationException("Windows 共享角色未知。");
                        }
                    }
                    if (id == target)
                    {
                        destination = config;
                        config = null;
                    }
                }
                finally
                {
                    Release(config);
                    Release(props);
                    Release(connection);
                }
            }
            if (ids.Count != Convert.ToInt32(Property(all, "Count")))
                throw new InvalidOperationException("Windows 共享连接列表已变化。");
            var state = new SharingState(ReadActiveAddresses().ToArray(), ids.ToArray(),
                upstream.ToArray(), downstream.ToArray(), hasMappings)
            {
                AllInterfaceIds = ReadInterfaceIds()
            };
            if (confirm != null)
            {
                if (destination == null) throw new InvalidOperationException("找不到待共享的上行网卡。");
                confirm(state);
                // PUBLIC is exclusive. Let ICS hand it over, never explicitly
                // disable a connection or rewrite the hotspot's PRIVATE role.
                destination.GetType().InvokeMember("EnableSharing", BindingFlags.InvokeMethod,
                    null, destination, [0]);
            }
            return state;
        }
        finally
        {
            Release(destination);
            Release(enumerator);
            Release(all);
            Release(manager);
        }
    }

    private static IReadOnlySet<Guid>? ReadInterfaceIds()
    {
        var ids = new HashSet<Guid>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!Guid.TryParse(nic.Id, out var id) || id == Guid.Empty) return null;
            ids.Add(id);
        }
        return ids;
    }

    [SupportedOSPlatform("windows")]
    private static bool HasMappings(object config)
    {
        object? mappings = null;
        try
        {
            // ICSSC_DEFAULT. Only an explicit zero proves this collection empty.
            mappings = Property(config, "EnumPortMappings", 0);
            return Property(mappings, "Count") is not 0;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法核对当前 ICS 端口映射，未更改共享。", ex);
        }
        finally { Release(mappings); }
    }
}

// LocalAppData is writable by an unelevated process. Verify the original admin
// owner and protected DACL on the *open handle* of the old journal, and keep
// that handle exclusive through recovery. A path alone never authorizes a write.
internal sealed class SharingJournal : ISharingJournal
{
    private const int Length = 8 + 3 * 16;
    private static ReadOnlySpan<byte> Header => "ESNIcs01"u8;
    private FileStream? _stream;

    private static string? PathName
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.IsPathFullyQualified(local) ? Path.Combine(local, "ESNetauthPro", "hotspot-sharing.v1") : null;
        }
    }

    public bool Pending => _stream != null || (OperatingSystem.IsWindows() && File.Exists(PathName));

    public SharingBinding Load()
    {
        _stream ??= Open();
        Span<byte> bytes = stackalloc byte[Length];
        if (_stream.Length != Length)
            throw new InvalidOperationException("热点共享恢复记录长度无效。");
        _stream.Position = 0;
        _stream.ReadExactly(bytes);
        if (!bytes[..8].SequenceEqual(Header))
            throw new InvalidOperationException("无法识别热点共享恢复记录。");
        return new(new Guid(bytes[8..24]), new Guid(bytes[24..40]), new Guid(bytes[40..]));
    }

    private static FileStream Open()
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("仅支持 Windows 移动热点。");
        var file = new FileInfo(PathName ?? throw new InvalidOperationException("无法确认用户的本地应用数据目录。"));
        var directory = file.Directory!;
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("热点共享记录不能使用重定向路径。");

        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var acl = new FileSecurity();
        acl.SetOwner(admins);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
        const FileSystemRights access = FileSystemRights.Read |
                                         FileSystemRights.Delete | FileSystemRights.Synchronize;
        var stream = file.Create(FileMode.Open, access,
            FileShare.None, 4096, FileOptions.None, acl);
        try
        {
            var actual = stream.GetAccessControl();
            var rules = actual.GetAccessRules(true, true, typeof(SecurityIdentifier));
            if (!admins.Equals(actual.GetOwner(typeof(SecurityIdentifier))) || !actual.AreAccessRulesProtected ||
                rules.Count != 1 || rules[0] is not FileSystemAccessRule rule ||
                !admins.Equals(rule.IdentityReference) || rule.AccessControlType != AccessControlType.Allow ||
                rule.FileSystemRights != FileSystemRights.FullControl)
                throw new InvalidOperationException("热点共享恢复记录的所有者或权限不可信，未更改网络。");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Clear()
    {
        if (_stream == null) return;
        // FileDispositionInfo applies to the validated file, even if its parent
        // directory was moved. Never delete an elevated path after unlocking it.
        byte delete = 1;
        if (!SetFileInformationByHandle(_stream.SafeFileHandle, 4, ref delete, 1))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        _stream.Dispose();
        _stream = null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
        ref byte information, uint size);
}
