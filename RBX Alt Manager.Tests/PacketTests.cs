using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;
using System.Linq;
using System.Net;
using System.Text;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>IPv4/TCP/UDP parsing, rewriting and checksums used by the game-client redirector.</summary>
    [TestClass]
    public class PacketTests
    {
        private static readonly IPAddress Local = IPAddress.Parse("192.168.1.10"), Remote = IPAddress.Parse("128.116.1.2");

        /// <summary>Independent RFC 1071 one's-complement sum, so the tests do not trust the code they check.</summary>
        private static ushort OnesSum(byte[] B, int Offset, int Count, uint Start = 0)
        {
            uint Sum = Start;
            for (int i = 0; i + 1 < Count; i += 2) Sum += (uint)(B[Offset + i] << 8 | B[Offset + i + 1]);
            if (Count % 2 == 1) Sum += (uint)(B[Offset + Count - 1] << 8);
            while (Sum >> 16 != 0) Sum = (Sum & 0xFFFF) + (Sum >> 16);
            return (ushort)Sum;
        }

        private static void AssertChecksumsValid(byte[] P)
        {
            int Ihl = (P[0] & 0x0F) * 4, Total = P[2] << 8 | P[3];

            Assert.AreEqual(0xFFFF, OnesSum(P, 0, Ihl), "IPv4 header checksum");

            uint Pseudo = 0;
            for (int i = 12; i < 20; i += 2) Pseudo += (uint)(P[i] << 8 | P[i + 1]);
            Pseudo += P[9];
            Pseudo += (uint)(Total - Ihl);

            Assert.AreEqual(0xFFFF, OnesSum(P, Ihl, Total - Ihl, Pseudo), "transport checksum");
        }

        /// <summary>A minimal IPv4 + TCP SYN, checksums left zero.</summary>
        private static byte[] TcpSyn(IPAddress Src, int SrcPort, IPAddress Dst, int DstPort)
        {
            var P = new byte[40];
            P[0] = 0x45; P[3] = 40; P[8] = 128; P[9] = 6;
            Buffer.BlockCopy(Src.GetAddressBytes(), 0, P, 12, 4);
            Buffer.BlockCopy(Dst.GetAddressBytes(), 0, P, 16, 4);
            P[20] = (byte)(SrcPort >> 8); P[21] = (byte)SrcPort; P[22] = (byte)(DstPort >> 8); P[23] = (byte)DstPort;
            P[32] = 0x50; P[33] = 0x02; // data offset 5, SYN
            P[34] = 0xFF; P[35] = 0xFF; // window
            return P;
        }

        [TestMethod]
        public void IpHeaderChecksum_MatchesTheReferenceExample()
        {
            // The worked example from RFC 1071 commentary / Wikipedia "IPv4 header checksum": checksum b861.
            byte[] Header = { 0x45, 0x00, 0x00, 0x73, 0x00, 0x00, 0x40, 0x00, 0x40, 0x11, 0x00, 0x00, 0xc0, 0xa8, 0x00, 0x01, 0xc0, 0xa8, 0x00, 0xc7 };

            Assert.AreEqual(0xb861, Packet.IpHeaderChecksum(Header, 0, 20));
        }

        [TestMethod]
        public void BuildUdp_RoundTrips_WithValidChecksums()
        {
            byte[] P = Packet.BuildUdp(Remote, 49152, Local, 50001, Encoding.ASCII.GetBytes("hello"));

            Assert.IsTrue(Packet.TryParse(P, P.Length, out Packet Parsed));
            Assert.AreEqual(Packet.Udp, Parsed.Protocol);
            Assert.AreEqual(Remote, Parsed.Source);
            Assert.AreEqual(Local, Parsed.Destination);
            Assert.AreEqual(49152, Parsed.SourcePort);
            Assert.AreEqual(50001, Parsed.DestinationPort);
            Assert.AreEqual("hello", Encoding.ASCII.GetString(Parsed.Payload()));
            AssertChecksumsValid(P);
        }

        [TestMethod]
        public void TryParse_ReadsATcpSyn()
        {
            byte[] P = TcpSyn(Local, 50000, Remote, 443);

            Assert.IsTrue(Packet.TryParse(P, P.Length, out Packet Parsed));
            Assert.AreEqual(Packet.Tcp, Parsed.Protocol);
            Assert.IsTrue(Parsed.IsSyn);
            Assert.AreEqual(50000, Parsed.SourcePort);
            Assert.AreEqual(443, Parsed.DestinationPort);
            Assert.AreEqual(0, Parsed.Payload().Length);
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(19)]
        [DataRow(39)]
        public void TryParse_RejectsTruncatedPackets(int Length)
        {
            Assert.IsFalse(Packet.TryParse(TcpSyn(Local, 1, Remote, 2), Length, out _));
        }

        [TestMethod]
        public void TryParse_RejectsIpv6AndOtherProtocols()
        {
            byte[] V6 = new byte[60]; V6[0] = 0x60;
            Assert.IsFalse(Packet.TryParse(V6, V6.Length, out _));

            byte[] Icmp = TcpSyn(Local, 1, Remote, 2); Icmp[9] = 1;
            Assert.IsFalse(Packet.TryParse(Icmp, Icmp.Length, out _));
        }

        [TestMethod]
        public void TryParse_RejectsFragments()
        {
            byte[] P = TcpSyn(Local, 1, Remote, 2);
            P[6] = 0x20; // more fragments
            Assert.IsFalse(Packet.TryParse(P, P.Length, out _), "only whole datagrams can be redirected");
        }

        private static byte[] V6(byte NextHeader, int SrcPort, byte Flags = 0x02, byte[] Extension = null)
        {
            Extension = Extension ?? new byte[0];
            var P = new byte[40 + Extension.Length + 20];
            P[0] = 0x60;
            P[6] = Extension.Length > 0 ? (byte)60 : NextHeader;
            Buffer.BlockCopy(IPAddress.Parse("2001:db8::10").GetAddressBytes(), 0, P, 8, 16);
            Buffer.BlockCopy(IPAddress.Parse("2001:db8::99").GetAddressBytes(), 0, P, 24, 16);
            if (Extension.Length > 0) { Buffer.BlockCopy(Extension, 0, P, 40, Extension.Length); P[40] = NextHeader; }
            int T = 40 + Extension.Length;
            P[T] = (byte)(SrcPort >> 8); P[T + 1] = (byte)SrcPort;
            P[T + 13] = Flags;
            int PayloadLength = P.Length - 40;
            P[4] = (byte)(PayloadLength >> 8); P[5] = (byte)PayloadLength;
            return P;
        }

        [TestMethod]
        public void Ipv6_SourceAndPortAreRead()
        {
            byte[] P = V6(6, 50000);

            Assert.IsTrue(Packet.TryReadIpv6(P, P.Length, out byte Proto, out IPAddress Src, out int Port, out bool Syn));
            Assert.AreEqual(Packet.Tcp, Proto);
            Assert.AreEqual(IPAddress.Parse("2001:db8::10"), Src);
            Assert.AreEqual(50000, Port);
            Assert.IsTrue(Syn);
        }

        [TestMethod]
        public void Ipv6_SkipsDestinationOptions()
        {
            byte[] P = V6(17, 4000, Extension: new byte[8]);

            Assert.IsTrue(Packet.TryReadIpv6(P, P.Length, out byte Proto, out _, out int Port, out bool Syn));
            Assert.AreEqual(Packet.Udp, Proto);
            Assert.AreEqual(4000, Port);
            Assert.IsFalse(Syn);
        }

        [TestMethod]
        public void Ipv6_OtherProtocolsAndTruncation_AreRefused()
        {
            byte[] Icmp = V6(58, 1);
            Assert.IsFalse(Packet.TryReadIpv6(Icmp, Icmp.Length, out _, out _, out _, out _));

            byte[] P = V6(6, 1);
            Assert.IsFalse(Packet.TryReadIpv6(P, 41, out _, out _, out _, out _));
            Assert.IsFalse(Packet.TryReadIpv6(TcpSyn(Local, 1, Remote, 2), 40, out _, out _, out _, out _), "IPv4 is not IPv6");
        }

        [TestMethod]
        public void Rewrite_ChangesAddressesAndPorts_AndFixesChecksums()
        {
            byte[] P = TcpSyn(Local, 50000, Remote, 443);
            Packet.TryParse(P, P.Length, out Packet Parsed);

            // Reflect toward a local proxy: (L:50000 -> R:443) becomes (R:50000 -> L:34050).
            Parsed.Rewrite(Remote, 50000, Local, 34050);

            Packet.TryParse(P, P.Length, out Packet Again);
            Assert.AreEqual(Remote, Again.Source);
            Assert.AreEqual(50000, Again.SourcePort);
            Assert.AreEqual(Local, Again.Destination);
            Assert.AreEqual(34050, Again.DestinationPort);
            AssertChecksumsValid(P);
        }

        [TestMethod]
        public void Rewrite_KeepsTheTcpPayload()
        {
            byte[] P = TcpSyn(Local, 50000, Remote, 443).Concat(Encoding.ASCII.GetBytes("abc")).ToArray();
            P[3] = 43;
            Packet.TryParse(P, P.Length, out Packet Parsed);

            Parsed.Rewrite(Remote, 1, Local, 2);

            Assert.AreEqual("abc", Encoding.ASCII.GetString(Parsed.Payload()));
            AssertChecksumsValid(P);
        }
    }
}
