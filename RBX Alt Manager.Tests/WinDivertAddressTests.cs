using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>WINDIVERT_ADDRESS flag bits (windivert.h: Layer:8, Event:8, Sniffed, Outbound, Loopback, Impostor, IPv6, IPChecksum, TCPChecksum, UDPChecksum).</summary>
    [TestClass]
    public class WinDivertAddressTests
    {
        private static byte[] WithFlags(int Flags)
        {
            var A = new byte[WinDivertNative.AddressSize];
            Buffer.BlockCopy(BitConverter.GetBytes(Flags), 0, A, 8, 4);
            A[16] = 7; // IfIdx
            return A;
        }

        [TestMethod]
        public void ReadsOutboundAndIpv6()
        {
            Assert.IsTrue(WinDivertNative.IsOutbound(WithFlags(1 << 17)));
            Assert.IsFalse(WinDivertNative.IsOutbound(WithFlags(1 << 18)));
            Assert.IsTrue(WinDivertNative.IsIpv6(WithFlags(1 << 20)));
            Assert.IsFalse(WinDivertNative.IsIpv6(WithFlags(1 << 17)));
        }

        [TestMethod]
        public void MarkInbound_ClearsOutbound_SetsChecksumFlags_KeepsTheRest()
        {
            byte[] A = WithFlags(1 << 17 | 1 << 19);

            WinDivertNative.MarkInboundWithChecksums(A);

            Assert.AreEqual(1 << 19 | 1 << 21 | 1 << 22 | 1 << 23, BitConverter.ToInt32(A, 8));
            Assert.AreEqual(7, A[16], "the interface index is kept");
        }
    }
}
