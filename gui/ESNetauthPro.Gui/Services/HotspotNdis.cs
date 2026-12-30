using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ESNetauthPro.Gui.Services;

// Windows Packet Filter 3.x, standard x64 build. ABI references:
// https://github.com/wiresock/ndisapi/blob/master/include/Common.h
// https://github.com/wiresock/ndisapi/blob/master/ndisapi/ndisapi.cpp
// Never install a service, change the global filter table, flush a queue or
// request the transmit path. Only the identified AP's ingress is redirected.
internal sealed class HotspotNdis : IHotspotPort
{
    internal const int Capacity = 1514;
    private const int Header = 52; // x64 LIST_ENTRY union + 9 DWORDs (pack 1)
    private const int MaxAdapters = 32, NameSize = 256;
    private const int Handles = 4 + MaxAdapters * NameSize;
    private const int Media = Handles + MaxAdapters * 8;
    private const int Addresses = Media + MaxAdapters * 4;
    private const int Mtus = Addresses + MaxAdapters * 6;
    private const int ListSize = Mtus + MaxAdapters * 2;
    private const uint ReceiveOnly = 2;

    // CTL_CODE(0x8300, 0x830 + function, METHOD_BUFFERED, FILE_ANY_ACCESS).
    private const uint Version = 0x830020c0, Adapters = Version + 4, ToAdapter = Version + 8,
        ToWindows = Version + 12, Receive = Version + 16, SetMode = Version + 20,
        SetEvent = Version + 28, QueueSize = Version + 48, GetMode = Version + 52,
        FilterCount = Version + 64;

    internal interface IDevice : IDisposable
    {
        int Control(uint code, byte[]? input, byte[]? output);
    }

    private readonly IDevice _device;
    private readonly Guid _id;
    private readonly byte[] _mac;
    private readonly object _gate = new();
    private readonly AutoResetEvent _ready = new(false);
    private readonly byte[] _adapter = new byte[8], _depth = new byte[4];
    private readonly byte[] _request = new byte[16];
    // The driver dereferences ETH_REQUEST.EthPacket.Buffer. Allocate for the
    // larger jumbo ABI too, but accept only the supported standard MTU.
    private readonly byte[] _rx = GC.AllocateArray<byte>(Header + 9014, pinned: true);
    private readonly byte[] _tx = GC.AllocateArray<byte>(Header + 9014, pinned: true);
    private ulong _target;
    private long _checkedAt;
    private bool _subscribed, _closed;
    private uint _remaining;
    private int _reader;
    private byte[]? _last;

    private HotspotNdis(Guid id, byte[] mac, IDevice device)
        => (_id, _mac, _device) = (id, mac.ToArray(), device);

    internal static HotspotNdis Open(Guid id, byte[] mac)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new InvalidOperationException("热点入口需要 Windows x64。");
        return Open(id, mac, new WindowsDevice());
    }

    internal static HotspotNdis Open(Guid id, byte[] mac, IDevice device)
    {
        var source = new HotspotNdis(id, mac, device);
        try { source.Start(); return source; }
        catch { source.Dispose(); throw; }
    }

    // A registry entry alone cannot distinguish a live driver from a pending reboot.
    // This probe never requests an adapter handle, changes a filter or subscribes to traffic.
    internal static void CheckAvailable()
    {
        using var device = new WindowsDevice();
        CheckAvailable(device);
    }

    internal static void CheckAvailable(IDevice device)
    {
        var version = BitConverter.GetBytes(uint.MaxValue);
        if (device.Control(Version, version, version) != 0 || ReadUInt32LittleEndian(version) is 0 or uint.MaxValue)
            throw new InvalidOperationException("热点驱动尚未就绪，请检查 Windows Packet Filter 安装状态。");
        var count = BitConverter.GetBytes(uint.MaxValue);
        if (device.Control(FilterCount, null, count) != 0 || ReadUInt32LittleEndian(count) != 0)
            throw new InvalidOperationException("热点驱动忙或已有过滤规则，未更改现有设置。");
    }

    private void Start()
    {
        if (_id == Guid.Empty || !IsUnicast(_mac))
            throw new InvalidOperationException("无法确认热点网卡的标识或物理地址。");
        byte[] version = BitConverter.GetBytes(uint.MaxValue);
        Request(Version, version, version);
        if (ReadUInt32LittleEndian(version) is 0 or uint.MaxValue)
            throw new InvalidOperationException("请确认已安装官方 Windows Packet Filter x64 驱动。");
        _target = Identify();
        WriteUInt64LittleEndian(_adapter, _target);
        CheckFilters();
        if (ReadMode() != 0 || Depth() != 0)
            throw new InvalidOperationException("热点网卡已被其他过滤程序占用，未更改现有设置。");
        Subscribe(_ready.SafeWaitHandle.DangerousGetHandle());
        _subscribed = true;
        WriteMode(ReceiveOnly);
        CheckOwner();
    }

    private static bool IsUnicast(ReadOnlySpan<byte> address) =>
        address.Length == 6 && (address[0] & 1) == 0 && address.ContainsAnyExcept((byte)0);

    private ulong Identify()
    {
        var list = new byte[ListSize];
        Request(Adapters, list, list);
        uint count = ReadUInt32LittleEndian(list);
        if (count is 0 or > MaxAdapters)
            throw new InvalidOperationException("Windows Packet Filter 驱动未返回有效网卡列表。");
        ulong selected = 0;
        var seen = new HashSet<ulong>();
        for (int i = 0; i < count; i++)
        {
            ulong handle = ReadUInt64LittleEndian(list.AsSpan(Handles + i * 8));
            if (handle is 0 or ulong.MaxValue || !seen.Add(handle))
                throw new InvalidOperationException("驱动返回的网卡标识无效或重复。");
            var bytes = list.AsSpan(4 + i * NameSize, NameSize);
            int end = bytes.IndexOf((byte)0);
            if (end < 0) continue;
            var name = Encoding.ASCII.GetString(bytes[..end]);
            const string prefix = @"\Device\";
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) name = name[prefix.Length..];
            if (!name.Equals(_id.ToString("B"), StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(_id.ToString("D"), StringComparison.OrdinalIgnoreCase)) continue;
            if (selected != 0 || !list.AsSpan(Addresses + i * 6, 6).SequenceEqual(_mac))
                throw new InvalidOperationException("热点网卡标识与物理地址不唯一或不匹配。");
            if (ReadUInt32LittleEndian(list.AsSpan(Media + i * 4)) != 0 ||
                ReadUInt16LittleEndian(list.AsSpan(Mtus + i * 2)) is < 576 or > 1500)
                throw new InvalidOperationException("热点网卡需要以太网帧格式及最大 1500 字节的 MTU。");
            selected = handle;
        }
        return selected != 0 ? selected : throw new InvalidOperationException(
            "Windows Packet Filter 未绑定当前移动热点网卡，请检查驱动兼容性。");
    }

    private void CheckFilters()
    {
        var count = BitConverter.GetBytes(uint.MaxValue);
        Request(FilterCount, null, count);
        if (ReadUInt32LittleEndian(count) != 0)
            throw new InvalidOperationException("Windows Packet Filter 已有过滤规则，未覆盖其他程序的设置。");
    }

    private void CheckOwner()
    {
        if (Identify() != _target || ReadMode() != ReceiveOnly)
            throw new InvalidOperationException("热点入口已更换或被其他程序接管。");
        CheckFilters();
        _checkedAt = Environment.TickCount64;
    }

    private void CheckActive()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (Environment.TickCount64 - _checkedAt >= 1000) CheckOwner();
    }

    private uint ReadMode()
    {
        var mode = new byte[12];
        WriteUInt64LittleEndian(mode, _target);
        WriteUInt32LittleEndian(mode.AsSpan(8), uint.MaxValue);
        Request(GetMode, mode, mode);
        return ReadUInt32LittleEndian(mode.AsSpan(8));
    }

    private void WriteMode(uint value)
    {
        var mode = new byte[12];
        WriteUInt64LittleEndian(mode, _target);
        WriteUInt32LittleEndian(mode.AsSpan(8), value);
        Request(SetMode, mode, null);
    }

    private void Subscribe(nint handle)
    {
        var data = new byte[16];
        WriteUInt64LittleEndian(data, _target);
        WriteInt64LittleEndian(data.AsSpan(8), handle);
        Request(SetEvent, data, null);
    }

    private uint Depth()
    {
        Request(QueueSize, _adapter, _depth);
        return ReadUInt32LittleEndian(_depth);
    }

    // One reader. Wait outside the gate so replies can be sent immediately.
    public int Read(byte[] frame)
    {
        lock (_gate)
        {
            CheckActive();
            if (frame.Length < Capacity || (_reader != 0 && _reader != Environment.CurrentManagedThreadId))
                throw new InvalidOperationException("热点接收缓冲区或读取线程无效。");
            _reader = Environment.CurrentManagedThreadId;
            _last = null;
            if (_remaining != 0 || (_remaining = Depth()) != 0) return ReadOne(frame);
        }
        _ready.WaitOne(50);
        lock (_gate)
        {
            CheckActive();
            return (_remaining = Depth()) == 0 ? 0 : ReadOne(frame);
        }
    }

    private int ReadOne(byte[] frame)
    {
        _rx.AsSpan(0, Header).Clear();
        Packet(Receive, _rx);
        _remaining--;
        int size = ReadInt32LittleEndian(_rx.AsSpan(20));
        if (size is < 14 or > Capacity || ReadUInt32LittleEndian(_rx.AsSpan(16)) != ReceiveOnly)
            throw new InvalidOperationException("热点驱动返回的帧方向或长度无效。");
        _rx.AsSpan(Header, size).CopyTo(frame);
        _last = frame;
        return size;
    }

    // Return exactly the last received frame, preserving the driver's original
    // metadata (including 802.1Q). Never inject caller-supplied data into TCP/IP.
    public void Pass(byte[] frame, int length)
    {
        lock (_gate)
        {
            CheckActive();
            if (_reader != Environment.CurrentManagedThreadId || _last == null ||
                !ReferenceEquals(_last, frame) || ReadInt32LittleEndian(_rx.AsSpan(20)) != length)
                throw new InvalidOperationException("不能重复或跨线程交还热点帧。");
            _last = null;
            Packet(ToWindows, _rx);
        }
    }

    public void Send(byte[] frame, int length)
    {
        lock (_gate)
        {
            CheckActive();
            if (length is < 14 or > Capacity || length > frame.Length ||
                !IsUnicast(frame.AsSpan(0, 6)) || frame.AsSpan(0, 6).SequenceEqual(_mac) ||
                !frame.AsSpan(6, 6).SequenceEqual(_mac))
                throw new InvalidOperationException("热点返回帧的长度或地址不匹配。");
            WriteUInt32LittleEndian(_tx.AsSpan(16), 1);
            WriteInt32LittleEndian(_tx.AsSpan(20), length);
            frame.AsSpan(0, length).CopyTo(_tx.AsSpan(Header));
            Packet(ToAdapter, _tx);
        }
    }

    private void Packet(uint operation, byte[] pinned)
    {
        WriteUInt64LittleEndian(_request, _target);
        WriteInt64LittleEndian(_request.AsSpan(8), Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0));
        Request(operation, _request, operation == Receive ? _request : null);
        GC.KeepAlive(pinned);
    }

    private void Request(uint code, byte[]? input, byte[]? output)
    {
        int error = _device.Control(code, input, output);
        if (error != 0) throw new InvalidOperationException(
            $"Windows Packet Filter 请求失败（操作 {((code - Version) / 4)}，Windows 错误 {error}）。");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            try
            {
                // Never reset an adapter taken over or replaced by another app.
                if (!_subscribed || Identify() != _target) return;
                var mode = ReadMode();
                if (mode != 0 && mode != ReceiveOnly) return;
                // Even a failed enable could have applied a partial change.
                try
                {
                    if (mode == ReceiveOnly)
                    {
                        WriteMode(0);
                        if (ReadMode() != 0)
                            throw new InvalidOperationException("无法确认热点入口已恢复，请检查过滤驱动。");
                    }
                }
                finally { Subscribe(0); }
            }
            finally
            {
                _device.Dispose();
                _ready.Set();
                _ready.Dispose();
            }
        }
    }

    private sealed class WindowsDevice : IDevice
    {
        private readonly SafeFileHandle _handle;

        public WindowsDevice()
        {
            // Open the already installed driver, never a local DOS-device alias
            // or a DLL from the search path. No sharing with other readers/writers.
            _handle = CreateFileW(@"\\?\GLOBALROOT\Device\NDISRD", 0xc0000000, 0, 0, 3, 0, 0);
            if (!_handle.IsInvalid) return;
            int error = Marshal.GetLastPInvokeError();
            _handle.Dispose();
            throw new InvalidOperationException(error switch {
                2 or 3 => "热点驱动尚未就绪。若刚安装，请稍后重试或在方便时重启电脑。",
                32 => "Windows Packet Filter 正被其他程序使用，请稍后重试。",
                _ => $"无法打开 Windows Packet Filter x64 驱动（Windows 错误 {error}），请检查驱动和权限。"
            });
        }

        public int Control(uint code, byte[]? input, byte[]? output)
        {
            bool ok = DeviceIoControl(_handle, code, input, input?.Length ?? 0,
                output, output?.Length ?? 0, out _, 0);
            if (ok) return 0;
            int error = Marshal.GetLastPInvokeError();
            return error == 0 ? 31 : error; // ERROR_GEN_FAILURE
        }

        public void Dispose() => _handle.Dispose();

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
            nint security, uint disposition, uint flags, nint template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code,
            [In] byte[]? input, int inLength, [Out] byte[]? output, int outLength,
            out uint returned, nint overlapped);
    }
}
