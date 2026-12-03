using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// A local HTTP CONNECT proxy on 127.0.0.1 that tunnels each connection through one upstream proxy.
    /// HttpClient, RestSharp and Chromium all speak HTTP CONNECT, so they can use any upstream type through it.
    ///
    /// Guarantees (each pinned by a loopback test in ProxyWireTests):
    ///  - Target host names go to the upstream unresolved: SOCKS5 ATYP 3, SOCKS4a, or the CONNECT line for HTTP
    ///    proxies. Nothing here resolves a target name locally. (The upstream proxy's own host name is resolved
    ///    locally by the OS, which reveals only that this proxy is used; enter proxies as IPs to avoid even that.)
    ///  - Only CONNECT is accepted, so plain http:// requests can neither be tunnelled nor leak direct (405).
    ///  - Every request must carry this bridge's random secret as Proxy-Authorization: Basic, or it gets 407.
    ///    Without it, any local process could use the bridge to borrow the account's proxy.
    ///  - Connections are capped (503 when full) and every stage has a timeout, including idle tunnels.
    /// </summary>
    internal sealed class SocksBridge : IWebProxy, IDisposable
    {
        private const int MaxHeadBytes = 8192;

        /// <summary>The Basic-auth user name clients present; the password is <see cref="Secret"/>.</summary>
        public const string BridgeUser = "bridge";

        private readonly ProxyEntry Upstream;
        private readonly TcpListener Listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly SemaphoreSlim Slots;
        private readonly int HandshakeTimeoutMs, IdleTimeoutMs;
        private readonly string ExpectedAuthorization;
        private readonly NetworkCredential BridgeCredential;
        private volatile bool Disposed;

        public SocksBridge(ProxyEntry Upstream, int MaxConnections = 64, int HandshakeTimeoutMs = 15000, int IdleTimeoutMs = 120000)
        {
            this.Upstream = Upstream ?? throw new ArgumentNullException(nameof(Upstream));
            this.HandshakeTimeoutMs = HandshakeTimeoutMs;
            this.IdleTimeoutMs = IdleTimeoutMs;
            Slots = new SemaphoreSlim(MaxConnections, MaxConnections);

            Secret = NewSecret();
            BridgeCredential = new NetworkCredential(BridgeUser, Secret);
            ExpectedAuthorization = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BridgeUser}:{Secret}"));

            Listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        public int Port => ((IPEndPoint)Listener.LocalEndpoint).Port;

        /// <summary>host:port to hand to Chromium's --proxy-server.</summary>
        public string Authority => $"127.0.0.1:{Port}";

        /// <summary>This bridge's 128-bit random secret, hex-encoded. Chromium needs it to answer the 407.</summary>
        public string Secret { get; }

        /// <summary>The bridge's own login (not the upstream's). HttpClient and RestSharp send it after the 407.</summary>
        public ICredentials Credentials
        {
            get => BridgeCredential;
            set { /* fixed: the bridge only accepts its own secret */ }
        }

        public Uri GetProxy(Uri Destination) => new Uri($"http://{Authority}");

        public bool IsBypassed(Uri Host) => false;

        /// <summary>Safe to log: names the upstream by host:port only.</summary>
        public override string ToString() => $"bridge {Authority} -> {Upstream}";

        public void Dispose()
        {
            Disposed = true;
            Listener.Stop();
        }

        private static string NewSecret()
        {
            var Bytes = new byte[16];

            using (var Rng = new RNGCryptoServiceProvider()) Rng.GetBytes(Bytes);

            return BitConverter.ToString(Bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        // ---------------- local side ----------------

        private async Task AcceptLoop()
        {
            while (!Disposed)
            {
                TcpClient Client;

                try { Client = await Listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
                catch (InvalidOperationException) { return; }

                if (!Slots.Wait(0))
                {
                    _ = RejectAndClose(Client, "503 Service Unavailable");
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try { await Handle(Client).ConfigureAwait(false); }
                    catch (Exception) { /* a broken tunnel only affects its own request */ }
                    finally { Client.Dispose(); Slots.Release(); }
                });
            }
        }

        private static async Task RejectAndClose(TcpClient Client, string Status)
        {
            using (Client)
            {
                try { await Reply(Client.GetStream(), Status).ConfigureAwait(false); } catch (Exception) { }
            }
        }

        private async Task Handle(TcpClient Client)
        {
            NetworkStream Local = Client.GetStream();

            var Head = await WithTimeout(ReadHead(Local), HandshakeTimeoutMs).ConfigureAwait(false);

            if (Head == null) { await Reply(Local, "400 Bad Request").ConfigureAwait(false); return; }

            string[] Lines = Encoding.ASCII.GetString(Head.Item1, 0, Head.Item3).Split(new[] { "\r\n" }, StringSplitOptions.None);

            if (!IsAuthorized(Lines))
            {
                await Reply(Local, "407 Proxy Authentication Required", $"Proxy-Authenticate: Basic realm=\"{BridgeUser}\"\r\n").ConfigureAwait(false);
                return;
            }

            string[] Parts = Lines[0].Split(' ');

            if (Parts.Length != 3 || !Parts[0].Equals("CONNECT", StringComparison.Ordinal)) { await Reply(Local, "405 Method Not Allowed").ConfigureAwait(false); return; }
            if (!TrySplitTarget(Parts[1], out string Host, out int TargetPort)) { await Reply(Local, "400 Bad Request").ConfigureAwait(false); return; }

            TcpClient Remote;

            try { Remote = await OpenTunnelAsync(Upstream, Host, TargetPort, HandshakeTimeoutMs).ConfigureAwait(false); }
            catch (IOException Ex)
            {
                Program.Logger?.Warn($"Proxy {Upstream} could not open a tunnel to {Host}:{TargetPort}: {Ex.Message}");
                await Reply(Local, "502 Bad Gateway").ConfigureAwait(false);
                return;
            }

            using (Remote)
            {
                NetworkStream RemoteStream = Remote.GetStream();

                await Reply(Local, "200 Connection Established").ConfigureAwait(false);

                if (Head.Item2 > Head.Item3) // bytes the client sent right after the CONNECT head
                    await RemoteStream.WriteAsync(Head.Item1, Head.Item3, Head.Item2 - Head.Item3).ConfigureAwait(false);

                await Splice(Client, Local, Remote, RemoteStream).ConfigureAwait(false);
            }
        }

        private bool IsAuthorized(string[] HeadLines)
        {
            const string Header = "Proxy-Authorization:";

            for (int i = 1; i < HeadLines.Length; i++)
            {
                string Line = HeadLines[i];

                if (!Line.StartsWith(Header, StringComparison.OrdinalIgnoreCase)) continue;

                string Value = Line.Substring(Header.Length).Trim();

                if (!Value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;

                return FixedTimeEquals(Value.Substring(6).Trim(), ExpectedAuthorization);
            }

            return false;
        }

        /// <summary>Compares without stopping at the first difference, so timing does not reveal how much of a guess was right.</summary>
        private static bool FixedTimeEquals(string A, string B)
        {
            int Diff = A.Length ^ B.Length;

            for (int i = 0; i < A.Length && i < B.Length; i++) Diff |= A[i] ^ B[i];

            return Diff == 0;
        }

        // ---------------- upstream side ----------------

        /// <summary>
        /// Connects to <paramref name="Upstream"/> and asks it for a tunnel to Host:Port, sending the name unresolved.
        /// Dialing and the handshake share one deadline. On failure throws an IOException whose message names the
        /// cause in plain words and never contains the proxy's credentials.
        /// </summary>
        internal static async Task<TcpClient> OpenTunnelAsync(ProxyEntry Upstream, string Host, int Port, int TimeoutMs)
        {
            var Remote = new TcpClient();

            try
            {
                Task Work = Dial(Remote, Upstream).ContinueWith(T =>
                {
                    if (T.IsFaulted) throw new IOException($"could not reach the proxy ({Describe(T.Exception.GetBaseException())})");
                    return Handshake(Upstream, Remote.GetStream(), Host, Port);
                }).Unwrap();

                if (await Task.WhenAny(Work, Task.Delay(TimeoutMs)).ConfigureAwait(false) != Work)
                    throw new IOException("the proxy did not answer in time");

                await Work.ConfigureAwait(false);

                Remote.NoDelay = true;
                return Remote;
            }
            catch (Exception Ex)
            {
                Remote.Close(); // also ends a dial or handshake still running after a timeout

                if (Ex is IOException && !(Ex.InnerException is SocketException)) throw;

                throw new IOException($"the connection to the proxy failed ({Describe(Ex)})");
            }
        }

        private static Task Dial(TcpClient Remote, ProxyEntry Upstream) =>
            IPAddress.TryParse(Upstream.Host, out IPAddress Ip) ? Remote.ConnectAsync(Ip, Upstream.Port) : Remote.ConnectAsync(Upstream.Host, Upstream.Port);

        private static string Describe(Exception Ex)
        {
            if (Ex is SocketException S)
                switch (S.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused: return "connection refused";
                    case SocketError.TimedOut: return "timed out";
                    case SocketError.HostNotFound: case SocketError.NoData: return "its host name could not be found";
                    case SocketError.ConnectionReset: return "connection reset";
                    default: return S.SocketErrorCode.ToString();
                }

            return Ex.Message;
        }

        private static Task Handshake(ProxyEntry Upstream, NetworkStream S, string Host, int Port)
        {
            switch (Upstream.Scheme)
            {
                case ProxyScheme.Socks5: return Socks5Request(Upstream, S, 1, Host, Port);
                case ProxyScheme.Socks4: return Socks4(Upstream, S, Host, Port);
                default: return HttpConnect(Upstream, S, Host, Port);
            }
        }

        /// <summary>
        /// Greeting, optional RFC 1929 login, then one request (1 = CONNECT, 3 = UDP ASSOCIATE).
        /// Returns the proxy's BND.ADDR (an IP literal or a name) and BND.PORT. Errors never contain the credentials.
        /// </summary>
        internal static async Task<Tuple<string, int>> Socks5Request(ProxyEntry Upstream, Stream S, byte Command, string Host, int Port)
        {
            bool Auth = Upstream.HasCredentials;

            await Write(S, Auth ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }).ConfigureAwait(false);

            byte[] Choice = await ReadExact(S, 2).ConfigureAwait(false);

            if (Choice[0] != 5) throw new IOException("that address is not a SOCKS5 proxy");

            if (Choice[1] == 2 && Auth)
            {
                byte[] User = Encoding.UTF8.GetBytes(Upstream.Username), Pass = Encoding.UTF8.GetBytes(Upstream.Password);
                var Login = new MemoryStream();

                Login.WriteByte(1);
                Login.WriteByte((byte)User.Length); Login.Write(User, 0, User.Length);
                Login.WriteByte((byte)Pass.Length); Login.Write(Pass, 0, Pass.Length);

                await Write(S, Login.ToArray()).ConfigureAwait(false);

                if ((await ReadExact(S, 2).ConfigureAwait(false))[1] != 0) throw new IOException("the proxy rejected the username or password");
            }
            else if (Choice[1] == 2 || Choice[1] == 0xFF && !Auth) throw new IOException("the proxy needs a username and password");
            else if (Choice[1] != 0) throw new IOException("the proxy refused every sign-in method");

            var Req = new MemoryStream();

            Req.Write(new byte[] { 5, Command, 0 }, 0, 3);
            WriteTarget(Req, Host, Port);

            await Write(S, Req.ToArray()).ConfigureAwait(false);

            byte[] Rep = await ReadExact(S, 4).ConfigureAwait(false);

            if (Rep[0] != 5) throw new IOException("the proxy sent an invalid reply");
            if (Rep[1] != 0) throw new IOException(Socks5Error(Rep[1]));

            byte[] Addr;

            if (Rep[3] == 1) Addr = await ReadExact(S, 4).ConfigureAwait(false);
            else if (Rep[3] == 4) Addr = await ReadExact(S, 16).ConfigureAwait(false);
            else if (Rep[3] == 3) Addr = await ReadExact(S, (await ReadExact(S, 1).ConfigureAwait(false))[0]).ConfigureAwait(false);
            else throw new IOException("the proxy sent an invalid reply");

            byte[] P = await ReadExact(S, 2).ConfigureAwait(false);

            return Tuple.Create(Rep[3] == 3 ? Encoding.ASCII.GetString(Addr) : new IPAddress(Addr).ToString(), P[0] << 8 | P[1]);
        }

        /// <summary>RFC 1928 address: IP literals as IPv4/IPv6, anything else as a domain name (resolved by the proxy).</summary>
        internal static void WriteTarget(Stream Out, string Host, int Port)
        {
            if (IPAddress.TryParse(Host, out IPAddress Ip))
            {
                byte[] Addr = Ip.GetAddressBytes();

                Out.WriteByte(Ip.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)4 : (byte)1);
                Out.Write(Addr, 0, Addr.Length);
            }
            else
            {
                byte[] Name = Encoding.ASCII.GetBytes(Host);

                if (Name.Length == 0 || Name.Length > 255) throw new IOException("the target host name is too long");

                Out.WriteByte(3);
                Out.WriteByte((byte)Name.Length);
                Out.Write(Name, 0, Name.Length);
            }

            Out.WriteByte((byte)(Port >> 8));
            Out.WriteByte((byte)Port);
        }

        private static async Task Socks4(ProxyEntry Upstream, NetworkStream S, string Host, int Port)
        {
            var Req = new MemoryStream();

            Req.WriteByte(4); Req.WriteByte(1);
            Req.WriteByte((byte)(Port >> 8)); Req.WriteByte((byte)Port);

            bool IsV4 = IPAddress.TryParse(Host, out IPAddress Ip) && Ip.AddressFamily == AddressFamily.InterNetwork;

            if (!IsV4 && Ip != null) throw new IOException("SOCKS4 cannot reach IPv6 addresses");

            byte[] Addr = IsV4 ? Ip.GetAddressBytes() : new byte[] { 0, 0, 0, 1 }; // 0.0.0.x = SOCKS4a: the name follows
            Req.Write(Addr, 0, 4);

            byte[] User = Encoding.ASCII.GetBytes(Upstream.Username ?? string.Empty);
            Req.Write(User, 0, User.Length); Req.WriteByte(0);

            if (!IsV4)
            {
                byte[] Name = Encoding.ASCII.GetBytes(Host);
                Req.Write(Name, 0, Name.Length); Req.WriteByte(0);
            }

            await Write(S, Req.ToArray()).ConfigureAwait(false);

            byte[] Rep = await ReadExact(S, 8).ConfigureAwait(false);

            if (Rep[1] != 0x5A) throw new IOException($"the SOCKS4 proxy refused the request (code 0x{Rep[1]:X2})");
        }

        private static async Task HttpConnect(ProxyEntry Upstream, NetworkStream S, string Host, int Port)
        {
            string Target = Host.Contains(":") ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
            var Sb = new StringBuilder($"CONNECT {Target} HTTP/1.1\r\nHost: {Target}\r\n");

            if (Upstream.HasCredentials)
                Sb.Append($"Proxy-Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Upstream.Username}:{Upstream.Password}"))}\r\n");

            Sb.Append("\r\n");

            const string NotHttp = "the proxy did not answer as an HTTP proxy (with no scheme, host:port:user:pass means HTTP). If it is a SOCKS5 proxy, enter it as socks5://user:pass@host:port";

            Tuple<byte[], int, int> Head;

            try
            {
                await Write(S, Encoding.ASCII.GetBytes(Sb.ToString())).ConfigureAwait(false);
                Head = await ReadHead(S).ConfigureAwait(false);
            }
            catch (IOException) { throw new IOException(NotHttp); }

            if (Head == null || Head.Item3 < 5 || Encoding.ASCII.GetString(Head.Item1, 0, 5) != "HTTP/") throw new IOException(NotHttp);

            string[] Parts = Encoding.ASCII.GetString(Head.Item1, 0, Head.Item3).Split(new[] { "\r\n" }, StringSplitOptions.None)[0].Split(' ');
            string Code = Parts.Length > 1 ? Parts[1] : "?";

            if (Code == "407") throw new IOException("the proxy rejected the username or password");
            if (Code != "200") throw new IOException($"the HTTP proxy refused the tunnel ({Code})");
        }

        private static string Socks5Error(byte Code)
        {
            switch (Code)
            {
                case 1: return "the proxy reported a general failure";
                case 2: return "the proxy's rules do not allow this connection";
                case 3: return "the proxy says the network is unreachable";
                case 4: return "the proxy says the host is unreachable";
                case 5: return "the destination refused the connection";
                case 6: return "the proxy's connection timed out";
                case 7: return "the proxy does not support this command";
                case 8: return "the proxy does not support this address type";
                default: return $"the proxy refused the request (code {Code})";
            }
        }

        // ---------------- plumbing ----------------

        private static bool TrySplitTarget(string Authority, out string Host, out int Port)
        {
            Host = null; Port = 0;

            int Colon = Authority.LastIndexOf(':');

            if (Colon <= 0) return false;

            Host = Authority.Substring(0, Colon);

            if (Host.StartsWith("[") && Host.EndsWith("]")) Host = Host.Substring(1, Host.Length - 2);

            return Host.Length > 0 && int.TryParse(Authority.Substring(Colon + 1), out Port) && Port > 0 && Port <= 65535;
        }

        /// <summary>Reads until the end of an HTTP head. Returns (buffer, bytes read, index after the blank line), or null.</summary>
        private static async Task<Tuple<byte[], int, int>> ReadHead(Stream S)
        {
            var Buf = new byte[MaxHeadBytes];
            int Len = 0;

            while (Len < Buf.Length)
            {
                int R = await S.ReadAsync(Buf, Len, Buf.Length - Len).ConfigureAwait(false);

                if (R == 0) return null;

                Len += R;

                for (int i = 3; i < Len; i++)
                    if (Buf[i - 3] == '\r' && Buf[i - 2] == '\n' && Buf[i - 1] == '\r' && Buf[i] == '\n')
                        return Tuple.Create(Buf, Len, i + 1);
            }

            return null; // head too large
        }

        private async Task Splice(TcpClient LocalClient, NetworkStream Local, TcpClient RemoteClient, NetworkStream Remote)
        {
            long LastActivity = DateTime.UtcNow.Ticks;

            async Task Pump(NetworkStream From, NetworkStream To)
            {
                var Buf = new byte[16384];

                try
                {
                    int R;

                    while ((R = await From.ReadAsync(Buf, 0, Buf.Length).ConfigureAwait(false)) > 0)
                    {
                        await To.WriteAsync(Buf, 0, R).ConfigureAwait(false);
                        Interlocked.Exchange(ref LastActivity, DateTime.UtcNow.Ticks);
                    }
                }
                catch (Exception) { }
            }

            Task Up = Pump(Local, Remote), Down = Pump(Remote, Local);
            Task Either = Task.WhenAny(Up, Down);
            int CheckEvery = Math.Max(50, Math.Min(1000, IdleTimeoutMs / 4));

            while (!Either.IsCompleted && !Disposed)
            {
                await Task.WhenAny(Either, Task.Delay(CheckEvery)).ConfigureAwait(false);

                if (TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref LastActivity)).TotalMilliseconds > IdleTimeoutMs) break;
            }

            // Closing both sockets ends the other pump.
            LocalClient.Close();
            RemoteClient.Close();

            await Task.WhenAll(Up, Down).ConfigureAwait(false);
        }

        private static Task Reply(Stream S, string Status, string ExtraHeaders = "")
        {
            string Tail = Status.StartsWith("200") ? string.Empty : "Content-Length: 0\r\nConnection: close\r\n";
            byte[] B = Encoding.ASCII.GetBytes($"HTTP/1.1 {Status}\r\n{ExtraHeaders}{Tail}\r\n");

            return S.WriteAsync(B, 0, B.Length);
        }

        private static Task Write(Stream S, byte[] B) => S.WriteAsync(B, 0, B.Length);

        private static async Task<byte[]> ReadExact(Stream S, int N)
        {
            var Buf = new byte[N];

            for (int Got = 0; Got < N;)
            {
                int R = await S.ReadAsync(Buf, Got, N - Got).ConfigureAwait(false);

                if (R == 0) throw new IOException("the proxy closed the connection");

                Got += R;
            }

            return Buf;
        }

        private static async Task<T> WithTimeout<T>(Task<T> Work, int TimeoutMs)
        {
            if (await Task.WhenAny(Work, Task.Delay(TimeoutMs)).ConfigureAwait(false) != Work) return default;

            return await Work.ConfigureAwait(false);
        }
    }
}
