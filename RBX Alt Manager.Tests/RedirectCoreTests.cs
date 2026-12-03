using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// What the redirector does with each outbound packet. TCP from a proxied Roblox process is "reflected" to a local
    /// proxy port (addresses swapped, re-injected inbound), whose replies are rewritten back so the client still sees
    /// the real server; UDP is handed to a SOCKS5 relay; blocked processes are dropped; everything else passes.
    /// </summary>
    [TestClass]
    public class RedirectCoreTests
    {
        private const int ProxyPort = 34050, RobloxPid = 100, BlockedPid = 200, OtherPid = 300, OurPid = 999;

        private static readonly IPAddress L = IPAddress.Parse("192.168.1.10"), R = IPAddress.Parse("128.116.1.2");
        private static readonly ProxyEntry Socks = Entry("socks5://1.2.3.4:1080");

        private Dictionary<int, int> Owners;
        private List<bool> FreshLookups;
        private RedirectCore Core;

        private static ProxyEntry Entry(string Url) { ProxyEntry.TryParse(Url, out ProxyEntry E); return E; }

        [TestInitialize]
        public void Setup()
        {
            Owners = new Dictionary<int, int> { [ProxyPort] = OurPid };
            FreshLookups = new List<bool>();

            Core = new RedirectCore(ProxyPort,
                (Proto, Addr, Port, Fresh) => { FreshLookups.Add(Fresh); return Owners.TryGetValue(Port, out int Pid) ? Pid : (int?)null; },
                Pid => Pid == RobloxPid ? GameRoute.Via(Socks, null) : Pid == BlockedPid ? GameRoute.Blocked("no") : GameRoute.Pass);
        }

        private static Packet Tcp(IPAddress Src, int SrcPort, IPAddress Dst, int DstPort, bool Syn)
        {
            var B = new byte[40];
            B[0] = 0x45; B[3] = 40; B[8] = 128; B[9] = 6;
            Buffer.BlockCopy(Src.GetAddressBytes(), 0, B, 12, 4);
            Buffer.BlockCopy(Dst.GetAddressBytes(), 0, B, 16, 4);
            B[20] = (byte)(SrcPort >> 8); B[21] = (byte)SrcPort; B[22] = (byte)(DstPort >> 8); B[23] = (byte)DstPort;
            B[32] = 0x50; B[33] = (byte)(Syn ? 0x02 : 0x10);
            Packet.TryParse(B, B.Length, out Packet P);
            P.FixChecksums();
            return P;
        }

        private static Packet Udp(int SrcPort, string Text)
        {
            byte[] B = Packet.BuildUdp(L, SrcPort, R, 49152, Encoding.ASCII.GetBytes(Text));
            Packet.TryParse(B, B.Length, out Packet P);
            return P;
        }

        private static void AssertEndpoints(Packet P, IPAddress Src, int SrcPort, IPAddress Dst, int DstPort)
        {
            Assert.AreEqual(Src, P.Source); Assert.AreEqual(SrcPort, P.SourcePort);
            Assert.AreEqual(Dst, P.Destination); Assert.AreEqual(DstPort, P.DestinationPort);
        }

        // ---------------- TCP ----------------

        [TestMethod]
        public void OtherProcess_Passes_Untouched()
        {
            Owners[50000] = OtherPid;
            Packet P = Tcp(L, 50000, R, 443, Syn: true);

            Assert.AreEqual(Verdict.Pass, Core.OnOutbound(P, out _));
            AssertEndpoints(P, L, 50000, R, 443);
        }

        [TestMethod]
        public void ProxiedSyn_IsReflectedToTheLocalProxy()
        {
            Owners[50000] = RobloxPid;
            Packet P = Tcp(L, 50000, R, 443, Syn: true);

            Assert.AreEqual(Verdict.Reflect, Core.OnOutbound(P, out _));
            AssertEndpoints(P, R, 50000, L, ProxyPort);

            Assert.IsTrue(Core.TryGetTcpTarget(R, 50000, out IPEndPoint Target, out GameRoute Route));
            Assert.AreEqual(new IPEndPoint(R, 443), Target);
            Assert.AreSame(Socks, Route.Entry);
        }

        [TestMethod]
        public void ProxiedFollowUpPackets_AreReflectedToo()
        {
            Owners[50000] = RobloxPid;
            Core.OnOutbound(Tcp(L, 50000, R, 443, true), out _);

            Packet Ack = Tcp(L, 50000, R, 443, Syn: false);

            Assert.AreEqual(Verdict.Reflect, Core.OnOutbound(Ack, out _));
            AssertEndpoints(Ack, R, 50000, L, ProxyPort);
        }

        [TestMethod]
        public void LocalProxyReplies_AreRewrittenToComeFromTheRealServer()
        {
            Owners[50000] = RobloxPid;
            Core.OnOutbound(Tcp(L, 50000, R, 443, true), out _);

            Packet Reply = Tcp(L, ProxyPort, R, 50000, Syn: true); // SYN-ACK from our listener

            Assert.AreEqual(Verdict.Reflect, Core.OnOutbound(Reply, out _));
            AssertEndpoints(Reply, R, 443, L, 50000);
        }

        [TestMethod]
        public void LocalProxyReplies_WithoutAFlow_AreDropped()
        {
            // Also what happens when someone on the network tries to connect to the proxy port directly.
            Assert.AreEqual(Verdict.Drop, Core.OnOutbound(Tcp(L, ProxyPort, IPAddress.Parse("6.6.6.6"), 50000, true), out _));
        }

        [TestMethod]
        public void TcpTarget_RequiresTheSameRemoteAddress()
        {
            Owners[50000] = RobloxPid;
            Core.OnOutbound(Tcp(L, 50000, R, 443, true), out _);

            Assert.IsFalse(Core.TryGetTcpTarget(IPAddress.Parse("6.6.6.6"), 50000, out _, out _));
            Assert.IsFalse(Core.TryGetTcpTarget(R, 50001, out _, out _));
        }

        [TestMethod]
        public void ReleasedFlow_IsForgotten()
        {
            Owners[50000] = RobloxPid;
            Core.OnOutbound(Tcp(L, 50000, R, 443, true), out _);

            Core.ReleaseTcp(50000);

            Assert.IsFalse(Core.TryGetTcpTarget(R, 50000, out _, out _));
            Assert.AreEqual(Verdict.Drop, Core.OnOutbound(Tcp(L, ProxyPort, R, 50000, false), out _));
            Assert.AreEqual(0, Core.TcpFlows);
        }

        [TestMethod]
        public void ProxiedConnectionWithoutASyn_IsDropped()
        {
            // A connection Roblox opened before the redirector started cannot be moved to the proxy; it must not go direct.
            Owners[50000] = RobloxPid;

            Assert.AreEqual(Verdict.Drop, Core.OnOutbound(Tcp(L, 50000, R, 443, Syn: false), out _));
        }

        [TestMethod]
        public void NewSyn_OnAReusedPort_ReplacesTheOldFlow()
        {
            Owners[50000] = RobloxPid;
            Core.OnOutbound(Tcp(L, 50000, R, 443, true), out _);
            Core.OnOutbound(Tcp(L, 50000, R, 80, true), out _);

            Core.TryGetTcpTarget(R, 50000, out IPEndPoint Target, out _);
            Assert.AreEqual(80, Target.Port);
        }

        [TestMethod]
        public void BlockedProcess_IsDropped()
        {
            Owners[50000] = BlockedPid;

            Assert.AreEqual(Verdict.Drop, Core.OnOutbound(Tcp(L, 50000, R, 443, true), out _));
            Assert.AreEqual(Verdict.Drop, Core.OnOutbound(Udp(50000, "x"), out _));
        }

        [TestMethod]
        public void Syns_AreJudgedOnAFreshTable_OtherPacketsMayUseTheCache()
        {
            Owners[50000] = OtherPid;

            Core.OnOutbound(Tcp(L, 50000, R, 443, true), out _);
            Core.OnOutbound(Tcp(L, 50000, R, 443, false), out _);

            CollectionAssert.AreEqual(new[] { true, false }, FreshLookups);
        }

        [TestMethod]
        public void PortWithNoProcess_Passes()
        {
            // Kernel-mode sockets (VPN drivers, SMB) have no owner process; they are never Roblox.
            Assert.AreEqual(Verdict.Pass, Core.OnOutbound(Udp(50000, "x"), out _));
        }

        // ---------------- IPv6 (cannot be relayed: dropped for proxied processes, so Roblox falls back to IPv4) ----------------

        private static readonly IPAddress L6 = IPAddress.Parse("2001:db8::10");

        [TestMethod]
        public void Ipv6_FromAProxiedOrBlockedProcess_IsDropped()
        {
            Owners[50000] = RobloxPid;
            Owners[50001] = BlockedPid;

            Assert.AreEqual(Verdict.Drop, Core.OnOutboundUnroutable(Packet.Tcp, L6, 50000, Syn: true));
            Assert.AreEqual(Verdict.Drop, Core.OnOutboundUnroutable(Packet.Udp, L6, 50001, Syn: false));
        }

        [TestMethod]
        public void Ipv6_FromOtherProcesses_Passes()
        {
            Owners[50000] = OtherPid;

            Assert.AreEqual(Verdict.Pass, Core.OnOutboundUnroutable(Packet.Tcp, L6, 50000, Syn: true));
            Assert.AreEqual(Verdict.Pass, Core.OnOutboundUnroutable(Packet.Udp, L6, 50002, Syn: false));
            CollectionAssert.AreEqual(new[] { true, false }, FreshLookups);
        }

        // ---------------- UDP ----------------

        [TestMethod]
        public void ProxiedUdp_IsHandedToTheRelay()
        {
            Owners[50000] = RobloxPid;

            Assert.AreEqual(Verdict.Udp, Core.OnOutbound(Udp(50000, "game"), out UdpSend Send));

            Assert.AreEqual(RobloxPid, Send.Pid);
            Assert.AreSame(Socks, Send.Route.Entry);
            Assert.AreEqual(new IPEndPoint(L, 50000), Send.Local);
            Assert.AreEqual(new IPEndPoint(R, 49152), Send.Target);
            Assert.AreEqual("game", Encoding.ASCII.GetString(Send.Payload));
        }
    }
}
