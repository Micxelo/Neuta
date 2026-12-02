using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Neuta.Protocol;

namespace Neuta.Agent.NeutrinoBackends;

internal static class WindowsTcpListener
{
    private const uint InsufficientBuffer = 122;
    private const int OwnerPidListener = 3; // TCP_TABLE_OWNER_PID_LISTENER

    // the legacy client connects to 127.0.0.1
    public static int? FindLoopbackOwner(int port, string stage)
    {
        int size = 0;
        uint status = GetExtendedTcpTable(IntPtr.Zero, ref size, 0, (int)AddressFamily.InterNetwork, OwnerPidListener, 0);
        for (int attempt = 0; status == InsufficientBuffer && attempt < 4; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                status = GetExtendedTcpTable(buffer, ref size, 0, (int)AddressFamily.InterNetwork, OwnerPidListener, 0);
                if (status != 0)
                    continue;

                int? owner = null;
                int count = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf<TcpRow>();
                for (int i = 0; i < count; i++)
                {
                    TcpRow row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(buffer, sizeof(uint) + rowSize * i));
                    int localPort = (ushort)IPAddress.NetworkToHostOrder(unchecked((short)row.LocalPort));
                    if (localPort != port || (row.LocalAddress != 0 && !IPAddress.Loopback.Equals(new IPAddress(row.LocalAddress))))
                        continue;

                    if (owner is int firstPid && firstPid != row.OwningPid)
                        return 0; // more than one process can receive the client's connection.
                    owner = row.OwningPid;
                }
                return owner;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new AgentException(new ProtocolError(ProtocolErrorCodes.BackendStartFailed,
            "Could not determine ownership of the NEUTRINO TCP listener.", stage, NativeErrorCode: unchecked((int)status)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public int OwningPid;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr table, ref int size, int order, int addressFamily, int tableClass, uint reserved);
}
