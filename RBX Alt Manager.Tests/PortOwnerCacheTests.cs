using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System.Collections.Generic;
using System.Net;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// The port-owner tables are too slow to read for every packet, but a stale answer could let a Roblox packet out
    /// directly. These rules bound how stale an answer can be.
    /// </summary>
    [TestClass]
    public class PortOwnerCacheTests
    {
        private static readonly IPAddress L = IPAddress.Parse("192.168.1.10");

        private long Now;
        private int Reads;
        private List<(IPAddress, int, int)> Rows;
        private PortOwnerCache Cache;

        [TestInitialize]
        public void Setup()
        {
            Now = 1000; Reads = 0;
            Rows = new List<(IPAddress, int, int)>();
            Cache = new PortOwnerCache((Proto, V6) => { Reads++; return PortOwners.From(Rows); }, () => Now, MaxAgeMs: 1000);
        }

        [TestMethod]
        public void KnownPort_IsAnsweredFromTheSnapshot()
        {
            Rows.Add((IPAddress.Any, 5000, 42));

            Assert.AreEqual(42, Cache.Find(Packet.Udp, L, 5000, Fresh: false));
            Assert.AreEqual(42, Cache.Find(Packet.Udp, L, 5000, Fresh: false));
            Assert.AreEqual(1, Reads);
        }

        [TestMethod]
        public void NewPort_ForcesARead_SoAJustBoundSocketIsSeen()
        {
            Rows.Add((IPAddress.Any, 5000, 42));
            Cache.Find(Packet.Udp, L, 5000, false);

            Rows.Add((IPAddress.Any, 6000, 7)); // Roblox binds a new port after the snapshot

            Assert.AreEqual(7, Cache.Find(Packet.Udp, L, 6000, false));
            Assert.AreEqual(2, Reads);
        }

        [TestMethod]
        public void PortWithNoOwner_IsRememberedUntilTheSnapshotAges()
        {
            Assert.IsNull(Cache.Find(Packet.Udp, L, 6000, false)); // e.g. a kernel-mode socket
            Assert.IsNull(Cache.Find(Packet.Udp, L, 6000, false));
            Assert.AreEqual(1, Reads, "no read per packet for traffic without a user-mode owner");

            Now += 1001;
            Rows.Add((IPAddress.Any, 6000, 7));

            Assert.AreEqual(7, Cache.Find(Packet.Udp, L, 6000, false));
        }

        [TestMethod]
        public void SeveralPortsWithNoOwner_DoNotCauseARereadEachPacket()
        {
            for (int i = 0; i < 5; i++)
            {
                Cache.Find(Packet.Udp, L, 6000, false);
                Cache.Find(Packet.Udp, L, 6001, false);
            }

            Assert.AreEqual(2, Reads);
        }

        [TestMethod]
        public void OldSnapshot_IsReread()
        {
            Rows.Add((IPAddress.Any, 5000, 42));
            Cache.Find(Packet.Udp, L, 5000, false);

            Now += 1001;
            Rows.Clear();
            Rows.Add((IPAddress.Any, 5000, 7)); // the port changed hands

            Assert.AreEqual(7, Cache.Find(Packet.Udp, L, 5000, false));
        }

        [TestMethod]
        public void Fresh_AlwaysRereads()
        {
            Rows.Add((L, 5000, 42));
            Cache.Find(Packet.Tcp, L, 5000, false);

            Rows.Clear();
            Rows.Add((L, 5000, 7));

            Assert.AreEqual(7, Cache.Find(Packet.Tcp, L, 5000, Fresh: true), "a TCP SYN must never be judged on an old table");
        }

        [TestMethod]
        public void Ipv4AndIpv6_AreReadSeparately()
        {
            var C = new PortOwnerCache((Proto, V6) => PortOwners.From(V6 ? new[] { (IPAddress.IPv6Any, 5000, 6) } : new[] { (IPAddress.Any, 5000, 4) }), () => Now, 1000);

            Assert.AreEqual(4, C.Find(Packet.Udp, L, 5000, false));
            Assert.AreEqual(6, C.Find(Packet.Udp, IPAddress.Parse("2001:db8::10"), 5000, false));
        }

        [TestMethod]
        public void TcpAndUdp_AreSeparate()
        {
            var Seen = new List<byte>();
            var C = new PortOwnerCache((Proto, V6) => { Seen.Add(Proto); return PortOwners.From(Proto == Packet.Tcp ? new[] { (L, 5000, 1) } : new[] { (L, 5000, 2) }); }, () => Now, 1000);

            Assert.AreEqual(1, C.Find(Packet.Tcp, L, 5000, false));
            Assert.AreEqual(2, C.Find(Packet.Udp, L, 5000, false));
        }
    }
}
