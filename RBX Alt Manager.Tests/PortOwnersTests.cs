using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>Which process owns a local port (how the redirector finds the Roblox process behind a packet).</summary>
    [TestClass]
    public class PortOwnersTests
    {
        private static readonly int Me = Process.GetCurrentProcess().Id;

        [TestMethod]
        public async Task OutboundTcpConnection_IsOwnedByThisProcess()
        {
            var Listener = new TcpListener(IPAddress.Loopback, 0);
            Listener.Start();

            try
            {
                using (var Client = new TcpClient())
                {
                    await Client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)Listener.LocalEndpoint).Port);

                    var Local = (IPEndPoint)Client.Client.LocalEndPoint;

                    Assert.AreEqual(Me, PortOwners.Snapshot(Packet.Tcp).Find(Local.Address, Local.Port));
                }
            }
            finally { Listener.Stop(); }
        }

        [TestMethod]
        public void UdpSocketBoundToAnyAddress_IsFoundForASpecificLocalAddress()
        {
            using (var Udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                int Port = ((IPEndPoint)Udp.Client.LocalEndPoint).Port;

                Assert.AreEqual(Me, PortOwners.Snapshot(Packet.Udp).Find(IPAddress.Parse("192.168.1.10"), Port), "packets carry the interface address, the socket is bound to 0.0.0.0");
            }
        }

        [TestMethod]
        public async Task Ipv6TcpConnection_IsOwnedByThisProcess()
        {
            var Listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            Listener.Start();

            try
            {
                using (var Client = new TcpClient(AddressFamily.InterNetworkV6))
                {
                    await Client.ConnectAsync(IPAddress.IPv6Loopback, ((IPEndPoint)Listener.LocalEndpoint).Port);

                    var Local = (IPEndPoint)Client.Client.LocalEndPoint;

                    Assert.AreEqual(Me, PortOwners.Snapshot(Packet.Tcp, V6: true).Find(Local.Address, Local.Port));
                    Assert.IsNull(PortOwners.Snapshot(Packet.Tcp).Find(IPAddress.Loopback, Local.Port), "IPv4 and IPv6 tables are separate");
                }
            }
            finally { Listener.Stop(); }
        }

        [TestMethod]
        public void Ipv6UdpSocketBoundToAny_IsFoundForASpecificAddress()
        {
            using (var Udp = new UdpClient(new IPEndPoint(IPAddress.IPv6Any, 0)))
            {
                int Port = ((IPEndPoint)Udp.Client.LocalEndPoint).Port;

                Assert.AreEqual(Me, PortOwners.Snapshot(Packet.Udp, V6: true).Find(IPAddress.Parse("2001:db8::10"), Port));
            }
        }

        [TestMethod]
        public void UnusedPort_HasNoOwner()
        {
            int Port;

            using (var Udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) Port = ((IPEndPoint)Udp.Client.LocalEndPoint).Port;

            Assert.IsNull(PortOwners.Snapshot(Packet.Udp).Find(IPAddress.Loopback, Port));
        }
    }
}
