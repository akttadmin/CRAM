using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// A snapshot of which process owns each local IPv4 TCP/UDP port (iphlpapi GetExtendedTcpTable/GetExtendedUdpTable).
    /// The redirector sees only addresses and ports in a packet; this ties a packet back to the Roblox process that sent it.
    /// </summary>
    internal sealed class PortOwners
    {
        private const int AF_INET = 2, TCP_TABLE_OWNER_PID_ALL = 5, UDP_TABLE_OWNER_PID = 1, ERROR_INSUFFICIENT_BUFFER = 122;

        [DllImport("iphlpapi.dll", SetLastError = false)]
        private static extern int GetExtendedTcpTable(IntPtr Table, ref int Size, bool Order, int AddressFamily, int TableClass, int Reserved);

        [DllImport("iphlpapi.dll", SetLastError = false)]
        private static extern int GetExtendedUdpTable(IntPtr Table, ref int Size, bool Order, int AddressFamily, int TableClass, int Reserved);

        private readonly Dictionary<(uint Address, int Port), int> Owners = new Dictionary<(uint, int), int>();

        private PortOwners() { }

        /// <summary>A table from given rows (for tests).</summary>
        internal static PortOwners From(IEnumerable<(IPAddress Address, int Port, int Pid)> Rows)
        {
            var R = new PortOwners();
            foreach (var Row in Rows) R.Owners[(Key(Row.Address), Row.Port)] = Row.Pid;
            return R;
        }

        /// <summary>The process that owns LocalAddress:Port, or null. A socket bound to 0.0.0.0 owns the port on every address.</summary>
        public int? Find(IPAddress LocalAddress, int Port)
        {
            if (Owners.TryGetValue((Key(LocalAddress), Port), out int Pid)) return Pid;
            if (Owners.TryGetValue((0u, Port), out Pid)) return Pid;
            return null;
        }

        public static PortOwners Snapshot(byte Protocol)
        {
            bool Tcp = Protocol == Packet.Tcp;

            if (!Tcp && Protocol != Packet.Udp) throw new ArgumentException("TCP or UDP only", nameof(Protocol));

            byte[] Table = Read(Tcp);
            var Result = new PortOwners();

            int Count = BitConverter.ToInt32(Table, 0);
            int RowSize = Tcp ? 24 : 12; // MIB_TCPROW_OWNER_PID / MIB_UDPROW_OWNER_PID

            for (int i = 0; i < Count; i++)
            {
                int Row = 4 + i * RowSize;
                int At = Tcp ? Row + 4 : Row; // TCP rows start with dwState

                if (Row + RowSize > Table.Length) break;

                uint Address = BitConverter.ToUInt32(Table, At);                // network byte order, as in the packet
                int Port = Table[At + 4] << 8 | Table[At + 5];                   // network byte order in the low 16 bits
                int Pid = BitConverter.ToInt32(Table, Tcp ? Row + 20 : Row + 8);

                Result.Owners[(Address, Port)] = Pid;
            }

            return Result;
        }

        private static uint Key(IPAddress Address)
        {
            byte[] B = Address.GetAddressBytes();
            if (B.Length != 4) throw new ArgumentException("IPv4 only", nameof(Address));
            return BitConverter.ToUInt32(B, 0);
        }

        private static byte[] Read(bool Tcp)
        {
            int Size = 0;

            for (int Attempt = 0; Attempt < 5; Attempt++)
            {
                IntPtr Buffer = Size == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(Size);

                try
                {
                    int Err = Tcp
                        ? GetExtendedTcpTable(Buffer, ref Size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0)
                        : GetExtendedUdpTable(Buffer, ref Size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);

                    if (Err == 0 && Buffer != IntPtr.Zero)
                    {
                        var Copy = new byte[Size];
                        Marshal.Copy(Buffer, Copy, 0, Size);
                        return Copy;
                    }

                    if (Err != ERROR_INSUFFICIENT_BUFFER && !(Err == 0 && Buffer == IntPtr.Zero)) throw new Win32Exception(Err);

                    Size += 4096; // the table can grow between calls
                }
                finally { if (Buffer != IntPtr.Zero) Marshal.FreeHGlobal(Buffer); }
            }

            throw new Win32Exception(ERROR_INSUFFICIENT_BUFFER, "the connection table kept growing");
        }
    }
}
