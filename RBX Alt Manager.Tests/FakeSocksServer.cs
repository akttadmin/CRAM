using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>One request as the proxy saw it on the wire.</summary>
    public sealed class SocksRequest
    {
        public int Version;      // 4 or 5
        public byte Command;     // 1 = CONNECT
        public byte AddressType; // SOCKS5: 1 IPv4, 3 domain, 4 IPv6. SOCKS4: 1 IPv4, 3 domain (4a)
        public string Host;
        public int Port;
        public string User;
    }

    /// <summary>
    /// Loopback SOCKS4/4a/5 server for tests (modelled on Rove's fake::start). It records every request in
    /// <see cref="Seen"/> and then refuses it, so nothing ever leaves the machine.
    /// </summary>
    public sealed class FakeSocksServer : IDisposable
    {
        private readonly TcpListener Listener = new TcpListener(IPAddress.Loopback, 0);

        public readonly ConcurrentQueue<SocksRequest> Seen = new ConcurrentQueue<SocksRequest>();
        public readonly ConcurrentQueue<string> AuthFailures = new ConcurrentQueue<string>();

        /// <summary>"user:pass" to require RFC 1929 login, or null for no auth.</summary>
        public string Login;

        public FakeSocksServer()
        {
            Listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        public int Port => ((IPEndPoint)Listener.LocalEndpoint).Port;

        private async Task AcceptLoop()
        {
            while (true)
            {
                TcpClient Client;

                try { Client = await Listener.AcceptTcpClientAsync(); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
                catch (InvalidOperationException) { return; }

                _ = Task.Run(() => Serve(Client));
            }
        }

        private async Task Serve(TcpClient Client)
        {
            try
            {
                using (Client)
                using (var S = Client.GetStream())
                {
                    byte Version = (await ReadExact(S, 1))[0];

                    if (Version == 5) await Serve5(S);
                    else if (Version == 4) await Serve4(S);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private async Task Serve5(Stream S)
        {
            byte[] Methods = await ReadExact(S, (await ReadExact(S, 1))[0]);
            byte Want = Login == null ? (byte)0x00 : (byte)0x02;

            if (Array.IndexOf(Methods, Want) < 0) { await Write(S, 5, 0xFF); return; }

            await Write(S, 5, Want);

            string User = null;

            if (Login != null)
            {
                await ReadExact(S, 1); // sub-negotiation version
                User = Encoding.UTF8.GetString(await ReadExact(S, (await ReadExact(S, 1))[0]));
                string Pass = Encoding.UTF8.GetString(await ReadExact(S, (await ReadExact(S, 1))[0]));
                bool Ok = Login == $"{User}:{Pass}";

                await Write(S, 1, (byte)(Ok ? 0 : 1));

                if (!Ok) { AuthFailures.Enqueue(User); return; }
            }

            byte[] Req = await ReadExact(S, 4); // VER CMD RSV ATYP
            string Host;

            if (Req[3] == 1) Host = new IPAddress(await ReadExact(S, 4)).ToString();
            else if (Req[3] == 4) Host = new IPAddress(await ReadExact(S, 16)).ToString();
            else if (Req[3] == 3) Host = Encoding.ASCII.GetString(await ReadExact(S, (await ReadExact(S, 1))[0]));
            else return;

            byte[] P = await ReadExact(S, 2);

            int Port = (P[0] << 8) | P[1];

            Seen.Enqueue(new SocksRequest { Version = 5, Command = Req[1], AddressType = Req[3], Host = Host, Port = Port, User = User });

            if (Req[1] == 3) { await ServeUdpAssociate(S); return; }

            // Relay only to loopback, so tests never reach the internet.
            if (RedirectAllTo != null || RelayToLoopback && (Host == "127.0.0.1" || Host == "localhost"))
            {
                using (var Target = new TcpClient())
                {
                    if (RedirectAllTo != null) await Target.ConnectAsync(RedirectAllTo.Address, RedirectAllTo.Port);
                    else await Target.ConnectAsync(IPAddress.Loopback, Port);
                    await Write(S, 5, 0, 0, 1, 0, 0, 0, 0, 0, 0);

                    var T = Target.GetStream();
                    await Task.WhenAny(S.CopyToAsync(T), T.CopyToAsync(S));
                }

                return;
            }

            await Write(S, 5, 2, 0, 1, 0, 0, 0, 0, 0, 0); // REP 02: connection not allowed by ruleset
        }

        /// <summary>When true, CONNECTs to 127.0.0.1/localhost are really relayed (everything else is still refused).</summary>
        public bool RelayToLoopback;

        /// <summary>
        /// When set, every CONNECT and every UDP datagram goes to this (loopback) endpoint whatever the requested target,
        /// and UDP replies are labelled as coming from the requested target. Lets tests use real-looking addresses offline.
        /// </summary>
        public IPEndPoint RedirectAllTo;

        /// <summary>When true, UDP ASSOCIATE is served with a loopback relay (only loopback targets); otherwise it gets REP 07, like a TCP-only proxy.</summary>
        public bool Udp;

        /// <summary>When true the ASSOCIATE reply names 0.0.0.0 as the relay address (the client must use the proxy's own IP), else 127.0.0.1.</summary>
        public bool UdpReplyUnspecified = true;

        /// <summary>Datagrams the relay received from the client, as (target host:port, payload text).</summary>
        public readonly ConcurrentQueue<string> UdpSeen = new ConcurrentQueue<string>();

        private async Task ServeUdpAssociate(Stream S)
        {
            if (!Udp) { await Write(S, 5, 7, 0, 1, 0, 0, 0, 0, 0, 0); return; } // REP 07: command not supported

            using (var Relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                int RelayPort = ((IPEndPoint)Relay.Client.LocalEndPoint).Port;
                byte A = (byte)(UdpReplyUnspecified ? 0 : 127), D = (byte)(UdpReplyUnspecified ? 0 : 1);

                await Write(S, 5, 0, 0, 1, A, 0, 0, D, (byte)(RelayPort >> 8), (byte)RelayPort);

                IPEndPoint Client = null, LastTarget = null;

                Task Pump = Task.Run(async () =>
                {
                    while (true)
                    {
                        UdpReceiveResult R;
                        try { R = await Relay.ReceiveAsync(); } catch (Exception) { return; }

                        if (Client == null || R.RemoteEndPoint.Equals(Client))
                        {
                            // From the client: 00 00 FRAG 01 addr(4) port(2) data
                            Client = R.RemoteEndPoint;
                            byte[] B = R.Buffer;
                            if (B.Length < 10 || B[2] != 0 || B[3] != 1) continue;

                            var Target = new IPEndPoint(new IPAddress(new[] { B[4], B[5], B[6], B[7] }), B[8] << 8 | B[9]);
                            byte[] Data = new byte[B.Length - 10];
                            Buffer.BlockCopy(B, 10, Data, 0, Data.Length);

                            UdpSeen.Enqueue($"{Target}|{Encoding.ASCII.GetString(Data)}");

                            LastTarget = Target;
                            if (RedirectAllTo != null) await Relay.SendAsync(Data, Data.Length, RedirectAllTo);
                            else if (IPAddress.IsLoopback(Target.Address)) await Relay.SendAsync(Data, Data.Length, Target);
                        }
                        else
                        {
                            // From a target: wrap and hand back to the client.
                            IPEndPoint Sender = RedirectAllTo != null && LastTarget != null ? LastTarget : R.RemoteEndPoint; // pretend the reply came from the requested target
                            byte[] Addr = Sender.Address.GetAddressBytes();
                            byte[] Out = new byte[10 + R.Buffer.Length];
                            Out[3] = 1;
                            Buffer.BlockCopy(Addr, 0, Out, 4, 4);
                            Out[8] = (byte)(Sender.Port >> 8); Out[9] = (byte)Sender.Port;
                            Buffer.BlockCopy(R.Buffer, 0, Out, 10, R.Buffer.Length);
                            await Relay.SendAsync(Out, Out.Length, Client);
                        }
                    }
                });

                // RFC 1928: the association lives as long as the control connection.
                try { while (await S.ReadAsync(new byte[1], 0, 1) > 0) { } } catch (Exception) { }
            }
        }

        private async Task Serve4(Stream S)
        {
            byte[] Head = await ReadExact(S, 7); // CD DSTPORT(2) DSTIP(4)
            string User = await ReadNulTerminated(S);
            bool Is4a = Head[3] == 0 && Head[4] == 0 && Head[5] == 0 && Head[6] != 0;
            string Host = Is4a ? await ReadNulTerminated(S) : new IPAddress(new[] { Head[3], Head[4], Head[5], Head[6] }).ToString();

            Seen.Enqueue(new SocksRequest { Version = 4, Command = Head[0], AddressType = (byte)(Is4a ? 3 : 1), Host = Host, Port = (Head[1] << 8) | Head[2], User = User });

            await Write(S, 0, 0x5B, 0, 0, 0, 0, 0, 0); // 0x5B: request rejected
        }

        private static async Task<string> ReadNulTerminated(Stream S)
        {
            var Sb = new StringBuilder();

            for (byte B; (B = (await ReadExact(S, 1))[0]) != 0;) Sb.Append((char)B);

            return Sb.ToString();
        }

        private static Task Write(Stream S, params byte[] B) => S.WriteAsync(B, 0, B.Length);

        private static async Task<byte[]> ReadExact(Stream S, int N)
        {
            var Buf = new byte[N];

            for (int Got = 0; Got < N;)
            {
                int R = await S.ReadAsync(Buf, Got, N - Got);

                if (R == 0) throw new EndOfStreamException();

                Got += R;
            }

            return Buf;
        }

        public void Dispose() => Listener.Stop();
    }
}
