using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ESNetauthPro.Gui.Services;

// The embedded proxy runs in this process. Fail closed if its loopback port
// disappeared, was taken over, or is now used by the local control API.
internal static class ProxyOwner
{
    private const int AfInet = 2;
    private const int OwnerPidListener = 3;
    private const uint InsufficientBuffer = 122;

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size,
        bool sort, int family, int tableClass, uint reserved);

    public static bool IsOurs(int port) => port == 7899 && OwnsLoopback(port);

    internal static bool OwnsLoopback(int port)
    {
        if (!OperatingSystem.IsWindows() || port is < 1 or > 65535) return false;
        int size = 0;
        for (int tries = 0; tries < 4; tries++)
        {
            if (size < 0 || size > 16 * 1024 * 1024) return false;
            byte[]? table = size == 0 ? null : new byte[size];
            var result = GetExtendedTcpTable(table, ref size, false, AfInet, OwnerPidListener, 0);
            if (result == InsufficientBuffer) continue;
            return result == 0 && table != null && HasListener(table, port, Environment.ProcessId);
        }
        return false;
    }

    // MIB_TCPTABLE_OWNER_PID has a DWORD count and 24-byte MIB_TCPROW_OWNER_PID rows.
    // Port and address fields in each row use network byte order.
    internal static bool HasListener(ReadOnlySpan<byte> table, int port, int pid)
    {
        if (table.Length < 4) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        if (count > (table.Length - 4) / 24) return false;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            var row = table.Slice(4 + 24 * i, 24);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[8..]) != port) continue;
            uint address = BinaryPrimitives.ReadUInt32BigEndian(row[4..]);
            if (address == 0) return false;
            if (address != 0x7f000001) continue;
            if (found || BinaryPrimitives.ReadInt32LittleEndian(row[20..]) != pid) return false;
            found = true;
        }
        return found;
    }
}
