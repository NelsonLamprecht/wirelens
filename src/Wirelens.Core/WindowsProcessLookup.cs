using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Wirelens.Core;

/// <summary>Finds which local process owns a loopback TCP connection to the proxy.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsProcessLookup
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_CONNECTIONS = 4;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
        int ulAf, int tableClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRowV4
    {
        public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRowV6
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] LocalAddr;
        public uint LocalScopeId, LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] RemoteAddr;
        public uint RemoteScopeId, RemotePort, State, OwningPid;
    }

    /// <summary>Returns "name:pid" for the process whose socket has local port <paramref name="clientPort"/>
    /// connected to <paramref name="serverPort"/>, or null if it can't be determined.</summary>
    public static string? Describe(int clientPort, int serverPort, bool ipv6)
    {
        try
        {
            int? pid = ipv6 ? FindPidV6(clientPort, serverPort) : FindPidV4(clientPort, serverPort);
            if (pid is null)
            {
                return null;
            }

            if (pid == 0)
            {
                return "System";
            }

            using var process = Process.GetProcessById(pid.Value);
            return $"{process.ProcessName}:{pid}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static int? FindPidV4(int clientPort, int serverPort) =>
        WithTable(AF_INET, (ptr, count) =>
        {
            int size = Marshal.SizeOf<TcpRowV4>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<TcpRowV4>(ptr + i * size);
                if (Port(row.LocalPort) == clientPort && Port(row.RemotePort) == serverPort)
                {
                    return (int)row.OwningPid;
                }
            }
            return null;
        });

    private static int? FindPidV6(int clientPort, int serverPort) =>
        WithTable(AF_INET6, (ptr, count) =>
        {
            int size = Marshal.SizeOf<TcpRowV6>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<TcpRowV6>(ptr + i * size);
                if (Port(row.LocalPort) == clientPort && Port(row.RemotePort) == serverPort)
                {
                    return (int)row.OwningPid;
                }
            }
            return null;
        });

    private static int? WithTable(int family, Func<IntPtr, int, int?> scan)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            size += 4096; // connections may appear between the size query and the real call
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                uint result = GetExtendedTcpTable(buffer, ref size, false, family, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
                if (result == ERROR_INSUFFICIENT_BUFFER)
                {
                    continue;
                }

                if (result != 0)
                {
                    return null;
                }

                int count = Marshal.ReadInt32(buffer);
                // Rows start after the 4-byte count (both row types are 4-byte aligned).
                return scan(buffer + 4, count);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return null;
    }

    // Ports are stored in network byte order in the low 16 bits.
    private static int Port(uint raw) => (int)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));
}
