using System.Collections;
using System.ComponentModel;
using System.Net;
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
    void Attach(HotspotNetwork network, string expectedAddress = GatewayPlan.Address);
    bool IsAttached(HotspotNetwork network);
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
    void Save(SharingBinding value);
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

    public bool HasAddress(Guid id, string address) =>
        Adapters.Any(a => a.Id == id && a.Address.ToString() == address);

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
                !HotspotWorker.Candidates.Contains(tun.Address.ToString()) ||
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

    public SharingBinding Plan(HotspotNetwork requested)
    {
        if (HasMappings)
            throw new InvalidOperationException("原共享连接存在端口映射，已取消切换。");
        if (Hotspot != requested || !Guid.TryParse(requested.Id, out var ap) || !MatchesPrivate(ap))
            throw new InvalidOperationException("无法唯一确认移动热点及其 ICS 私网连接。请确认 Windows 移动热点已开启。");
        if (Tun is not { } tun)
            throw new InvalidOperationException("无法确认专用热点 TUN 网卡及其地址。");
        if (Public is not [var previous] || !HasUplink(previous) ||
            !new SharingBinding(previous, ap, tun).Valid)
            throw new InvalidOperationException("无法确定可恢复的原共享来源，已取消切换。");
        return new(previous, ap, tun);
    }
}

// The controller serializes these calls on a worker. Neither construction nor
// Pending activates HNetShare. A journal from a prior run needs explicit recovery.
internal sealed class HotspotSharing(ISharingConnections connections, ISharingJournal journal,
    TimeProvider clock, Action wait) : IHotspotSharing
{
    private const int VerificationAttempts = 10;
    private SharingBinding? _attached;
    private string _expectedAddress = GatewayPlan.Address;

    internal HotspotSharing() : this(new WindowsSharingConnections(), new SharingJournal(),
        TimeProvider.System, () => Thread.Sleep(150)) { }

    public bool Pending => journal.Pending;

    public void Attach(HotspotNetwork network, string expectedAddress = GatewayPlan.Address)
    {
        if (Pending) throw new InvalidOperationException("有未恢复的热点共享记录，请先恢复原共享。");
        var started = clock.GetTimestamp();
        var saved = Run(() => Prepare(network, started, expectedAddress), "无法读取 Windows 共享配置。");
        Run(() => journal.Save(saved), "无法安全保存原共享配置，未切换热点。");
        bool attempted = false;
        try
        {
            connections.EnablePublic(saved.Tun, state =>
            {
                if (state.Plan(network) != saved || !state.HasAddress(saved.Tun, expectedAddress))
                    throw new InvalidOperationException("共享配置已变化，已取消切换。");
                CheckTime(started);
                attempted = true;
            });
            _expectedAddress = expectedAddress;
            Verify(state => Attached(state, saved, network), started);
            _attached = saved;
        }
        catch (Exception failure)
        {
            try
            {
                if (attempted) RestoreCore(saved, rollback: true);
                else journal.Clear();
            }
            catch (Exception recovery)
            {
                throw new InvalidOperationException("切换失败，原共享尚未确认恢复，请检查 Windows 移动热点后重试恢复。",
                    new AggregateException(failure, recovery));
            }
            if (!attempted && failure is InvalidOperationException) throw;
            throw new InvalidOperationException(attempted ? "切换失败，已恢复原共享。" : "无法核对 Windows 共享配置，未切换热点。", failure);
        }
    }

    private SharingBinding Prepare(HotspotNetwork network, long started, string expectedAddress)
    {
        // HNetShare registration may lag the worker's API and the IP address.
        // The original pair must stay unchanged throughout this read-only wait.
        var state = connections.Inspect();
        if (state.Public is [var previous] && state.Hotspot == network &&
            Guid.TryParse(network.Id, out var ap) && state.MatchesPrivate(ap))
        {
            for (int i = 0; state.Tun == null && i < 12; i++)
            {
                CheckTime(started);
                wait();
                state = connections.Inspect();
                if (!state.IsPublic(previous) || state.Hotspot != network || !state.MatchesPrivate(ap))
                    throw new InvalidOperationException("等待专用网卡注册时共享配置已变化，未切换热点。");
            }
        }
        CheckTime(started);
        var binding = state.Plan(network);
        if (!state.HasAddress(binding.Tun, expectedAddress))
            throw new InvalidOperationException("专用网卡地址与热点进程不一致，未切换共享源。");
        return binding;
    }

    private bool Attached(SharingState state, SharingBinding saved, HotspotNetwork network) =>
        state.IsPublic(saved.Tun) && state.Tun == saved.Tun && state.MatchesPrivate(saved.Private) &&
        state.Hotspot == network && state.HasAddress(saved.Tun, _expectedAddress);

    public bool IsAttached(HotspotNetwork network) => _attached is { } saved &&
        Run(() => Attached(connections.Inspect(), saved, network), "无法复核热点共享状态。");

    public void Restore()
    {
        if (!Pending) return;
        Run(() => RestoreCore(journal.Load(), rollback: false), "无法恢复 Windows 共享，请检查热点和原上行网卡。");
    }

    private void RestoreCore(SharingBinding saved, bool rollback)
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
            bool switching = rollback && current.Public.Length == 0 && current.Tun == saved.Tun &&
                current.MatchesPrivate(saved.Private);
            if (!Restored(current) && !switching) break;
            wait();
            current = InspectInTime(started);
        }
        if (!Restored(current))
        {
            void RequireOwnership(SharingState state)
            {
                // A terminated kernel can leave just the original private role.
                // A missing public role with a live TUN can be an intentional
                // edit. Only repair that intermediate state during rollback.
                bool gone = state.TunGone(saved.Tun);
                bool absent = gone && !state.Connections.Contains(saved.Tun);
                bool ours = state.IsPublic(saved.Tun) && (state.Tun == saved.Tun || gone);
                bool interrupted = state.Public.Length == 0 && (absent || (rollback && state.Tun == saved.Tun));
                if ((!ours && !interrupted) || state.HasMappings || !state.HasUplink(saved.Previous) ||
                    !state.MatchesPrivate(saved.Private))
                    throw new InvalidOperationException("共享配置已变化或原网卡不可用，未覆盖当前设置。请手动核对后重试恢复。");
                CheckTime(started);
            }
            RequireOwnership(current);
            connections.EnablePublic(saved.Previous, RequireOwnership);
            Verify(Restored, started, consecutive: 3);
        }
        journal.Clear();
        _attached = null;
    }

    // No detached writes on timeout. A COM call may block, so check again on
    // return and roll back in the same serialized operation before relinquishing it.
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

    private void Verify(Func<SharingState, bool> matches, long started, int consecutive = 1)
    {
        int count = 0;
        for (int i = 0; i < VerificationAttempts; i++)
        {
            if (i > 0) wait();
            count = matches(InspectInTime(started)) ? count + 1 : 0;
            if (count >= consecutive) return;
        }
        throw new InvalidOperationException("无法确认 Windows 已完成共享切换。");
    }

    private static void Run(Action action, string error) => Run(() => { action(); return true; }, error);

    private static T Run<T>(Func<T> action, string error)
    {
        try { return action(); }
        catch (Exception ex) when (ex is not InvalidOperationException) { throw new InvalidOperationException(error, ex); }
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

// LocalAppData is writable by an unelevated process. Create with an explicit
// admin owner and protected DACL, verify both on the *open handle*, and keep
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

    public void Save(SharingBinding value)
    {
        if (_stream != null) throw new InvalidOperationException("上次共享尚未恢复。");
        Span<byte> bytes = stackalloc byte[Length];
        Header.CopyTo(bytes);
        value.Previous.TryWriteBytes(bytes[8..]);
        value.Private.TryWriteBytes(bytes[24..]);
        value.Tun.TryWriteBytes(bytes[40..]);
        _stream = Open(create: true);
        try
        {
            _stream.Write(bytes);
            _stream.Flush(flushToDisk: true);
            if (Load() != value) throw new IOException();
        }
        catch
        {
            Clear();
            throw;
        }
    }

    public SharingBinding Load()
    {
        _stream ??= Open(create: false);
        Span<byte> bytes = stackalloc byte[Length];
        if (_stream.Length != Length)
            throw new InvalidOperationException("热点共享恢复记录长度无效。");
        _stream.Position = 0;
        _stream.ReadExactly(bytes);
        if (!bytes[..8].SequenceEqual(Header))
            throw new InvalidOperationException("无法识别热点共享恢复记录。");
        return new(new Guid(bytes[8..24]), new Guid(bytes[24..40]), new Guid(bytes[40..]));
    }

    private static FileStream Open(bool create)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("仅支持 Windows 移动热点。");
        var file = new FileInfo(PathName ?? throw new InvalidOperationException("无法确认用户的本地应用数据目录。"));
        var directory = file.Directory!;
        if (create) directory.Create();
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            (!create && file.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidOperationException("热点共享记录不能使用重定向路径。");

        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var acl = new FileSecurity();
        acl.SetOwner(admins);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
        const FileSystemRights access = FileSystemRights.Read | FileSystemRights.Write |
                                         FileSystemRights.Delete | FileSystemRights.Synchronize;
        var stream = file.Create(create ? FileMode.CreateNew : FileMode.Open, access,
            FileShare.None, 4096, FileOptions.WriteThrough, acl);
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
