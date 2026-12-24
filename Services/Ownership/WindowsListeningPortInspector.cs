using System.Net;
using System.Runtime.InteropServices;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>Windows: the system's own table of listening TCP sockets with the process id that
/// owns each (<c>GetExtendedTcpTable</c>, class TCP_TABLE_OWNER_PID_LISTENER). It needs no
/// administrator rights and shows the listeners of every user.</summary>
public sealed class WindowsListeningPortInspector : IListeningPortInspector
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;
    private const uint NO_ERROR = 0;
    private const uint ERROR_NOT_SUPPORTED = 50;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, pid.
    private const int Row4Size = 24, Row4Address = 4, Row4Port = 8, Row4Pid = 20;
    // MIB_TCP6ROW_OWNER_PID: local address[16], scope, local port, remote address[16], scope, remote port, state, pid.
    private const int Row6Size = 56, Row6Address = 0, Row6Port = 20, Row6Pid = 52;

    public bool CanInspect => true;

    // One cheap system call: asked afresh every time, nothing remembered.
    public Task<IReadOnlyList<PortListener>?> ListenersOnAsync(int port) => Task.FromResult(ListenersOn(port));

    public IReadOnlyList<PortListener>? ListenersOn(int port)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var found = new List<PortListener>();
            return Read(AF_INET, port, found) && Read(AF_INET6, port, found) ? found : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool Read(int family, int port, List<PortListener> into)
    {
        var size = 0;
        var rc = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
        // No such protocol on this machine, or an empty table: no listeners of that family.
        if (rc == ERROR_NOT_SUPPORTED || rc == NO_ERROR) return true;
        // The table can grow between the sizing call and the read: ask again a few times.
        for (var attempt = 0; attempt < 5 && rc == ERROR_INSUFFICIENT_BUFFER; attempt++)
        {
            size += 256;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                rc = GetExtendedTcpTable(buffer, ref size, false, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (rc == NO_ERROR)
                {
                    Collect(buffer, size, family, port, into);
                    return true;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return false;
    }

    private static void Collect(IntPtr table, int size, int family, int port, List<PortListener> into)
    {
        var (rowSize, addressAt, addressLength, portAt, pidAt) = family == AF_INET
            ? (Row4Size, Row4Address, 4, Row4Port, Row4Pid)
            : (Row6Size, Row6Address, 16, Row6Port, Row6Pid);
        var rows = Marshal.ReadInt32(table, 0);
        for (var i = 0; i < rows; i++)
        {
            var row = 4 + i * rowSize;
            if (row + rowSize > size) break;
            // The port is in network byte order in the low 16 bits.
            var raw = Marshal.ReadInt32(table, row + portAt);
            var rowPort = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
            if (rowPort != port) continue;
            var address = new byte[addressLength];
            Marshal.Copy(table + row + addressAt, address, 0, addressLength);
            into.Add(new PortListener(Marshal.ReadInt32(table, row + pidAt), new IPAddress(address)));
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);
}
