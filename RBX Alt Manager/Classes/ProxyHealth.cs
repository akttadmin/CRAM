using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The manual proxy check. There is deliberately no background health check, retry or rotation:
    /// a proxy that fails stays assigned and its account stays blocked until a person changes it,
    /// so an account never silently moves to another IP.
    /// </summary>
    internal static class ProxyHealth
    {
        public const string DefaultHost = "auth.roblox.com";

        internal sealed class Result
        {
            public bool Ok;

            /// <summary>Time to open a tunnel through the proxy to the target (dial + handshake), in milliseconds.</summary>
            public long LatencyMs;

            /// <summary>Why the check failed, in plain words. Never contains credentials.</summary>
            public string Error;

            public override string ToString() => Ok ? $"OK, {LatencyMs} ms" : $"FAILED: {Error}";
        }

        /// <summary>
        /// Opens one tunnel through <paramref name="Proxy"/> to Host:Port (the name is sent unresolved, like real traffic)
        /// and reports how long it took, or the exact reason it failed: unreachable, login rejected, target refused...
        /// </summary>
        public static async Task<Result> CheckAsync(ProxyEntry Proxy, string Host = DefaultHost, int Port = 443, int TimeoutMs = 10000)
        {
            var Timer = Stopwatch.StartNew();

            try
            {
                using (await SocksBridge.OpenTunnelAsync(Proxy, Host, Port, TimeoutMs).ConfigureAwait(false))
                    return new Result { Ok = true, LatencyMs = Timer.ElapsedMilliseconds };
            }
            catch (IOException Ex) { return new Result { Error = Ex.Message }; }
            catch (SocketException Ex) { return new Result { Error = $"could not reach the proxy ({Ex.SocketErrorCode})" }; }
        }

        /// <summary>Whether the proxy can carry the Roblox client's game traffic: opens (and closes) one SOCKS5 UDP association.</summary>
        public static async Task<Result> CheckUdpAsync(ProxyEntry Proxy, int TimeoutMs = 10000)
        {
            var Timer = Stopwatch.StartNew();

            try
            {
                using (await Socks5Udp.OpenAsync(Proxy, TimeoutMs).ConfigureAwait(false))
                    return new Result { Ok = true, LatencyMs = Timer.ElapsedMilliseconds };
            }
            catch (IOException Ex) { return new Result { Error = Ex.Message }; }
        }

        /// <summary>The public IP address seen through the proxy, or null if the request fails. Goes through a bridge, never direct.</summary>
        public static async Task<string> GetExitIpAsync(ProxyEntry Proxy, int TimeoutMs)
        {
            try
            {
                using (var Bridge = new SocksBridge(Proxy))
                using (var Handler = new HttpClientHandler { Proxy = Bridge, UseProxy = true })
                using (var Client = new HttpClient(Handler) { Timeout = TimeSpan.FromMilliseconds(TimeoutMs) })
                    return (await Client.GetStringAsync("https://api.ipify.org").ConfigureAwait(false)).Trim();
            }
            catch (Exception) { return null; }
        }
    }
}
