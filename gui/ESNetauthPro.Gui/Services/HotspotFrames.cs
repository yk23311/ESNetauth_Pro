using System.Net;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ESNetauthPro.Gui.Services;

internal enum FrameAction { Pass, Forward, Drop }

// Per-session Ethernet/IP boundary. Keep ARP, DHCP, local services and
// non-guest traffic in Windows. Never infer device identity from a NAT port.
internal sealed class HotspotFrames
{
    private readonly uint _gateway, _mask;
    private readonly byte[] _router;
    private readonly TimeProvider _time;
    private sealed record Peer(byte[] Mac, long Seen);
    private readonly Dictionary<uint,Peer> _peers = [];
    private const int MaximumPeers = 256;
    private long _lastSweep;
    // Only the receive thread accesses these decisions. The destination is
    // always this session's gateway. Do not retain payloads or client ports.
    private readonly record struct Fragment(uint Source, ulong Mac, byte Protocol, ushort Id);
    private readonly Dictionary<Fragment,(FrameAction Action,long Seen)> _localFragments = [];
    private long _lastFragmentSweep;
    private static readonly TimeSpan FragmentLifetime=TimeSpan.FromSeconds(30);

    internal HotspotFrames(HotspotNetwork ap, byte[] mac, TimeProvider? clock = null)
    {
        if (mac.Length!=6 || (mac[0]&1)!=0 || mac.All(x=>x==0) ||
            !IPAddress.TryParse(ap.Address,out var ip) || !HotspotNetwork.IsValidHost(ip,ap.PrefixLength))
            throw new InvalidOperationException("热点网卡的地址或硬件标识无效。");
        _gateway=ReadUInt32BigEndian(ip.GetAddressBytes());
        _mask=uint.MaxValue << (32-ap.PrefixLength);
        _router=(byte[])mac.Clone();
        _time=clock ?? TimeProvider.System;
        _lastSweep=_time.GetTimestamp();
        _lastFragmentSweep=_lastSweep;
    }

    private bool Expired(Peer peer,long now) =>
        _time.GetElapsedTime(peer.Seen,now) >= TimeSpan.FromMinutes(30);

    private void Sweep(long now)
    {
        if (_time.GetElapsedTime(_lastSweep,now)<TimeSpan.FromSeconds(15)) return;
        foreach (var (ip,peer) in _peers)
            if (Expired(peer,now)) _peers.Remove(ip);
        _lastSweep=now;
    }

    public int Devices
    {
        get { lock(_peers) { Sweep(_time.GetTimestamp()); return _peers.Count; } }
    }

    public FrameAction Classify(ReadOnlySpan<byte> frame)
    {
        if (frame.Length<14 || ReadUInt16BigEndian(frame[12..])!=0x0800 ||
            !frame[..6].SequenceEqual(_router)) return FrameAction.Pass;
        var mac=frame.Slice(6,6);
        var ip=frame[14..];
        if (ip.Length<20 || (ip[0]>>4)!=4) return FrameAction.Drop;
        uint src=ReadUInt32BigEndian(ip[12..]), dst=ReadUInt32BigEndian(ip[16..]);
        if ((src&_mask)!=(_gateway&_mask) || src==_gateway || (src&~_mask)==0 || (src|_mask)==uint.MaxValue)
            return FrameAction.Pass;
        if ((mac[0]&1)!=0 || mac.SequenceEqual(_router) || !mac.ContainsAnyExcept((byte)0))
            return FrameAction.Drop;
        if (ip[9] is not (6 or 17) || dst>=0xe0000000 ||
            ((dst&_mask)==(_gateway&_mask) && dst!=_gateway)) return FrameAction.Pass;

        int header=(ip[0]&15)*4, size=ReadUInt16BigEndian(ip[2..]);
        if (header<20 || size<=header || size>ip.Length || size>1500 || ip[8]==0 ||
            dst==0 || dst>>24==127 || dst>>16==0xa9fe) return FrameAction.Drop;
        // For off-subnet UDP/TCP, reassembly belongs to the IP stack. Only
        // DNS is ours on the hotspot address, all other services stay local.
        if (dst==_gateway)
        {
            var action=LocalDestination(ip[..size],header,src,mac);
            if (action!=FrameAction.Forward) return action;
        }
        lock (_peers)
        {
            long now=_time.GetTimestamp();
            Sweep(now);
            if (_peers.TryGetValue(src,out var old) && !Expired(old,now))
            {
                if (!mac.SequenceEqual(old.Mac)) return FrameAction.Drop;
                if (_time.GetElapsedTime(old.Seen,now)>=TimeSpan.FromSeconds(1))
                    _peers[src]=old with { Seen=now };
            }
            else
            {
                if (_peers.Count>=MaximumPeers) return FrameAction.Drop;
                _peers[src]=new(mac.ToArray(),now);
            }
        }
        return FrameAction.Forward;
    }

    private FrameAction LocalDestination(ReadOnlySpan<byte> ip,int header,uint src,ReadOnlySpan<byte> mac)
    {
        int bits=ReadUInt16BigEndian(ip[6..]);
        bool first=(bits&0x1fff)==0, more=(bits&0x2000)!=0;
        if (first && ip.Length<header+4) return FrameAction.Drop;
        var action=first && ReadUInt16BigEndian(ip[(header+2)..])==53 ? FrameAction.Forward : FrameAction.Pass;
        if (first && !more) return action;
        if (more && (ip.Length-header)%8!=0) return FrameAction.Drop;

        // Only the first fragment carries a port. Never split a datagram
        // between Windows and the memory stack or guess from later bytes.
        ulong address=((ulong)ReadUInt32BigEndian(mac)<<16)|ReadUInt16BigEndian(mac[4..]);
        var key=new Fragment(src,address,ip[9],ReadUInt16BigEndian(ip[4..]));
        long now=_time.GetTimestamp();
        if (_time.GetElapsedTime(_lastFragmentSweep,now)>=TimeSpan.FromSeconds(1))
        {
            foreach (var (id,decision) in _localFragments)
                if (_time.GetElapsedTime(decision.Seen,now)>=FragmentLifetime) _localFragments.Remove(id);
            _lastFragmentSweep=now;
        }
        if (!first)
            return _localFragments.TryGetValue(key,out var saved) &&
                _time.GetElapsedTime(saved.Seen,now)<FragmentLifetime ? saved.Action : FrameAction.Drop;
        if (_localFragments.Count>=256 && !_localFragments.ContainsKey(key)) return FrameAction.Drop;
        _localFragments[key]=(action,now);
        return action;
    }

    // IPv4 payload already copied at byte 14. Only return packets for
    // clients observed on this adapter during the current session.
    public bool Wrap(Span<byte> frame,int length)
    {
        if (length is <20 or >1500 || frame.Length<length+14) return false;
        var ip=frame.Slice(14,length);
        if (ip[0]>>4!=4 || ReadUInt16BigEndian(ip[2..])!=length) return false;
        var dst=ReadUInt32BigEndian(ip[16..]);
        lock (_peers)
        {
            if (!_peers.TryGetValue(dst,out var peer) || Expired(peer,_time.GetTimestamp())) return false;
            peer.Mac.CopyTo(frame);
        }
        _router.CopyTo(frame[6..]);
        WriteUInt16BigEndian(frame[12..],0x0800);
        return true;
    }
}
