using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ESNetauthPro.Gui.Services;

internal sealed class IngressCleanupException() : InvalidOperationException(
    "未能确认热点网卡已恢复，请检查 Windows Packet Filter 驱动状态。");

internal interface IHotspotPort : IDisposable
{
    int Read(byte[] frame);
    void Pass(byte[] frame, int length);
    void Send(byte[] frame, int length);
}

internal interface IHotspotStack : IDisposable
{
    void Input(byte[] data, int length);
    int Output(byte[] data);
}

// Only instantiated by the isolated gateway worker. The existing core owns
// dialing, DNS, provider selection and policy. No socket is exposed to the LAN.
internal sealed class HotspotStack : IHotspotStack
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OpenStack(int mtu);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Feed([In] byte[] data,int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Poll([Out] byte[] data,int capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CloseStack();

    private readonly Feed _feed;
    private readonly Poll _poll;
    private readonly CloseStack _close;

    public HotspotStack(nint lib, int mtu)
    {
        T Load<T>(string suffix) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib,"mihomo_gateway_"+suffix));
        try
        {
            _feed=Load<Feed>("input");
            _poll=Load<Poll>("output");
            _close=Load<CloseStack>("close");
            if (Load<OpenStack>("open")(mtu)!=0)
                throw new InvalidOperationException("热点内存转发或 DNS 服务未就绪。");
        }
        catch (EntryPointNotFoundException)
        {
            throw new InvalidOperationException("热点内核与客户端版本不一致，请重新安装完整更新包。");
        }
    }

    public void Input(byte[] data, int length)
    {
        if (length<20 || length>data.Length || _feed(data,length)!=0)
            throw new InvalidOperationException("热点内存协议栈未能接收数据。");
    }
    public int Output(byte[] data) => _poll(data,data.Length);
    public void Dispose() => _close();
}

internal sealed class HotspotIngress : IDisposable
{
    private readonly HotspotFrames _frames;
    private readonly IHotspotPort _port;
    private readonly IHotspotStack _stack;
    private readonly Func<bool> _stillCurrent;
    private readonly Task _tasks;
    private volatile bool _stopping;
    private Exception? _failure;
    private bool _cleanupFailed;
    private long _up,_down,_tcp,_udp,_dns,_replies,_dropped;

    [SupportedOSPlatform("windows")]
    public static HotspotIngress Open(HotspotNetwork ap,nint lib)
    {
        if (!Guid.TryParse(ap.Id,out var id) || id==Guid.Empty ||
            new WindowsHotspotPlatform().Inspect().Network!=ap)
            throw new InvalidOperationException("移动热点身份未确认，未接管网卡。");

        NetworkInterface? Lookup() => NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(n=>
            Guid.TryParse(n.Id,out var actual) && actual==id && n.OperationalStatus==OperationalStatus.Up);
        var nic=Lookup() ?? throw new InvalidOperationException("移动热点网卡已断开。");
        var mac=nic.GetPhysicalAddress().GetAddressBytes();
        var mtu=nic.GetIPProperties().GetIPv4Properties().Mtu;
        if (mtu is <576 or >1500) throw new InvalidOperationException("热点仅支持 576 至 1500 的 IPv4 MTU。");
        var frames=new HotspotFrames(ap,mac);
        // The parent checks the current ICS pairing. Pin the already validated
        // GUID for the fast watchdog even if other Wi-Fi Direct devices exist.
        bool Current() => WindowsHotspotPlatform.Select(WindowsHotspotPlatform.ReadActiveAddresses().ToArray(),
            new WindowsHotspotPlatform.Sharing([], [id])).Network==ap &&
            Lookup() is { } found && found.GetPhysicalAddress().GetAddressBytes().AsSpan().SequenceEqual(mac) &&
            found.GetIPProperties().GetIPv4Properties().Mtu==mtu;

        var stack=new HotspotStack(lib,mtu);
        try
        {
            if (!Current()) throw new InvalidOperationException("移动热点网卡信息已改变。");
            var port=HotspotNdis.Open(id,mac);
            try { return new(frames,port,stack,Current); }
            catch { port.Dispose(); throw; }
        }
        catch { stack.Dispose(); throw; }
    }

    internal HotspotIngress(HotspotFrames frames,IHotspotPort port,IHotspotStack stack,Func<bool> stillCurrent)
    {
        (_frames,_port,_stack,_stillCurrent)=(frames,port,stack,stillCurrent);
        // Keep the single receive thread stable for packet/metadata pairing.
        // A stopped direction ends the entire session, independent of UI polling.
        Task Run(Action action) => Task.Factory.StartNew(() =>
        {
            try { action(); }
            catch (Exception ex) { Fault(ex); }
            finally { _stopping=true; }
        },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        _tasks=Task.WhenAll(Run(Receive),Run(Reply)).ContinueWith(_=>
        {
            try { _port.Dispose(); } catch (Exception ex) { _cleanupFailed=true; Fault(ex); }
            try { _stack.Dispose(); } catch (Exception ex) { Fault(ex); }
        },CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }

    private void Fault(Exception ex) => Interlocked.CompareExchange(ref _failure,ex,null);

    private void Receive()
    {
        var frame=new byte[HotspotNdis.Capacity];
        var packet=new byte[1500];
        long checkedAt=Environment.TickCount64;
        while (!_stopping)
        {
            if (Environment.TickCount64-checkedAt>=1000)
            {
                if (!_stillCurrent()) throw new InvalidOperationException("移动热点已关闭或网卡已变化，已停止网卡直收。");
                checkedAt=Environment.TickCount64;
            }
            int length=_port.Read(frame);
            if (length==0) continue;
            var action=_frames.Classify(frame.AsSpan(0,length));
            if (action==FrameAction.Pass) { _port.Pass(frame,length); continue; }
            if (action==FrameAction.Drop) { Interlocked.Increment(ref _dropped); continue; }
            int size=ReadUInt16BigEndian(frame.AsSpan(16));
            frame.AsSpan(14,size).CopyTo(packet);
            _stack.Input(packet,size);
            Interlocked.Add(ref _up,size);
            if (packet[9]==6) Interlocked.Increment(ref _tcp);
            else Interlocked.Increment(ref _udp);
            int offset=(packet[0]&15)*4;
            if (size>=offset+4 && (ReadUInt16BigEndian(packet.AsSpan(6))&0x1fff)==0 &&
                ReadUInt16BigEndian(packet.AsSpan(offset+2))==53) Interlocked.Increment(ref _dns);
        }
    }

    private void Reply()
    {
        var packet=new byte[65535];
        var frame=new byte[HotspotNdis.Capacity];
        while (!_stopping)
        {
            int length=_stack.Output(packet);
            if (length==0) continue;
            if (length<0 || length>frame.Length-14)
                throw new InvalidOperationException("热点内存协议栈已关闭或返回的数据超过网卡 MTU。");
            packet.AsSpan(0,length).CopyTo(frame.AsSpan(14));
            if (!_frames.Wrap(frame,length)) { Interlocked.Increment(ref _dropped); continue; }
            _port.Send(frame,length+14);
            Interlocked.Add(ref _down,length);
            Interlocked.Increment(ref _replies);
        }
    }

    public (long Upload,long Download,IngressStats Counters) Snapshot()
    {
        if (Volatile.Read(ref _failure) is { } error)
            throw new InvalidOperationException(error is InvalidOperationException ? error.Message :
                "网卡直收异常，请检查热点及驱动。", error);
        if (_stopping) throw new InvalidOperationException("网卡直收已停止。");
        return (Interlocked.Read(ref _up),Interlocked.Read(ref _down),new(
            Interlocked.Read(ref _tcp),Interlocked.Read(ref _udp),Interlocked.Read(ref _dns),
            Interlocked.Read(ref _replies),Interlocked.Read(ref _dropped),_frames.Devices));
    }

    public void Dispose()
    {
        _stopping=true;
        _tasks.GetAwaiter().GetResult();
        if (_cleanupFailed) throw new IngressCleanupException();
    }
}
