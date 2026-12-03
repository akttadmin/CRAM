using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// A snapshot of which process owns each local TCP/UDP port, for IPv4 or IPv6 (iphlpapi GetExtendedTcpTable /
    /// GetExtendedUdpTable). The redirector sees only addresses and ports in a packet; this ties a packet back to
    /// the process that sent it.
    /// </summary>
    internal sealed class PortOwners
    {
        private const int AF_INET = 2, AF_INET6 = 23, TCP_TABLE_OWNER_PID_ALL = 5, UDP_TABLE_OWNER_PID = 1, ERROR_INSUFFICIENT_BUFFER = 122;

        [DllImport("iphlpapi.dll", SetLastError = false)]
        private static extern int GetExtendedTcpTable(IntPtr Table, ref int Size, bool Order, int AddressFamily, int TableClass, int Reserved);

        [DllImport("iphlpapi.dll", SetLastError = false)]
        private static extern int GetExtendedUdpTable(IntPtr Table, ref int Size, bool Order, int AddressFamily, int TableClass, int Reserved);

        private readonly Dictionary<(ulong, ulong, int), int> Owners = new Dictionary<(ulong, ulong, int), int>();

        private PortOwners() { }

        /// <summary>A table from given rows (for tests).</summary>
        internal static PortOwners From(IEnumerable<(IPAddress Address, int Port, int Pid)> Rows)
        {
            var R = new PortOwners();
            foreach (var Row in Rows) R.Owners[Key(Row.Address, Row.Port)] = Row.Pid;
            return R;
        }

        /// <summary>The process that owns LocalAddress:Port, or null. A socket bound to 0.0.0.0 or :: owns the port on every address.</summary>
        public int? Find(IPAddress LocalAddress, int Port)
        {
            if (Owners.TryGetValue(Key(LocalAddress, Port), out int Pid)) return Pid;
            if (Owners.TryGetValue((0UL, 0UL, Port), out Pid)) return Pid;
            return null;
        }

        public static PortOwners Snapshot(byte Protocol, bool V6 = false)
        {
            bool Tcp = Protocol == Packet.Tcp;

            if (!Tcp && Protocol != Packet.Udp) throw new ArgumentException("TCP or UDP only", nameof(Protocol));

            byte[] Table = Read(Tcp, V6);
            var Result = new PortOwners();

            // MIB_TCPROW_OWNER_PID (24), MIB_UDPROW_OWNER_PID (12), MIB_TCP6ROW_OWNER_PID (56), MIB_UDP6ROW_OWNER_PID (28)
            int RowSize = V6 ? (Tcp ? 56 : 28) : (Tcp ? 24 : 12);
            int AddrAt = V6 ? 0 : (Tcp ? 4 : 0);          // IPv4 TCP rows start with dwState
            int PortAt = V6 ? 20 : AddrAt + 4;            // IPv6 rows: address(16), scope id(4), port
            int PidAt = RowSize - 4;                     // the owning pid is always last

            int Count = BitConverter.ToInt32(Table, 0);

            for (int i = 0; i < Count; i++)
            {
                int Row = 4 + i * RowSize;

                if (Row + RowSize > Table.Length) break;

                var Addr = new byte[V6 ? 16 : 4];
                Buffer.BlockCopy(Table, Row + AddrAt, Addr, 0, Addr.Length);

                int Port = Table[Row + PortAt] << 8 | Table[Row + PortAt + 1]; // network byte order in the low 16 bits

                Result.Owners[Key(Addr, Port)] = BitConverter.ToInt32(Table, Row + PidAt);
            }

            return Result;
        }

        private static (ulong, ulong, int) Key(IPAddress Address, int Port) => Key(Address.GetAddressBytes(), Port);

        /// <summary>IPv4 a.b.c.d keys as (0, a.b.c.d, port), IPv6 as its two halves; both "any" addresses key as (0, 0, port).</summary>
        private static (ulong, ulong, int) Key(byte[] B, int Port)
        {
            if (B.Length == 4) return (0UL, BitConverter.ToUInt32(B, 0), Port);
            return (BitConverter.ToUInt64(B, 0), BitConverter.ToUInt64(B, 8), Port);
        }

        private static byte[] Read(bool Tcp, bool V6)
        {
            int Family = V6 ? AF_INET6 : AF_INET;
            int Size = 0;

            for (int Attempt = 0; Attempt < 5; Attempt++)
            {
                IntPtr Buffer = Size == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(Size);

                try
                {
                    int Err = Tcp
                        ? GetExtendedTcpTable(Buffer, ref Size, false, Family, TCP_TABLE_OWNER_PID_ALL, 0)
                        : GetExtendedUdpTable(Buffer, ref Size, false, Family, UDP_TABLE_OWNER_PID, 0);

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
