using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using static RBX_Alt_Manager.Tests.ProxyWireTests;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>SOCKS5 UDP ASSOCIATE (RFC 1928 section 7): how the game client's UDP traffic reaches the proxy.</summary>
    [TestClass]
    public class Socks5UdpTests
    {
        /// <summary>A loopback UDP server that answers "echo:" + each datagram.</summary>
        private static UdpClient StartUdpEcho(out int Port)
        {
            var Echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)Echo.Client.LocalEndPoint).Port;

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    UdpReceiveResult R;
                    try { R = await Echo.ReceiveAsync(); } catch (Exception) { return; }
                    byte[] Out = Encoding.ASCII.GetBytes("echo:" + Encoding.ASCII.GetString(R.Buffer));
                    await Echo.SendAsync(Out, Out.Length, R.RemoteEndPoint);
                }
            });

            return Echo;
        }

        private static async Task<T> Within<T>(Task<T> Work, int Ms = 5000)
        {
            Assert.AreSame(Work, await Task.WhenAny(Work, Task.Delay(Ms)), "timed out");
            return await Work;
        }

        // ---------------- framing ----------------

        [TestMethod]
        public void Wrap_WritesTheRfc1928Header()
        {
            byte[] W = Socks5Udp.Wrap(IPAddress.Parse("128.116.1.2"), 0xC001, new byte[] { 0xAA });

            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1, 128, 116, 1, 2, 0xC0, 0x01, 0xAA }, W);
        }

        [TestMethod]
        public void Unwrap_RoundTrips()
        {
            Assert.IsTrue(Socks5Udp.TryUnwrap(Socks5Udp.Wrap(IPAddress.Parse("1.2.3.4"), 5, new byte[] { 9, 8 }), out IPEndPoint From, out byte[] Data));

            Assert.AreEqual(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 5), From);
            CollectionAssert.AreEqual(new byte[] { 9, 8 }, Data);
        }

        [TestMethod]
        public void Unwrap_RefusesFragments_AndTruncatedOrUnknownHeaders()
        {
            byte[] Fragment = Socks5Udp.Wrap(IPAddress.Parse("1.2.3.4"), 5, new byte[] { 1 });
            Fragment[2] = 1;

            Assert.IsFalse(Socks5Udp.TryUnwrap(Fragment, out _, out _), "fragments are refused, not reassembled");
            Assert.IsFalse(Socks5Udp.TryUnwrap(new byte[] { 0, 0, 0, 1, 1, 2 }, out _, out _));
            Assert.IsFalse(Socks5Udp.TryUnwrap(new byte[] { 0, 0, 0, 9, 1, 2, 3, 4, 0, 1 }, out _, out _));
        }

        // ---------------- association ----------------

        [TestMethod]
        public async Task Association_RelaysDatagramsBothWays()
        {
            using (var Echo = StartUdpEcho(out int EchoPort))
            using (var Fake = new FakeSocksServer { Udp = true, Login = "u:p" })
            using (var Udp = await Socks5Udp.OpenAsync(Entry($"socks5://u:p@127.0.0.1:{Fake.Port}"), 5000))
            {
                await Udp.SendAsync(IPAddress.Loopback, EchoPort, Encoding.ASCII.GetBytes("ping"));

                var Reply = await Within(Udp.ReceiveAsync());

                Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, EchoPort), Reply.From);
                Assert.AreEqual("echo:ping", Encoding.ASCII.GetString(Reply.Payload));
                Assert.AreEqual($"127.0.0.1:{EchoPort}|ping", Fake.UdpSeen.Single());
                Assert.AreEqual(3, Fake.Seen.Single().Command, "exactly one UDP ASSOCIATE");
            }
        }

        [TestMethod]
        public async Task UnspecifiedRelayAddress_IsReplacedByTheProxysAddress()
        {
            using (var Fake = new FakeSocksServer { Udp = true, UdpReplyUnspecified = true })
            using (var Udp = await Socks5Udp.OpenAsync(Entry($"socks5://127.0.0.1:{Fake.Port}"), 5000))
                Assert.AreEqual(IPAddress.Loopback, Udp.Relay.Address);
        }

        [TestMethod]
        public async Task TcpOnlyProxy_FailsClearly()
        {
            using (var Fake = new FakeSocksServer { Udp = false })
            {
                var Ex = await AssertFails(() => Socks5Udp.OpenAsync(Entry($"socks5://127.0.0.1:{Fake.Port}"), 5000));

                StringAssert.Contains(Ex.Message, "does not support UDP");
            }
        }

        [DataTestMethod]
        [DataRow("http")]
        [DataRow("socks4")]
        public async Task NonSocks5Proxy_IsRefused_WithoutConnecting(string Scheme)
        {
            using (var Fake = new FakeSocksServer { Udp = true })
            {
                var Ex = await AssertFails(() => Socks5Udp.OpenAsync(Entry($"{Scheme}://127.0.0.1:{Fake.Port}"), 5000));

                StringAssert.Contains(Ex.Message, "SOCKS5");
                await Task.Delay(100);
                Assert.AreEqual(0, Fake.Seen.Count);
            }
        }

        [TestMethod]
        public async Task WrongPassword_FailsClearly()
        {
            using (var Fake = new FakeSocksServer { Udp = true, Login = "u:right" })
            {
                var Ex = await AssertFails(() => Socks5Udp.OpenAsync(Entry($"socks5://u:hunter2@127.0.0.1:{Fake.Port}"), 5000));

                StringAssert.Contains(Ex.Message, "rejected the username or password");
                Assert.IsFalse(Ex.Message.Contains("hunter2"));
            }
        }

        [TestMethod]
        public async Task DatagramsNotFromTheRelay_AreDropped()
        {
            using (var Echo = StartUdpEcho(out int EchoPort))
            using (var Fake = new FakeSocksServer { Udp = true })
            using (var Udp = await Socks5Udp.OpenAsync(Entry($"socks5://127.0.0.1:{Fake.Port}"), 5000))
            using (var Stranger = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                byte[] Spoof = Socks5Udp.Wrap(IPAddress.Parse("6.6.6.6"), 66, Encoding.ASCII.GetBytes("spoof"));
                await Stranger.SendAsync(Spoof, Spoof.Length, new IPEndPoint(IPAddress.Loopback, Udp.LocalPort));
                await Task.Delay(100);
                await Udp.SendAsync(IPAddress.Loopback, EchoPort, Encoding.ASCII.GetBytes("real"));

                Assert.AreEqual("echo:real", Encoding.ASCII.GetString((await Within(Udp.ReceiveAsync())).Payload));
            }
        }

        [TestMethod]
        public async Task ProxyHealth_ReportsUdpSupport()
        {
            using (var WithUdp = new FakeSocksServer { Udp = true })
            using (var TcpOnly = new FakeSocksServer { Udp = false })
            {
                Assert.IsTrue((await ProxyHealth.CheckUdpAsync(Entry($"socks5://127.0.0.1:{WithUdp.Port}"), 5000)).Ok);

                ProxyHealth.Result No = await ProxyHealth.CheckUdpAsync(Entry($"socks5://127.0.0.1:{TcpOnly.Port}"), 5000);
                Assert.IsFalse(No.Ok);
                StringAssert.Contains(No.Error, "does not support UDP");
            }
        }

        private static async Task<Exception> AssertFails(Func<Task> Work)
        {
            try { await Work(); }
            catch (IOException Ex) { return Ex; }

            Assert.Fail("expected an IOException");
            return null;
        }
    }
}
