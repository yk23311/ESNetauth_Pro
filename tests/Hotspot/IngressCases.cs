using ESNetauthPro.Gui.Services;
using static System.Buffers.Binary.BinaryPrimitives;
using System.Collections.Concurrent;

internal static class IngressCases
{
    private static readonly HotspotNetwork Ap = new(Guid.NewGuid().ToString("B"),"192.168.137.1",24,"AP");
    private static readonly byte[] Router = [2,1,2,3,4,5];
    private const uint Guest = 0xc0a88902, Host = 0xc0a88901, Internet = 0xcb007101;
    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    private static byte[] Frame(uint src = Guest, uint dst = Internet, byte proto = 6, ushort port = 443, byte mac = 6)
    {
        byte[] frame = new byte[54];
        Router.CopyTo(frame,0);
        Router.CopyTo(frame,6);
        frame[11] = mac;
        frame[12] = 8;
        frame[14] = 0x45;
        frame[17] = 40;
        frame[22] = 64;
        frame[23] = proto;
        WriteUInt32BigEndian(frame.AsSpan(26),src);
        WriteUInt32BigEndian(frame.AsSpan(30),dst);
        WriteUInt16BigEndian(frame.AsSpan(34),54321);
        WriteUInt16BigEndian(frame.AsSpan(36),port);
        if (proto==17) frame[39] = 20;
        else frame[46] = 0x50;
        return frame;
    }

    public static void Run()
    {
        var clock = new Clock();
        var frames = new HotspotFrames(Ap,Router,clock);
        var first = Frame();
        Check(frames.Classify(first)==FrameAction.Forward,"phone TCP");
        Check(frames.Classify(Frame(Guest+1,Internet,17,443,7))==FrameAction.Forward,"other phone QUIC");
        foreach (byte proto in new byte[]{6,17})
        {
            Check(frames.Classify(Frame(Guest,Host,proto,53))==FrameAction.Forward,"gateway DNS");
            Check(frames.Classify(Frame(Guest,Internet,proto,53))==FrameAction.Forward,"external DNS");
        }
        Check(frames.Classify(Frame(Guest,Host,6,8888))==FrameAction.Pass,"host local");
        Check(frames.Classify(Frame(0,uint.MaxValue,17,67))==FrameAction.Pass,"DHCP");
        Check(frames.Classify(Frame(Guest,Guest+1))==FrameAction.Pass,"local peer");
        Check(frames.Classify(Frame(Host))==FrameAction.Pass && frames.Classify(Frame(0x0a000002))==FrameAction.Pass,"outside scope");
        var arp=Frame();
        arp[13]=6;
        Check(frames.Classify(arp)==FrameAction.Pass,"ARP");
        arp[13]=0;
        arp[0]=0x33;
        Check(frames.Classify(arp)==FrameAction.Pass,"foreign destination MAC");
        var truncated=Frame();
        truncated[16]=1;
        Check(frames.Classify(truncated)==FrameAction.Drop,"malformed IP");
        var fragment=Frame(Guest,Internet,17);
        fragment[21]=1;
        Check(frames.Classify(fragment)==FrameAction.Forward,"forward noninitial Internet fragment to stack");
        Check(frames.Classify(Frame(mac:9))==FrameAction.Drop,"no MAC takeover");
        var response = Frame(Internet,Guest);
        Check(frames.Wrap(response,40) && response[5]==6 && response.AsSpan(6,6).SequenceEqual(Router) &&
            response[12]==8 && response[13]==0,"reply to original phone");
        response = Frame(Internet,Guest+1,17);
        Check(frames.Wrap(response,40) && response[5]==7,"reply to second phone");
        Check(!frames.Wrap(Frame(Internet,Guest+2),40) && !frames.Wrap(Frame(Internet,Host),40),"unknown peer");
        Check(!frames.Wrap(Frame(Internet,Guest),39),"malformed return");
        clock.Seconds=1801;
        Check(!frames.Wrap(Frame(Internet,Guest),40),"expired peer");
        Check(frames.Classify(Frame(mac:9))==FrameAction.Forward,"expired peer may reconnect");
        for(int size=0;size<54;size++)
            Check(frames.Classify(first.AsSpan(0,size))!=FrameAction.Forward,"truncated frame");
        LocalFragments();
        RunPump();
        Console.WriteLine("PASS  Hotspot Ethernet ingress, two clients, DNS/TCP/UDP, fragments, DHCP, local guards, stale MAC, failure cleanup");
    }

    private static void LocalFragments()
    {
        var clock=new Clock();
        var frames=new HotspotFrames(Ap,Router,clock);
        static byte[] Fragment(byte proto,ushort port,bool first,ushort id=9,byte mac=6)
        {
            var packet=Frame(Guest,Host,proto,port,mac);
            WriteUInt16BigEndian(packet.AsSpan(18),id);
            // Two fragments of 16 and 20 bytes respectively. The second
            // fragment contains arbitrary payload, not a port number.
            if(first) packet[17]=36;
            WriteUInt16BigEndian(packet.AsSpan(20),(ushort)(first?0x2000:2));
            return packet;
        }
        Check(frames.Classify(Fragment(6,53,true))==FrameAction.Forward,"gateway TCP DNS start");
        Check(frames.Classify(Fragment(17,67,true))==FrameAction.Pass,"DHCP start");
        Check(frames.Classify(Fragment(6,67,false))==FrameAction.Forward,"TCP DNS continuation");
        Check(frames.Classify(Fragment(17,53,false))==FrameAction.Pass,"DHCP continuation");
        Check(frames.Classify(Fragment(17,53,true,10))==FrameAction.Forward,"gateway UDP DNS start");
        Check(frames.Classify(Fragment(17,67,false,10,9))==FrameAction.Drop,"foreign MAC");
        Check(frames.Classify(Fragment(17,67,false,10))==FrameAction.Forward,"UDP DNS continuation");
        Check(frames.Classify(Fragment(17,53,false,11))==FrameAction.Drop,"unknown fragment");
        clock.Seconds=61;
        Check(frames.Classify(Fragment(17,67,false,10))==FrameAction.Drop,"expired fragment");
        foreach(uint invalid in new uint[]{0,0x7f000201,0xa9fe2001,0xe0000001,uint.MaxValue})
            Check(frames.Classify(Frame(Guest,invalid))!=FrameAction.Forward,"invalid stack destination");
        foreach(var (offset,value) in new (int,byte)[]{(14,0x44),(14,0x4a),(17,20),(22,0),(23,1)})
        {
            var bad=Frame();
            bad[offset]=value;
            Check(frames.Classify(bad)!=FrameAction.Forward,"invalid raw packet");
        }
    }

    private static void RunPump()
    {
        var shutdown = new Port { FailClose=true };
        var broken = new HotspotIngress(new HotspotFrames(Ap,Router),shutdown,new Stack(),()=>true);
        try { broken.Dispose(); throw new Exception("lost driver cleanup failure"); }
        catch (InvalidOperationException ex) { Check(ex.Message.Contains("恢复"),"cleanup diagnostics"); }
        var port = new Port();
        var stack = new Stack();
        using var bridge = new HotspotIngress(new HotspotFrames(Ap,Router),port,stack,()=>true);
        port.In.Enqueue(Frame(0,uint.MaxValue,17,67));
        port.In.Enqueue(Frame(Guest,Host,17,53));
        port.In.Enqueue(Frame(Guest+1,Internet,6,443,7));
        Check(SpinWait.SpinUntil(()=>bridge.Snapshot().Counters.Replies==2,3000),"no response");
        var stats = bridge.Snapshot();
        Check(stats.Upload==80 && stats.Download==80 && stats.Counters is {Tcp:1,Udp:1,Dns:1,Devices:2} &&
            port.Passed==1 && port.Sent.SequenceEqual(new byte[]{6,7}),"ingress counters or response MAC");
        port.Fail=true;
        Check(SpinWait.SpinUntil(()=>port.Closed && stack.Closed,3000),"port remained active after failure");
        try { bridge.Snapshot(); throw new Exception("missing bridge fault"); }
        catch(InvalidOperationException) {}
        port=new();
        stack=new();
        using var lost = new HotspotIngress(new HotspotFrames(Ap,Router),port,stack,()=>false);
        Check(SpinWait.SpinUntil(()=>port.Closed && stack.Closed,3000),"stale interface cleanup");
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp()=>Seconds;
    }

    private sealed class Port : IHotspotPort
    {
        internal readonly ConcurrentQueue<byte[]> In=new();
        internal readonly ConcurrentQueue<byte> Sent=new();
        internal int Passed;
        internal volatile bool Fail, FailClose, Closed;
        public int Read(byte[] frame)
        {
            if(Fail) throw new InvalidOperationException("模拟网卡断开");
            if(!In.TryDequeue(out var next)){Thread.Sleep(1);return 0;}
            next.CopyTo(frame,0);
            return next.Length;
        }
        public void Send(byte[] frame,int length)=>Sent.Enqueue(frame[5]);
        public void Pass(byte[] frame,int length)=>Passed++;
        public void Dispose()
        {
            Closed=true;
            if(FailClose) throw new InvalidOperationException("驱动恢复失败");
        }
    }

    private sealed class Stack : IHotspotStack
    {
        private readonly ConcurrentQueue<byte[]> _out=new();
        internal volatile bool Closed;
        public void Input(byte[] data,int length)
        {
            var back=data.AsSpan(0,length).ToArray();
            data.AsSpan(12,4).CopyTo(back.AsSpan(16));
            data.AsSpan(16,4).CopyTo(back.AsSpan(12));
            _out.Enqueue(back);
        }
        public int Output(byte[] data)
        {
            if(!_out.TryDequeue(out var next)){Thread.Sleep(1);return 0;}
            next.CopyTo(data,0);
            return next.Length;
        }
        public void Dispose()=>Closed=true;
    }
}
