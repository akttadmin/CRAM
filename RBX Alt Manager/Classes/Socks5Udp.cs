using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// One SOCKS5 UDP association (RFC 1928 section 7), modelled on Rove's udp_associate: how the Roblox client's
    /// game traffic (UDP) reaches the proxy. Every datagram is wrapped and sent only to the proxy's relay, and only
    /// datagrams from the relay are accepted. The association ends when this object is disposed, because the proxy
    /// ends it when the control TCP connection closes.
    /// Needs a SOCKS5 proxy that supports UDP; HTTP and SOCKS4 proxies cannot carry UDP at all.
    /// </summary>
    internal sealed class Socks5Udp : IDisposable
    {
        private readonly TcpClient Control;
        private readonly UdpClient Socket;

        /// <summary>Where datagrams go: the proxy's relay.</summary>
        public IPEndPoint Relay { get; }

        /// <summary>The local UDP port the relay sends replies to.</summary>
        public int LocalPort => ((IPEndPoint)Socket.Client.LocalEndPoint).Port;

        /// <summary>Completes when the proxy closes the control connection, which ends the association.</summary>
        public Task Closed { get; }

        private Socks5Udp(TcpClient Control, UdpClient Socket, IPEndPoint Relay)
        {
            this.Control = Control;
            this.Socket = Socket;
            this.Relay = Relay;
            Closed = WatchControl();
        }

        public static async Task<Socks5Udp> OpenAsync(ProxyEntry Proxy, int TimeoutMs)
        {
            if (Proxy.Scheme != ProxyScheme.Socks5)
                throw new IOException($"Roblox game traffic is UDP and needs a SOCKS5 proxy with UDP support; {Proxy} is not SOCKS5");

            var Control = new TcpClient();

            try
            {
                Task<Tuple<string, int>> Work = ConnectAndAssociate(Control, Proxy);

                if (await Task.WhenAny(Work, Task.Delay(TimeoutMs)).ConfigureAwait(false) != Work) throw new IOException("the proxy did not answer in time");

                Tuple<string, int> Bound = await Work.ConfigureAwait(false);

                if (Bound.Item2 == 0) throw new IOException("the proxy gave an invalid UDP relay port");

                IPAddress RelayIp;

                if (!IPAddress.TryParse(Bound.Item1, out RelayIp))
                    RelayIp = (await Dns.GetHostAddressesAsync(Bound.Item1).ConfigureAwait(false)).First(A => A.AddressFamily == AddressFamily.InterNetwork); // rare; the relay's own name, not a target

                // Proxies behind NAT often answer 0.0.0.0: use the address we actually reached the proxy on.
                if (RelayIp.Equals(IPAddress.Any) || RelayIp.Equals(IPAddress.IPv6Any))
                    RelayIp = ((IPEndPoint)Control.Client.RemoteEndPoint).Address;

                if (RelayIp.IsIPv4MappedToIPv6) RelayIp = RelayIp.MapToIPv4();

                var Socket = new UdpClient(new IPEndPoint(IPAddress.Any, 0));

                return new Socks5Udp(Control, Socket, new IPEndPoint(RelayIp, Bound.Item2));
            }
            catch (Exception Ex)
            {
                Control.Close();

                if (Ex is IOException Io && !(Io.InnerException is SocketException))
                    throw Io.Message.Contains("does not support this command") ? new IOException("the proxy does not support UDP, so it cannot carry Roblox game traffic") : Io;

                throw new IOException(Ex is SocketException || Ex.InnerException is SocketException ? "could not reach the proxy" : $"the UDP association failed ({Ex.Message})");
            }
        }

        private static async Task<Tuple<string, int>> ConnectAndAssociate(TcpClient Control, ProxyEntry Proxy)
        {
            try
            {
                if (IPAddress.TryParse(Proxy.Host, out IPAddress Ip)) await Control.ConnectAsync(Ip, Proxy.Port).ConfigureAwait(false);
                else await Control.ConnectAsync(Proxy.Host, Proxy.Port).ConfigureAwait(false);
            }
            catch (SocketException Ex) { throw new IOException($"could not reach the proxy ({Ex.SocketErrorCode})"); }

            // The client's public address behind NAT is unknown, so ask for 0.0.0.0:0.
            return await SocksBridge.Socks5Request(Proxy, Control.GetStream(), 3, "0.0.0.0", 0).ConfigureAwait(false);
        }

        public Task SendAsync(IPAddress Target, int Port, byte[] Payload)
        {
            byte[] Datagram = Wrap(Target, Port, Payload);

            return Socket.SendAsync(Datagram, Datagram.Length, Relay);
        }

        /// <summary>The next datagram from the relay. Anything from another sender, fragmented or malformed is dropped.</summary>
        public async Task<(IPEndPoint From, byte[] Payload)> ReceiveAsync()
        {
            while (true)
            {
                UdpReceiveResult R = await Socket.ReceiveAsync().ConfigureAwait(false);

                if (!R.RemoteEndPoint.Equals(Relay)) continue;

                if (TryUnwrap(R.Buffer, out IPEndPoint From, out byte[] Payload)) return (From, Payload);
            }
        }

        /// <summary>RFC 1928 section 7 header for an IPv4 target: 00 00 FRAG=00 ATYP=01 addr(4) port(2), then the data.</summary>
        public static byte[] Wrap(IPAddress Target, int Port, byte[] Payload)
        {
            byte[] Addr = Target.GetAddressBytes();

            if (Addr.Length != 4) throw new ArgumentException("IPv4 targets only", nameof(Target));

            var Out = new byte[10 + Payload.Length];

            Out[3] = 1;
            Buffer.BlockCopy(Addr, 0, Out, 4, 4);
            Out[8] = (byte)(Port >> 8); Out[9] = (byte)Port;
            Buffer.BlockCopy(Payload, 0, Out, 10, Payload.Length);

            return Out;
        }

        /// <summary>Reads a relayed datagram. Fragments (FRAG != 0) are refused rather than reassembled, which avoids unbounded state.</summary>
        public static bool TryUnwrap(byte[] Datagram, out IPEndPoint From, out byte[] Payload)
        {
            From = null; Payload = null;

            if (Datagram.Length < 4 || Datagram[2] != 0) return false;

            int AddrLen = Datagram[3] == 1 ? 4 : Datagram[3] == 4 ? 16 : -1;

            if (AddrLen < 0 || Datagram.Length < 4 + AddrLen + 2) return false;

            var Addr = new byte[AddrLen];
            Buffer.BlockCopy(Datagram, 4, Addr, 0, AddrLen);

            int At = 4 + AddrLen;

            From = new IPEndPoint(new IPAddress(Addr), Datagram[At] << 8 | Datagram[At + 1]);
            Payload = new byte[Datagram.Length - At - 2];
            Buffer.BlockCopy(Datagram, At + 2, Payload, 0, Payload.Length);

            return true;
        }

        private async Task WatchControl()
        {
            try
            {
                var Buf = new byte[64];
                var S = Control.GetStream();

                while (await S.ReadAsync(Buf, 0, Buf.Length).ConfigureAwait(false) > 0) { }
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            Control.Close();
            Socket.Close();
        }
    }
}
