using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using static RBX_Alt_Manager.Tests.ProxyWireTests;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>The ends of the redirector that carry data: the local TCP listener and the per-socket UDP relays.</summary>
    [TestClass]
    public class GameRelayTests
    {
        private static async Task<T> Within<T>(Task<T> Work, int Ms = 5000)
        {
            Assert.AreSame(Work, await Task.WhenAny(Work, Task.Delay(Ms)), "timed out");
            return await Work;
        }

        private static UdpClient UdpEcho(out int Port, ConcurrentQueue<string> Got = null)
        {
            var Echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)Echo.Client.LocalEndPoint).Port;

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    UdpReceiveResult R;
                    try { R = await Echo.ReceiveAsync(); } catch (Exception) { return; }
                    Got?.Enqueue(Encoding.ASCII.GetString(R.Buffer));
                    byte[] Out = Encoding.ASCII.GetBytes("echo:" + Encoding.ASCII.GetString(R.Buffer));
                    await Echo.SendAsync(Out, Out.Length, R.RemoteEndPoint);
                }
            });

            return Echo;
        }

        // ---------------- TCP listener ----------------

        [TestMethod]
        public async Task ReflectedConnection_IsTunnelledToItsRealTarget()
        {
            var Echo = StartEcho(out int EchoPort);
            var Released = new ConcurrentQueue<int>();

            try
            {
                using (var Fake = new FakeSocksServer { RelayToLoopback = true })
                {
                    ProxyEntry Proxy = Entry($"socks5://127.0.0.1:{Fake.Port}");

                    using (var Listener = new GameTcpProxy(IPAddress.Loopback,
                        Remote => Tuple.Create(new IPEndPoint(IPAddress.Loopback, EchoPort), GameRoute.Via(Proxy, null)),
                        Released.Enqueue))
                    {
                        var Tunnelled = new ConcurrentQueue<string>();
                        Listener.Tunnelled += (Target, Route) => Tunnelled.Enqueue($"{Target}|{Route.Entry.Port}");

                        int ClientPort;

                        using (var Client = new TcpClient())
                        {
                            await Client.ConnectAsync(IPAddress.Loopback, Listener.Port);
                            ClientPort = ((IPEndPoint)Client.Client.LocalEndPoint).Port;

                            var S = Client.GetStream();
                            await S.WriteAsync(Encoding.ASCII.GetBytes("hi"), 0, 2);

                            var Buf = new byte[7];
                            int Got = 0;
                            while (Got < 7) Got += await Within(S.ReadAsync(Buf, Got, 7 - Got));

                            Assert.AreEqual("echo:hi", Encoding.ASCII.GetString(Buf));
                        }

                        SocksRequest Req = await SingleSeen(Fake);
                        Assert.AreEqual(1, Req.Command);
                        Assert.AreEqual(EchoPort, Req.Port);

                        for (int i = 0; i < 50 && Released.IsEmpty; i++) await Task.Delay(50);
                        Assert.AreEqual(ClientPort, Released.Single(), "the flow is released when the connection ends");
                        Assert.AreEqual($"127.0.0.1:{EchoPort}|{Fake.Port}", Tunnelled.Single(), "a successful tunnel is reported (for the log)");
                    }
                }
            }
            finally { Echo.Stop(); }
        }

        [TestMethod]
        public async Task UnknownConnection_IsClosed_WithoutTouchingTheProxy()
        {
            using (var Fake = new FakeSocksServer { RelayToLoopback = true })
            using (var Listener = new GameTcpProxy(IPAddress.Loopback, Remote => null, _ => { }))
            using (var Client = new TcpClient())
            {
                await Client.ConnectAsync(IPAddress.Loopback, Listener.Port);

                int Read;
                try { Read = await Within(Client.GetStream().ReadAsync(new byte[1], 0, 1)); }
                catch (IOException) { Read = 0; }

                Assert.AreEqual(0, Read);
                Assert.AreEqual(0, Fake.Seen.Count);
            }
        }

        [TestMethod]
        public async Task ProxyFailure_ClosesTheClient()
        {
            using (var Fake = new FakeSocksServer { RelayToLoopback = false }) // refuses every CONNECT
            using (var Listener = new GameTcpProxy(IPAddress.Loopback,
                Remote => Tuple.Create(new IPEndPoint(IPAddress.Parse("128.116.1.2"), 443), GameRoute.Via(Entry($"socks5://127.0.0.1:{Fake.Port}"), null)),
                _ => { }))
            using (var Client = new TcpClient())
            {
                await Client.ConnectAsync(IPAddress.Loopback, Listener.Port);

                int Read;
                try { Read = await Within(Client.GetStream().ReadAsync(new byte[1], 0, 1)); }
                catch (IOException) { Read = 0; }

                Assert.AreEqual(0, Read);
            }
        }

        // ---------------- UDP relays ----------------

        private static UdpSend Send(ProxyEntry Proxy, int LocalPort, int TargetPort, string Text, int Pid = 100) => new UdpSend
        {
            Pid = Pid,
            Route = GameRoute.Via(Proxy, null),
            Local = new IPEndPoint(IPAddress.Parse("192.168.1.10"), LocalPort),
            Target = new IPEndPoint(IPAddress.Loopback, TargetPort),
            Payload = Encoding.ASCII.GetBytes(Text),
        };

        [TestMethod]
        public async Task Datagram_GoesThroughTheRelay_AndTheReplyIsDeliveredToItsSocket()
        {
            var Delivered = new TaskCompletionSource<string>();

            using (UdpEcho(out int EchoPort))
            using (var Fake = new FakeSocksServer { Udp = true })
            using (var Relays = new GameUdpRelays((Local, From, Data) => Delivered.TrySetResult($"{Local}|{From}|{Encoding.ASCII.GetString(Data)}")))
            {
                Relays.Send(Send(Entry($"socks5://127.0.0.1:{Fake.Port}"), 50000, EchoPort, "ping"));

                Assert.AreEqual($"192.168.1.10:50000|127.0.0.1:{EchoPort}|echo:ping", await Within(Delivered.Task));
            }
        }

        [TestMethod]
        public async Task EachClientSocket_GetsItsOwnAssociation()
        {
            var Delivered = new ConcurrentQueue<string>();

            using (UdpEcho(out int EchoPort))
            using (var Fake = new FakeSocksServer { Udp = true })
            using (var Relays = new GameUdpRelays((Local, From, Data) => Delivered.Enqueue($"{Local.Port}|{Encoding.ASCII.GetString(Data)}")))
            {
                ProxyEntry Proxy = Entry($"socks5://127.0.0.1:{Fake.Port}");

                Relays.Send(Send(Proxy, 50000, EchoPort, "a"));
                Relays.Send(Send(Proxy, 50000, EchoPort, "b"));
                Relays.Send(Send(Proxy, 50001, EchoPort, "c"));

                for (int i = 0; i < 100 && Delivered.Count < 3; i++) await Task.Delay(50);

                CollectionAssert.AreEquivalent(new[] { "50000|echo:a", "50000|echo:b", "50001|echo:c" }, Delivered.ToArray());
                Assert.AreEqual(2, Fake.Seen.Count(R => R.Command == 3));
                Assert.AreEqual(2, Relays.Count);
            }
        }

        [TestMethod]
        public async Task ProxyWithoutUdp_DropsTheDatagrams_NeverSendsThemDirect()
        {
            var Got = new ConcurrentQueue<string>();
            var Delivered = new ConcurrentQueue<string>();

            using (UdpEcho(out int EchoPort, Got))
            using (var Fake = new FakeSocksServer { Udp = false })
            using (var Relays = new GameUdpRelays((Local, From, Data) => Delivered.Enqueue("x")))
            {
                Relays.Send(Send(Entry($"socks5://127.0.0.1:{Fake.Port}"), 50000, EchoPort, "ping"));

                await Task.Delay(500);

                Assert.AreEqual(0, Got.Count);
                Assert.AreEqual(0, Delivered.Count);
            }
        }

        [TestMethod]
        public async Task Dispose_EndsTheAssociations()
        {
            using (UdpEcho(out int EchoPort))
            using (var Fake = new FakeSocksServer { Udp = true })
            {
                var Delivered = new TaskCompletionSource<bool>();
                var Relays = new GameUdpRelays((Local, From, Data) => Delivered.TrySetResult(true));

                Relays.Send(Send(Entry($"socks5://127.0.0.1:{Fake.Port}"), 50000, EchoPort, "ping"));
                await Within(Delivered.Task);

                Relays.Dispose();

                Assert.AreEqual(0, Relays.Count);
            }
        }
    }
}
