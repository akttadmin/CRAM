using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The local listener that reflected Roblox TCP connections arrive at. Each connection is matched to where it was
    /// really going (via the redirector's flow table) and tunnelled there through the account's proxy. Connections
    /// that match no flow (for example, someone on the network connecting to this port) are reset.
    /// </summary>
    internal sealed class GameTcpProxy : IDisposable
    {
        private readonly TcpListener Listener;
        private readonly Func<IPEndPoint, Tuple<IPEndPoint, GameRoute>> Lookup;
        private readonly Action<int> Release;
        private readonly int TimeoutMs;

        public int Port => ((IPEndPoint)Listener.LocalEndpoint).Port;

        /// <summary>Raised with a safe description when a tunnel cannot be opened.</summary>
        public event Action<string> Failed;

        /// <summary>Raised when a connection has been tunnelled through its proxy: (real target, route).</summary>
        public event Action<IPEndPoint, GameRoute> Tunnelled;

        /// <param name="Lookup">The connecting endpoint to (real target, route), or null if it is not a reflected flow.</param>
        /// <param name="Release">Called with the client's port when its connection ends.</param>
        public GameTcpProxy(IPAddress Bind, Func<IPEndPoint, Tuple<IPEndPoint, GameRoute>> Lookup, Action<int> Release, int Port = 0, int TimeoutMs = 15000)
        {
            this.Lookup = Lookup;
            this.Release = Release;
            this.TimeoutMs = TimeoutMs;

            Listener = new TcpListener(Bind, Port);
            Listener.Start(256);

            _ = AcceptLoop();
        }

        private async Task AcceptLoop()
        {
            while (true)
            {
                TcpClient Client;

                try { Client = await Listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (!Listener.Server.IsBound) return; continue; }

                _ = Serve(Client);
            }
        }

        private async Task Serve(TcpClient Client)
        {
            var Remote = (IPEndPoint)Client.Client.RemoteEndPoint;
            Tuple<IPEndPoint, GameRoute> Target = null;

            try
            {
                Target = Lookup(Remote);

                if (Target == null || Target.Item2.Action != GameAction.Proxy) { Reset(Client); return; }

                TcpClient Upstream;

                try { Upstream = await SocksBridge.OpenTunnelAsync(Target.Item2.Entry, Target.Item1.Address.ToString(), Target.Item1.Port, TimeoutMs).ConfigureAwait(false); }
                catch (Exception Ex) when (Ex is IOException || Ex is SocketException)
                {
                    Failed?.Invoke($"Roblox connection to {Target.Item1} through {Target.Item2.Entry} failed: {Ex.Message}");
                    Reset(Client);
                    return;
                }

                Tunnelled?.Invoke(Target.Item1, Target.Item2);

                using (Upstream)
                using (Client)
                {
                    Client.NoDelay = Upstream.NoDelay = true;

                    NetworkStream A = Client.GetStream(), B = Upstream.GetStream();

                    await Task.WhenAny(A.CopyToAsync(B), B.CopyToAsync(A)).ConfigureAwait(false);
                }
            }
            catch (Exception) { Reset(Client); }
            finally
            {
                if (Target != null) Release(Remote.Port);
            }
        }

        private static void Reset(TcpClient Client)
        {
            try { Client.LingerState = new LingerOption(true, 0); Client.Close(); } catch (Exception) { }
        }

        public void Dispose() => Listener.Stop();
    }
}
