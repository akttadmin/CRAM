using System;
using System.Net;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// A view over one IPv4 TCP or UDP packet in a buffer (as WinDivert hands them over), with in-place rewriting.
    /// Only whole, unfragmented IPv4 TCP/UDP packets parse; the redirector drops anything else from a proxied process.
    /// </summary>
    internal sealed class Packet
    {
        public const byte Tcp = 6, Udp = 17;

        public byte[] Buffer { get; private set; }
        public int Length { get; private set; }
        public byte Protocol { get; private set; }

        private int Ihl, TransportLength, HeaderEnd;

        public IPAddress Source => new IPAddress(Slice(12, 4));
        public IPAddress Destination => new IPAddress(Slice(16, 4));
        public int SourcePort => Buffer[Ihl] << 8 | Buffer[Ihl + 1];
        public int DestinationPort => Buffer[Ihl + 2] << 8 | Buffer[Ihl + 3];

        public bool IsSyn => Protocol == Tcp && (Buffer[Ihl + 13] & 0x02) != 0;
        public bool IsFinOrRst => Protocol == Tcp && (Buffer[Ihl + 13] & 0x05) != 0;

        public byte[] Payload() => Slice(HeaderEnd, Length - HeaderEnd);

        public static bool TryParse(byte[] Buffer, int Length, out Packet Result)
        {
            Result = null;

            if (Buffer == null || Length < 20 || Length > Buffer.Length || Buffer[0] >> 4 != 4) return false;

            int Ihl = (Buffer[0] & 0x0F) * 4;
            int Total = Buffer[2] << 8 | Buffer[3];

            if (Ihl < 20 || Total < Ihl || Total > Length) return false;
            if ((Buffer[6] & 0x20) != 0 || ((Buffer[6] & 0x1F) << 8 | Buffer[7]) != 0) return false; // a fragment

            byte Proto = Buffer[9];
            int HeaderEnd;

            if (Proto == Tcp)
            {
                if (Total < Ihl + 20) return false;
                int DataOffset = (Buffer[Ihl + 12] >> 4) * 4;
                if (DataOffset < 20 || Total < Ihl + DataOffset) return false;
                HeaderEnd = Ihl + DataOffset;
            }
            else if (Proto == Udp)
            {
                if (Total < Ihl + 8) return false;
                HeaderEnd = Ihl + 8;
            }
            else return false;

            Result = new Packet { Buffer = Buffer, Length = Total, Protocol = Proto, Ihl = Ihl, TransportLength = Total - Ihl, HeaderEnd = HeaderEnd };
            return true;
        }

        /// <summary>
        /// Reads what the redirector needs from an IPv6 TCP/UDP packet: protocol, source address and port, and the SYN flag.
        /// Skips hop-by-hop, routing and destination-options headers; anything else (fragments, other protocols) is refused.
        /// </summary>
        public static bool TryReadIpv6(byte[] B, int Length, out byte Protocol, out IPAddress Source, out int SourcePort, out bool Syn)
        {
            Protocol = 0; Source = null; SourcePort = 0; Syn = false;

            if (B == null || Length < 40 || Length > B.Length || B[0] >> 4 != 6) return false;

            byte Next = B[6];
            int At = 40;

            while (Next == 0 || Next == 43 || Next == 60)
            {
                if (At + 8 > Length) return false;
                Next = B[At];
                At += (B[At + 1] + 1) * 8;
            }

            if (Next == Tcp) { if (At + 20 > Length) return false; Syn = (B[At + 13] & 0x02) != 0; }
            else if (Next == Udp) { if (At + 8 > Length) return false; }
            else return false;

            var Src = new byte[16];
            System.Buffer.BlockCopy(B, 8, Src, 0, 16);

            Protocol = Next;
            Source = new IPAddress(Src);
            SourcePort = B[At] << 8 | B[At + 1];
            return true;
        }

        /// <summary>Sets both endpoints and recomputes every checksum.</summary>
        public void Rewrite(IPAddress Src, int SrcPort, IPAddress Dst, int DstPort)
        {
            System.Buffer.BlockCopy(V4(Src), 0, Buffer, 12, 4);
            System.Buffer.BlockCopy(V4(Dst), 0, Buffer, 16, 4);
            WritePort(Ihl, SrcPort);
            WritePort(Ihl + 2, DstPort);
            FixChecksums();
        }

        public void FixChecksums()
        {
            Buffer[10] = Buffer[11] = 0;
            ushort Ip = IpHeaderChecksum(Buffer, 0, Ihl);
            Buffer[10] = (byte)(Ip >> 8); Buffer[11] = (byte)Ip;

            int CsumAt = Ihl + (Protocol == Tcp ? 16 : 6);
            Buffer[CsumAt] = Buffer[CsumAt + 1] = 0;

            uint Sum = 0;
            for (int i = 12; i < 20; i += 2) Sum += (uint)(Buffer[i] << 8 | Buffer[i + 1]);
            Sum += Protocol;
            Sum += (uint)TransportLength;

            ushort C = (ushort)~Fold(Sum + Add(Buffer, Ihl, TransportLength));

            if (Protocol == Udp && C == 0) C = 0xFFFF; // RFC 768: 0 means "no checksum"

            Buffer[CsumAt] = (byte)(C >> 8); Buffer[CsumAt + 1] = (byte)C;
        }

        /// <summary>A complete IPv4/UDP packet carrying Payload, checksums set (used to deliver relayed replies).</summary>
        public static byte[] BuildUdp(IPAddress Src, int SrcPort, IPAddress Dst, int DstPort, byte[] Payload)
        {
            int Total = 28 + Payload.Length;

            if (Total > 65535) throw new ArgumentException("datagram too large", nameof(Payload));

            var B = new byte[Total];

            B[0] = 0x45;
            B[2] = (byte)(Total >> 8); B[3] = (byte)Total;
            B[6] = 0x40; // don't fragment
            B[8] = 64;   // TTL
            B[9] = Udp;
            System.Buffer.BlockCopy(V4(Src), 0, B, 12, 4);
            System.Buffer.BlockCopy(V4(Dst), 0, B, 16, 4);
            B[20] = (byte)(SrcPort >> 8); B[21] = (byte)SrcPort;
            B[22] = (byte)(DstPort >> 8); B[23] = (byte)DstPort;
            B[24] = (byte)((8 + Payload.Length) >> 8); B[25] = (byte)(8 + Payload.Length);
            System.Buffer.BlockCopy(Payload, 0, B, 28, Payload.Length);

            TryParse(B, Total, out Packet P);
            P.FixChecksums();

            return B;
        }

        public static ushort IpHeaderChecksum(byte[] B, int Offset, int Count) => (ushort)~Fold(Add(B, Offset, Count));

        private static uint Add(byte[] B, int Offset, int Count)
        {
            uint Sum = 0;
            int i = 0;

            for (; i + 1 < Count; i += 2) Sum += (uint)(B[Offset + i] << 8 | B[Offset + i + 1]);
            if (i < Count) Sum += (uint)(B[Offset + i] << 8);

            return Sum;
        }

        private static ushort Fold(uint Sum)
        {
            while (Sum >> 16 != 0) Sum = (Sum & 0xFFFF) + (Sum >> 16);
            return (ushort)Sum;
        }

        private static byte[] V4(IPAddress Ip)
        {
            byte[] B = Ip.GetAddressBytes();
            if (B.Length != 4) throw new ArgumentException("IPv4 only", nameof(Ip));
            return B;
        }

        private void WritePort(int At, int Port) { Buffer[At] = (byte)(Port >> 8); Buffer[At + 1] = (byte)Port; }

        private byte[] Slice(int Offset, int Count)
        {
            var R = new byte[Count];
            System.Buffer.BlockCopy(Buffer, Offset, R, 0, Count);
            return R;
        }
    }
}
