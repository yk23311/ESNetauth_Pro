using System.Runtime.InteropServices;
using System.Text;
using ESNetauthPro.Gui.Services;
using static System.Buffers.Binary.BinaryPrimitives;

// Isolated x64 ABI checks. The fake understands the published packed structures,
// never opens a device, and rejects requests for anything except the selected AP.
internal static class NdisCases
{
    private const ulong Handle = 0x1122334455667788;
    private static readonly Guid Ap = Guid.Parse("93aaf347-edd6-4adb-880f-70b6c812bd51");
    private static readonly byte[] Mac = [2, 12, 23, 34, 45, 56];

    private static void Check(bool ok, string context)
    {
        if (!ok) throw new Exception("NDIS " + context);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Expected rejection");
    }

    public static void Run()
    {
        using (var probe = new Device())
        {
            HotspotNdis.CheckAvailable(probe);
            probe.Filters=1;
            Reject(()=>HotspotNdis.CheckAvailable(probe));
            probe.Fault=0x830020c0;
            Reject(()=>HotspotNdis.CheckAvailable(probe));
            Check(probe.ModeWrites==0 && probe.EventWrites==0,"preflight must not bind or change adapters");
        }
        var mock = new Device();
        byte[] frame = new byte[HotspotNdis.Capacity];
        using (var source = HotspotNdis.Open(Ap, Mac, mock))
        {
            Check(frame.Length == 1514 && mock.Mode == 2 && mock.Event != 0, "receive only");
            Check(source.Read(frame) == 0, "empty queue");
            mock.Pending = 2;
            Check(source.Read(frame) == 60 && frame[0] == 2, "read");
            byte[] reply = new byte[80];
            reply[0] = 4;
            Mac.CopyTo(reply, 6);
            Task.Run(() => source.Send(reply, 80)).GetAwaiter().GetResult();
            Check(mock.Sent == 1, "independent TX");
            source.Pass(frame, 60);
            Reject(() => source.Pass(frame, 60));
            Check(mock.Passed == 1 && source.Read(frame) == 60, "exactly one pass");
            Reject(() => source.Pass(new byte[60], 60));
            Reject(() => source.Pass(frame, 59));
            reply[6] = 9;
            Reject(() => source.Send(reply, 80));
            Reject(() => source.Send(frame, 1515));
            mock.Pending = 1;
            mock.Oversize = true;
            Reject(() => source.Read(frame));
        }
        Check(mock.Mode == 0 && mock.Event == 0 && mock.Closed && mock.ModeWrites == 2, "release");

        foreach (var invalid in new Action<Device>[] {
            d => d.Nics[0] = 33,
            d => d.Nics[4 + 256] = 88,
            d => d.Nics[8580 + 6] = 0,
            d => d.Nics[8452 + 4] = 16,
            d => d.Nics[8772 + 3] = 35,
            d => d.Nics.AsSpan(4 + 256, 256).CopyTo(d.Nics.AsSpan(4)),
            d => WriteUInt64LittleEndian(d.Nics.AsSpan(8196), Handle),
            d => d.Filters = 1, d => d.Mode = 4, d => d.Pending = 1,
            d => d.Fault = 0x830020c0, d => d.Fault = 0x83002100,
            d => d.Fault = 0x830020f4
        })
        {
            mock = new Device();
            invalid(mock);
            Reject(() => HotspotNdis.Open(Ap, Mac, mock));
            Check(mock.Closed && mock.ModeWrites == 0 && mock.EventWrites == 0, "reject before mutations");
        }
        mock = new Device { Fault = 0x830020d4 };
        Reject(() => HotspotNdis.Open(Ap, Mac, mock));
        Check(mock.Closed && mock.Mode == 0 && mock.Event == 0, "release after failed enable");
        mock = new Device { FailConfirmation = true };
        Reject(() => HotspotNdis.Open(Ap, Mac, mock));
        Check(mock.Closed && mock.Mode == 0 && mock.Event == 0, "rollback after enable");
        mock = new Device { FailAfterModeWrite = true };
        Reject(() => HotspotNdis.Open(Ap, Mac, mock));
        Check(mock.Closed && mock.Mode == 0 && mock.Event == 0, "rollback after partial write");
        mock = new Device();
        var active = HotspotNdis.Open(Ap, Mac, mock);
        mock.Mode = 8;
        active.Dispose();
        active.Dispose();
        Check(mock.Mode == 8 && mock.Closed && mock.ModeWrites == 1, "external ownership");
        mock = new Device();
        active = HotspotNdis.Open(Ap, Mac, mock);
        mock.Fault = 0x830020d4;
        Reject(active.Dispose);
        Check(mock.Closed && mock.Event == 0, "always close, even on cleanup failure");
        Console.WriteLine("PASS  NDIS x64 ABI, receive-only hotspot, identity, queue, frame metadata, conflict and cleanup (mock)");
    }

    private sealed class Device : HotspotNdis.IDevice
    {
        public readonly byte[] Nics = new byte[8836];
        public uint Mode, Filters, Pending, Fault;
        public ulong Event;
        public int Sent, Passed, ModeWrites, EventWrites;
        public bool Closed, Oversize, FailConfirmation, FailAfterModeWrite;

        public Device()
        {
            Nics[0] = 2;
            WriteUInt64LittleEndian(Nics.AsSpan(8196), 1);
            Encoding.ASCII.GetBytes(@"\Device\{093949b3-7a50-4bac-895a-aa877c138a92}").CopyTo(Nics, 4);
            Encoding.ASCII.GetBytes(@"\DEVICE\" + Ap.ToString("B").ToUpperInvariant()).CopyTo(Nics, 260);
            WriteUInt64LittleEndian(Nics.AsSpan(8204), Handle);
            Mac.CopyTo(Nics, 8586);
            WriteUInt16LittleEndian(Nics.AsSpan(8774), 1500);
        }

        public void Dispose() => Closed = true;

        public int Control(uint code, byte[]? input, byte[]? output)
        {
            Check(!Closed, "closed device");
            if (Fault == code) return 5;
            switch (code)
            {
                case 0x830020c0:
                    Check(input?.Length == 4 && output?.Length == 4, "version");
                    WriteUInt32LittleEndian(output, 0x06023000); return 0;
                case 0x830020c4:
                    Check(input?.Length == 8836 && output?.Length == 8836, "adapter list");
                    Nics.CopyTo(output!, 0); return 0;
                case 0x83002100:
                    Check(input == null && output?.Length == 4, "static table");
                    WriteUInt32LittleEndian(output, Filters); return 0;
            }
            var data = input ?? throw new Exception("ABI input");
            Check(ReadUInt64LittleEndian(data) == Handle, "never target other adapters");
            switch (code)
            {
                case 0x830020f0:
                    Check(data.Length == 8 && output?.Length == 4, "queue");
                    WriteUInt32LittleEndian(output, Pending); return 0;
                case 0x830020f4:
                    Check(data.Length == 12 && output?.Length == 12, "get mode");
                    if (FailConfirmation && Mode == 2) { FailConfirmation = false; return 5; }
                    WriteUInt32LittleEndian(output.AsSpan(8), Mode); return 0;
                case 0x830020d4:
                    Check(data.Length == 12 && output == null, "set mode");
                    Mode = ReadUInt32LittleEndian(data.AsSpan(8));
                    Check(Mode is 0 or 2, "only receive");
                    ModeWrites++;
                    return FailAfterModeWrite && Mode == 2 ? 5 : 0;
                case 0x830020dc:
                    Check(data.Length == 16 && output == null, "event");
                    Event = ReadUInt64LittleEndian(data.AsSpan(8));
                    EventWrites++; return 0;
            }
            Check(data.Length == 16, "ETH_REQUEST");
            var p = (nint)ReadInt64LittleEndian(data.AsSpan(8));
            switch (code)
            {
                case 0x830020d0:
                    Check(output?.Length == 16 && Pending > 0, "read packet");
                    Pending--;
                    Marshal.WriteInt32(p, 16, 2);
                    Marshal.WriteInt32(p, 20, Oversize ? 1515 : 60);
                    Marshal.WriteInt32(p, 24, 98);
                    Marshal.WriteInt32(p, 28, 75);
                    Marshal.Copy(Mac, 0, p + 52, 6);
                    return 0;
                case 0x830020cc:
                    Check(output == null && Marshal.ReadInt32(p, 24) == 98 &&
                          Marshal.ReadInt32(p, 28) == 75 && Marshal.ReadByte(p, 52) == 2, "preserve RX");
                    Passed++; return 0;
                case 0x830020c8:
                    Check(output == null && Marshal.ReadInt32(p, 16) == 1 && Marshal.ReadInt32(p, 20) == 80 &&
                          Marshal.ReadInt32(p, 24) == 0 && Marshal.ReadByte(p, 52) == 4, "synthetic TX");
                    Sent++; return 0;
                default: throw new Exception("Unsupported driver request");
            }
        }
    }
}
