using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The few WinDivert 2.2 calls the redirector uses (x86 build: cdecl exports, as WinDivert.lib shows undecorated
    /// names). WINDIVERT_ADDRESS is handled as its raw 80 bytes: Timestamp (8), a flags word (4), reserved (4), and a
    /// 64-byte union whose network-layer view starts with IfIdx and SubIfIdx.
    /// </summary>
    internal static class WinDivertNative
    {
        public const int AddressSize = 80, LayerNetwork = 0, ShutdownBoth = 3, ParamQueueLength = 0, ParamQueueTime = 1, ParamQueueSize = 2;

        private const int OutboundBit = 1 << 17, IPv6Bit = 1 << 20, ChecksumBits = 7 << 21;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string Path);

        [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, SetLastError = true)]
        public static extern IntPtr WinDivertOpen(string Filter, int Layer, short Priority, ulong Flags);

        [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        public static extern bool WinDivertRecv(IntPtr Handle, byte[] Packet, uint PacketLength, out uint RecvLength, byte[] Address);

        [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        public static extern bool WinDivertSend(IntPtr Handle, byte[] Packet, uint PacketLength, out uint SendLength, byte[] Address);

        [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        public static extern bool WinDivertSetParam(IntPtr Handle, int Param, ulong Value);

        [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        public static extern bool WinDivertShutdown(IntPtr Handle, int How);

        [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        public static extern bool WinDivertClose(IntPtr Handle);

        private static bool Loaded;

        /// <summary>Loads WinDivert.dll from the given folder, so the imports above bind to that copy and the driver beside it.</summary>
        public static void Load(string Folder)
        {
            if (Loaded) return;

            if (LoadLibrary(Path.Combine(Folder, "WinDivert.dll")) == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"could not load WinDivert.dll from {Folder}");

            Loaded = true;
        }

        /// <summary>Opens a network-layer handle, or throws with a plain explanation.</summary>
        public static IntPtr Open(string Filter)
        {
            IntPtr H = WinDivertOpen(Filter, LayerNetwork, 0, 0);

            if (H != IntPtr.Zero && H != new IntPtr(-1)) return H;

            int Err = Marshal.GetLastWin32Error();

            string Why;

            switch (Err)
            {
                case 2: Why = "the WinDivert driver file (WinDivert64.sys) was not found next to WinDivert.dll; your antivirus may have removed it"; break;
                case 5: Why = "administrator rights are needed"; break;
                case 87: Why = "the packet filter was rejected (a bug)"; break;
                case 577: Why = "Windows rejected the driver's signature"; break;
                case 654: Why = "an incompatible WinDivert version is already loaded by another program; close it or restart Windows"; break;
                case 1060: Why = "the WinDivert driver service is not installed; your antivirus may have blocked it"; break;
                case 1275: Why = "Windows or your antivirus blocked the driver from loading"; break;
                case 1753: Why = "the Base Filtering Engine service is not running"; break;
                default: Why = new Win32Exception(Err).Message; break;
            }

            throw new Win32Exception(Err, $"Could not start the WinDivert driver: {Why} (error {Err}).");
        }

        public static bool IsOutbound(byte[] Address) => (BitConverter.ToInt32(Address, 8) & OutboundBit) != 0;

        public static bool IsIpv6(byte[] Address) => (BitConverter.ToInt32(Address, 8) & IPv6Bit) != 0;

        /// <summary>Marks a rewritten packet for injection inbound (outbound bit cleared) with valid checksums.</summary>
        public static void MarkInboundWithChecksums(byte[] Address)
        {
            int Flags = BitConverter.ToInt32(Address, 8);
            Flags = (Flags & ~OutboundBit) | ChecksumBits;
            Buffer.BlockCopy(BitConverter.GetBytes(Flags), 0, Address, 8, 4);
        }
    }
}
