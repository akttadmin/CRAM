using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using static RBX_Alt_Manager.Tests.ProxyWireTests;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// The real driver, end to end. This test process plays the Roblox client: its own non-loopback traffic is routed
    /// through a fake SOCKS5 server, which sends everything to a local echo server, so nothing reaches the internet.
    /// 203.0.113.1 is a documentation address (TEST-NET-3) that nothing answers on, so a reply proves redirection.
    /// Needs: an elevated prompt, the WinDivert files, and CRAM_REDIRECTOR_TESTS=1 (CRAM_WINDIVERT_DIR to point at
    /// them if they are not in a WinDivert folder next to the tests). Otherwise the tests are inconclusive.
    /// </summary>
    [TestClass]
    public class GameRedirectorLiveTests
    {
        private static readonly IPAddress Nowhere = IPAddress.Parse("203.0.113.1");
        private static readonly int Me = Process.GetCurrentProcess().Id;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            string Dir = Environment.GetEnvironmentVariable("CRAM_WINDIVERT_DIR");
            if (!string.IsNullOrEmpty(Dir)) WinDivertFiles.FolderOverride = Dir;
        }

        private static void RequireDriver()
        {
            if (Environment.GetEnvironmentVariable("CRAM_REDIRECTOR_TESTS") != "1") Assert.Inconclusive("set CRAM_REDIRECTOR_TESTS=1 to run the driver tests");
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) Assert.Inconclusive("needs an elevated prompt");

            string Problem = WinDivertFiles.Problem();
            if (Problem != null) Assert.Inconclusive(Problem);
        }

        private static async Task<T> Within<T>(Task<T> Work, int Ms = 8000)
        {
            Assert.AreSame(Work, await Task.WhenAny(Work, Task.Delay(Ms)), "timed out");
            return await Work;
        }

        private static GameRedirector Start(Func<int, GameRoute> RouteOfMe) =>
            new GameRedirector(Pid => Pid == Me ? RouteOfMe(Pid) : GameRoute.Pass, Msg => Trace.WriteLine(Msg));

        [TestMethod]
        public async Task Tcp_IsTunnelledThroughTheAccountsProxy()
        {
            RequireDriver();

            var Echo = StartEcho(out int EchoPort);

            try
            {
                using (var Fake = new FakeSocksServer { RedirectAllTo = new IPEndPoint(IPAddress.Loopback, EchoPort) })
                using (Start(_ => GameRoute.Via(Entry($"socks5://127.0.0.1:{Fake.Port}"), null)))
                using (var Client = new TcpClient())
                {
                    await Within(Client.ConnectAsync(Nowhere, 443).ContinueWith(T => { T.Wait(); return true; }));

                    var S = Client.GetStream();
                    await S.WriteAsync(Encoding.ASCII.GetBytes("hi"), 0, 2);

                    var Buf = new byte[7];
                    int Got = 0;
                    while (Got < 7) Got += await Within(S.ReadAsync(Buf, Got, 7 - Got));

                    Assert.AreEqual("echo:hi", Encoding.ASCII.GetString(Buf));
                    Assert.AreEqual(Nowhere, ((IPEndPoint)Client.Client.RemoteEndPoint).Address, "the client still sees the real server");

                    SocksRequest Req = await SingleSeen(Fake);
                    Assert.AreEqual("203.0.113.1", Req.Host);
                    Assert.AreEqual(443, Req.Port);
                }
            }
            finally { Echo.Stop(); }
        }

        [TestMethod]
        public async Task Udp_GoesThroughTheRelay_AndRepliesComeBackFromTheServer()
        {
            RequireDriver();

            using (var Echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                int EchoPort = ((IPEndPoint)Echo.Client.LocalEndPoint).Port;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                        {
                            var R = await Echo.ReceiveAsync();
                            byte[] Out = Encoding.ASCII.GetBytes("echo:" + Encoding.ASCII.GetString(R.Buffer));
                            await Echo.SendAsync(Out, Out.Length, R.RemoteEndPoint);
                        }
                    }
                    catch (Exception) { }
                });

                using (var Fake = new FakeSocksServer { Udp = true, RedirectAllTo = new IPEndPoint(IPAddress.Loopback, EchoPort) })
                using (Start(_ => GameRoute.Via(Entry($"socks5://127.0.0.1:{Fake.Port}"), null)))
                using (var Game = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
                {
                    byte[] Hello = Encoding.ASCII.GetBytes("hello");
                    await Game.SendAsync(Hello, Hello.Length, new IPEndPoint(Nowhere, 9999));

                    UdpReceiveResult Reply = await Within(Game.ReceiveAsync());

                    Assert.AreEqual("echo:hello", Encoding.ASCII.GetString(Reply.Buffer));
                    Assert.AreEqual(new IPEndPoint(Nowhere, 9999), Reply.RemoteEndPoint);
                    Assert.AreEqual("203.0.113.1:9999|hello", Fake.UdpSeen.First());
                }
            }
        }

        [TestMethod]
        public async Task BlockedProcess_CannotConnect_AndTheProxyIsNotUsed()
        {
            RequireDriver();

            using (var Fake = new FakeSocksServer { Udp = true })
            using (Start(_ => GameRoute.Blocked("test")))
            using (var Client = new TcpClient())
            {
                Task Connect = Client.ConnectAsync(Nowhere, 443);
                _ = Connect.ContinueWith(T => T.Exception, TaskContinuationOptions.OnlyOnFaulted);

                await Task.WhenAny(Connect, Task.Delay(3000));

                Assert.AreNotEqual(TaskStatus.RanToCompletion, Connect.Status, "a blocked process must not connect");
                Assert.AreEqual(0, Fake.Seen.Count);
            }
        }

        [TestMethod]
        public async Task OtherProcessesAreUnaffected()
        {
            RequireDriver();

            using (var Fake = new FakeSocksServer())
            using (new GameRedirector(Pid => GameRoute.Pass, Msg => Trace.WriteLine(Msg)))
            using (var Client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) })
            {
                var Response = await Client.GetAsync("http://www.msftconnecttest.com/connecttest.txt");

                Assert.IsTrue(Response.IsSuccessStatusCode);
                Assert.AreEqual(0, Fake.Seen.Count);
            }
        }
    }
}
