using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// Byte-level checks of what <see cref="SocksBridge"/> sends upstream, using <see cref="FakeSocksServer"/>.
    /// Hostnames use the reserved .invalid TLD: if anything resolved them locally the request would fail before
    /// reaching the fake, and Seen would be empty.
    /// </summary>
    [TestClass]
    public class ProxyWireTests
    {
        private const string LeakCheckUrl = "https://leak-check.invalid/";

        internal static ProxyEntry Entry(string Line)
        {
            Assert.IsTrue(ProxyEntry.TryParse(Line, out ProxyEntry E), Line);
            return E;
        }

        private static async Task<bool> RequestFails(ProxyEntry Upstream, string Url, int TimeoutMs = 5000)
        {
            using (var Bridge = new SocksBridge(Upstream))
            using (var Handler = new HttpClientHandler { Proxy = Bridge, UseProxy = true })
            using (var Client = new HttpClient(Handler) { Timeout = TimeSpan.FromMilliseconds(TimeoutMs) })
            {
                try { return !(await Client.GetAsync(Url)).IsSuccessStatusCode; } // e.g. the bridge's 405 for plain HTTP
                catch (Exception) { return true; }
            }
        }

        internal static async Task<SocksRequest> SingleSeen(FakeSocksServer Fake)
        {
            for (int i = 0; i < 50 && Fake.Seen.IsEmpty; i++) await Task.Delay(20); // the fake records just after replying

            Assert.AreEqual(1, Fake.Seen.Count, "expected exactly one request at the proxy");
            return Fake.Seen.Single();
        }

        /// <summary>Sends raw bytes to the bridge and returns the first chunk of its reply.</summary>
        private static async Task<string> RawExchange(int Port, string Request)
        {
            using (var Tcp = new TcpClient())
            {
                await Tcp.ConnectAsync(IPAddress.Loopback, Port);

                var S = Tcp.GetStream();
                byte[] Req = Encoding.ASCII.GetBytes(Request);

                await S.WriteAsync(Req, 0, Req.Length);

                var Buf = new byte[512];
                var Read = S.ReadAsync(Buf, 0, Buf.Length);

                if (await Task.WhenAny(Read, Task.Delay(5000)) != Read) return "<no reply>";

                return Encoding.ASCII.GetString(Buf, 0, Read.Result);
            }
        }

        private static string BasicAuth(SocksBridge Bridge)
        {
            var C = Bridge.Credentials.GetCredential(null, "Basic");
            return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{C.UserName}:{C.Password}"));
        }

        // ---------------- remote DNS ----------------

        [TestMethod]
        public async Task Socks5_SendsTheHostnameUnresolved_AndARefusalIsAnError()
        {
            using (var Fake = new FakeSocksServer())
            {
                Assert.IsTrue(await RequestFails(Entry($"socks5://127.0.0.1:{Fake.Port}"), LeakCheckUrl), "a refused tunnel must not produce a response");

                SocksRequest R = await SingleSeen(Fake);

                Assert.AreEqual(5, R.Version);
                Assert.AreEqual(1, R.Command, "CONNECT");
                Assert.AreEqual(3, R.AddressType, "ATYP 3 = domain name, resolved by the proxy (no local DNS)");
                Assert.AreEqual("leak-check.invalid", R.Host);
                Assert.AreEqual(443, R.Port);
            }
        }

        [TestMethod]
        public async Task ResolvableName_IsStillSentAsAName_NotAnIp()
        {
            using (var Fake = new FakeSocksServer())
            {
                await RequestFails(Entry($"socks5://127.0.0.1:{Fake.Port}"), "https://example.com/");

                SocksRequest R = await SingleSeen(Fake);

                Assert.AreEqual(3, R.AddressType);
                Assert.AreEqual("example.com", R.Host, "a local lookup would have sent an IP: a DNS leak");
            }
        }

        [TestMethod]
        public async Task Socks5h_BehavesLikeSocks5()
        {
            using (var Fake = new FakeSocksServer())
            {
                await RequestFails(Entry($"socks5h://127.0.0.1:{Fake.Port}"), LeakCheckUrl);

                Assert.AreEqual(3, (await SingleSeen(Fake)).AddressType);
            }
        }

        [TestMethod]
        public async Task Socks4_SendsTheHostnameUnresolved_As4a()
        {
            using (var Fake = new FakeSocksServer())
            {
                Assert.IsTrue(await RequestFails(Entry($"socks4://127.0.0.1:{Fake.Port}"), LeakCheckUrl));

                SocksRequest R = await SingleSeen(Fake);

                Assert.AreEqual(4, R.Version);
                Assert.AreEqual(3, R.AddressType, "SOCKS4a domain form");
                Assert.AreEqual("leak-check.invalid", R.Host);
            }
        }

        // ---------------- login ----------------

        [TestMethod]
        public async Task Socks5_WithLogin_SendsRfc1929Credentials()
        {
            using (var Fake = new FakeSocksServer { Login = "user:p@ss:word" })
            {
                await RequestFails(Entry($"socks5://user:p%40ss%3Aword@127.0.0.1:{Fake.Port}"), LeakCheckUrl);

                Assert.AreEqual("user", (await SingleSeen(Fake)).User);
                Assert.AreEqual(0, Fake.AuthFailures.Count);
            }
        }

        [TestMethod]
        public async Task Socks5_WrongPassword_FailsWithoutConnecting()
        {
            using (var Fake = new FakeSocksServer { Login = "user:right" })
            {
                Assert.IsTrue(await RequestFails(Entry($"socks5://user:wrong@127.0.0.1:{Fake.Port}"), LeakCheckUrl));

                await Task.Delay(200);
                Assert.AreEqual(0, Fake.Seen.Count, "no CONNECT after a refused login");
                Assert.AreEqual(1, Fake.AuthFailures.Count);
            }
        }

        // ---------------- what the bridge refuses ----------------

        [TestMethod]
        public async Task PlainHttp_IsRefusedByTheBridge_NeverForwarded()
        {
            using (var Fake = new FakeSocksServer())
            {
                Assert.IsTrue(await RequestFails(Entry($"socks5://127.0.0.1:{Fake.Port}"), "http://leak-check.invalid/"));

                await Task.Delay(200);
                Assert.AreEqual(0, Fake.Seen.Count, "plain HTTP must not be tunnelled or sent direct");
            }
        }

        [TestMethod]
        public async Task Bridge_AnswersNonConnectWith405()
        {
            using (var Fake = new FakeSocksServer())
            using (var Bridge = new SocksBridge(Entry($"socks5://127.0.0.1:{Fake.Port}")))
            {
                string Reply = await RawExchange(Bridge.Port, $"GET http://leak-check.invalid/ HTTP/1.1\r\nHost: leak-check.invalid\r\nProxy-Authorization: Basic {BasicAuth(Bridge)}\r\n\r\n");

                StringAssert.StartsWith(Reply, "HTTP/1.1 405");
            }
        }

        [TestMethod]
        public async Task Bridge_WithoutTheSecret_Answers407_AndOpensNoTunnel()
        {
            using (var Fake = new FakeSocksServer())
            using (var Bridge = new SocksBridge(Entry($"socks5://127.0.0.1:{Fake.Port}")))
            {
                string Reply = await RawExchange(Bridge.Port, "CONNECT leak-check.invalid:443 HTTP/1.1\r\nHost: leak-check.invalid:443\r\n\r\n");

                StringAssert.StartsWith(Reply, "HTTP/1.1 407");
                StringAssert.Contains(Reply, "Proxy-Authenticate: Basic");

                await Task.Delay(200);
                Assert.AreEqual(0, Fake.Seen.Count, "another local process must not be able to use the proxy");
            }
        }

        [TestMethod]
        public async Task Bridge_WithAWrongSecret_Answers407()
        {
            using (var Fake = new FakeSocksServer())
            using (var Bridge = new SocksBridge(Entry($"socks5://127.0.0.1:{Fake.Port}")))
            {
                string Wrong = Convert.ToBase64String(Encoding.UTF8.GetBytes("bridge:not-the-secret"));
                string Reply = await RawExchange(Bridge.Port, $"CONNECT leak-check.invalid:443 HTTP/1.1\r\nProxy-Authorization: Basic {Wrong}\r\n\r\n");

                StringAssert.StartsWith(Reply, "HTTP/1.1 407");
                Assert.AreEqual(0, Fake.Seen.Count);
            }
        }

        [TestMethod]
        public void EveryBridge_HasItsOwnRandomSecret()
        {
            var Upstream = Entry("socks5://127.0.0.1:1");

            using (var A = new SocksBridge(Upstream))
            using (var B = new SocksBridge(Upstream))
            {
                string SecretA = A.Credentials.GetCredential(null, "Basic").Password, SecretB = B.Credentials.GetCredential(null, "Basic").Password;

                Assert.IsTrue(SecretA.Length >= 32, "at least 128 bits, hex-encoded");
                Assert.AreNotEqual(SecretA, SecretB);
            }
        }

        [TestMethod]
        public async Task RestClient_ThroughTheBridge_AuthenticatesAndSendsTheName()
        {
            using (var Fake = new FakeSocksServer())
            using (var Bridge = new SocksBridge(Entry($"socks5://127.0.0.1:{Fake.Port}")))
            using (var Client = new RestClient(new RestClientOptions(LeakCheckUrl) { Proxy = Bridge, MaxTimeout = 5000 }))
            {
                RestResponse Response = await Client.ExecuteAsync(new RestRequest("x"));

                Assert.IsFalse(Response.IsSuccessful);
                Assert.AreEqual("leak-check.invalid", (await SingleSeen(Fake)).Host, "RestSharp must answer the bridge's 407 with its secret");
            }
        }

        [TestMethod]
        public async Task Bridge_OverItsConnectionCap_Answers503()
        {
            using (var Fake = new FakeSocksServer())
            using (var Bridge = new SocksBridge(Entry($"socks5://127.0.0.1:{Fake.Port}"), MaxConnections: 1))
            using (var Holder = new TcpClient())
            {
                await Holder.ConnectAsync(IPAddress.Loopback, Bridge.Port); // takes the only slot, sends nothing
                await Task.Delay(200);

                StringAssert.StartsWith(await RawExchange(Bridge.Port, "CONNECT a.invalid:443 HTTP/1.1\r\n\r\n"), "HTTP/1.1 503");
            }
        }

        [TestMethod]
        public async Task SocksProxyEnteredAsHttp_SuggestsSocks5()
        {
            // "host:port:user:pass" without a scheme means HTTP; many providers' ports speak only SOCKS5.
            using (var Fake = new FakeSocksServer { Login = "u:p" })
            {
                ProxyHealth.Result R = await ProxyHealth.CheckAsync(Entry($"127.0.0.1:{Fake.Port}:u:p"), "auth.roblox.com", 443, 5000);

                Assert.IsFalse(R.Ok);
                StringAssert.Contains(R.Error, "socks5://");
                Assert.IsFalse(R.Error.Contains("u:p"), "no credentials in the hint");
            }
        }

        // ---------------- tunnels ----------------

        /// <summary>A loopback server that answers "echo:" + whatever it first receives.</summary>
        internal static TcpListener StartEcho(out int Port)
        {
            var Echo = new TcpListener(IPAddress.Loopback, 0);
            Echo.Start();
            Port = ((IPEndPoint)Echo.LocalEndpoint).Port;

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient C;
                    try { C = await Echo.AcceptTcpClientAsync(); } catch (Exception) { return; }

                    _ = Task.Run(async () =>
                    {
                        using (C)
                        {
                            try
                            {
                                var S = C.GetStream();
                                var Buf = new byte[64];
                                int N = await S.ReadAsync(Buf, 0, Buf.Length);
                                byte[] Out = Encoding.ASCII.GetBytes("echo:" + Encoding.ASCII.GetString(Buf, 0, N));
                                await S.WriteAsync(Out, 0, Out.Length);
                                await S.ReadAsync(Buf, 0, Buf.Length); // hold the connection until the peer closes
                            }
                            catch (Exception) { }
                        }
                    });
                }
            });

            return Echo;
        }

        [TestMethod]
        public async Task OpenTunnel_RelaysBytesBothWays()
        {
            var Echo = StartEcho(out int EchoPort);

            try
            {
                using (var Fake = new FakeSocksServer { RelayToLoopback = true, Login = "u:p" })
                using (var Bridge = new SocksBridge(Entry($"socks5://u:p@127.0.0.1:{Fake.Port}")))
                using (var Tcp = new TcpClient())
                {
                    await Tcp.ConnectAsync(IPAddress.Loopback, Bridge.Port);

                    var S = Tcp.GetStream();
                    byte[] Connect = Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{EchoPort} HTTP/1.1\r\nHost: 127.0.0.1:{EchoPort}\r\nProxy-Authorization: Basic {BasicAuth(Bridge)}\r\n\r\nhello");
                    await S.WriteAsync(Connect, 0, Connect.Length); // "hello" arrives right after the head, before the 200

                    string Received = string.Empty;
                    var Buf = new byte[256];
                    var Deadline = DateTime.UtcNow.AddSeconds(5);

                    while (!Received.Contains("echo:hello") && DateTime.UtcNow < Deadline)
                    {
                        int N = await S.ReadAsync(Buf, 0, Buf.Length);
                        if (N == 0) break;
                        Received += Encoding.ASCII.GetString(Buf, 0, N);
                    }

                    StringAssert.StartsWith(Received, "HTTP/1.1 200");
                    StringAssert.Contains(Received, "echo:hello");
                    Assert.AreEqual(1, Fake.Seen.Count);
                }
            }
            finally { Echo.Stop(); }
        }

        [TestMethod]
        public async Task IdleTunnel_IsClosedAfterTheIdleTimeout()
        {
            var Echo = StartEcho(out int EchoPort);

            try
            {
                using (var Fake = new FakeSocksServer { RelayToLoopback = true })
                using (var Bridge = new SocksBridge(Entry($"socks5://127.0.0.1:{Fake.Port}"), IdleTimeoutMs: 500))
                using (var Tcp = new TcpClient())
                {
                    await Tcp.ConnectAsync(IPAddress.Loopback, Bridge.Port);

                    var S = Tcp.GetStream();
                    byte[] Connect = Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{EchoPort} HTTP/1.1\r\nProxy-Authorization: Basic {BasicAuth(Bridge)}\r\n\r\nhi");
                    await S.WriteAsync(Connect, 0, Connect.Length);

                    var Buf = new byte[256];
                    var Timer = Stopwatch.StartNew();
                    int N;

                    do
                    {
                        var Read = S.ReadAsync(Buf, 0, Buf.Length);
                        if (await Task.WhenAny(Read, Task.Delay(10000)) != Read) Assert.Fail("an idle tunnel was never closed");
                        try { N = Read.Result; } catch (AggregateException) { N = 0; }
                    }
                    while (N > 0);

                    Assert.IsTrue(Timer.Elapsed < TimeSpan.FromSeconds(5), $"took {Timer.Elapsed}");
                }
            }
            finally { Echo.Stop(); }
        }

        [TestMethod]
        public async Task ProxyDown_FailsQuickly_AndDoesNotGoDirect()
        {
            var Timer = Stopwatch.StartNew();

            // example.com would succeed if the request went direct; it must fail instead.
            Assert.IsTrue(await RequestFails(Entry($"socks5://127.0.0.1:{DeadPort()}"), "https://example.com/", 10000));
            Assert.IsTrue(Timer.Elapsed < TimeSpan.FromSeconds(8), $"took {Timer.Elapsed}");
        }

        internal static int DeadPort()
        {
            var L = new TcpListener(IPAddress.Loopback, 0);
            L.Start();
            int Port = ((IPEndPoint)L.LocalEndpoint).Port;
            L.Stop();
            return Port;
        }
    }
}
