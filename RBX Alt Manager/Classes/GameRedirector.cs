using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Routes the Roblox game client of a proxied account through that account's proxy, from outside the client
    /// (nothing is injected into or attached to Roblox). The WinDivert driver diverts every outbound, non-loopback
    /// TCP/UDP packet to this process; RedirectCore decides what happens to it: packets from other programs pass
    /// unchanged, a proxied client's TCP is reflected to GameTcpProxy and its UDP sent through GameUdpRelays,
    /// a blocked client's packets are dropped, and a proxied client's IPv6 is dropped so it falls back to IPv4.
    /// Needs administrator rights. While it runs, all outbound traffic of the machine passes through this process,
    /// so it is started only for a proxied launch and stopped when no proxied client is left.
    /// </summary>
    internal sealed class GameRedirector : IDisposable
    {
        public const string Filter = "outbound and !loopback and (tcp or udp)";
        public const string FirewallRuleName = "Roblox Account Manager - game proxy";

        private readonly IntPtr Handle;
        private readonly RedirectCore Core;
        private readonly GameTcpProxy TcpProxy;
        private readonly GameUdpRelays UdpRelays;
        private readonly Action<string> Log;
        private readonly List<Thread> Workers = new List<Thread>();
        private readonly Dictionary<IPEndPoint, byte[]> UdpAddresses = new Dictionary<IPEndPoint, byte[]>();
        private readonly Dictionary<IPEndPoint, string> UdpOwners = new Dictionary<IPEndPoint, string>();
        private readonly HashSet<string> Reported = new HashSet<string>();
        private readonly Dictionary<string, long[]> UdpCounts = new Dictionary<string, long[]>(); // who -> [sent, received]
        private readonly Timer Summary;
        private int Stopped;

        public int ProxyPort => TcpProxy.Port;

        /// <param name="RouteOf">Process id to its route; called for every packet, so it must be fast after the first call per process.</param>
        /// <param name="AddFirewallRule">Allow the reflected connections through Windows Firewall (off for tests that run without one).</param>
        public GameRedirector(Func<int, GameRoute> RouteOf, Action<string> Log, bool AddFirewallRule = true, int Threads = 2)
        {
            this.Log = Log ?? (_ => { });

            WinDivertNative.Load(WinDivertFiles.Folder);

            RedirectCore CoreRef = null;

            TcpProxy = new GameTcpProxy(IPAddress.Any,
                Remote => CoreRef.TryGetTcpTarget(Remote.Address, Remote.Port, out IPEndPoint Target, out GameRoute Route) ? Tuple.Create(Target, Route) : null,
                Port => CoreRef.ReleaseTcp(Port));
            TcpProxy.Failed += this.Log;
            TcpProxy.Tunnelled += (Target, Route) => ReportOnce($"{Who(Route)} TCP to {Target} went through {Route.Entry}.");

            var Owners = PortOwnerCache.ForThisMachine();

            Core = CoreRef = new RedirectCore(TcpProxy.Port, Owners.Find, RouteOf);

            UdpRelays = new GameUdpRelays(DeliverUdp);
            UdpRelays.Failed += this.Log;

            if (AddFirewallRule) Firewall.Allow(TcpProxy.Port);

            try { Handle = WinDivertNative.Open(Filter); }
            catch
            {
                TcpProxy.Dispose();
                UdpRelays.Dispose();
                if (AddFirewallRule) Firewall.Remove();
                throw;
            }

            WinDivertNative.WinDivertSetParam(Handle, WinDivertNative.ParamQueueLength, 8192);
            WinDivertNative.WinDivertSetParam(Handle, WinDivertNative.ParamQueueTime, 2000);
            WinDivertNative.WinDivertSetParam(Handle, WinDivertNative.ParamQueueSize, 8 * 1024 * 1024);

            for (int i = 0; i < Math.Max(1, Threads); i++)
            {
                var T = new Thread(Run) { IsBackground = true, Name = "Game redirector " + i, Priority = ThreadPriority.AboveNormal };
                Workers.Add(T);
                T.Start();
            }

            Summary = new Timer(_ => LogUdpSummary(), null, 30000, 30000);

            this.Log($"Game redirector started (local proxy port {TcpProxy.Port}).");
        }

        private void Run()
        {
            var Buffer = new byte[65535];
            var Address = new byte[WinDivertNative.AddressSize];

            while (Volatile.Read(ref Stopped) == 0)
            {
                if (!WinDivertNative.WinDivertRecv(Handle, Buffer, (uint)Buffer.Length, out uint Length, Address))
                {
                    int Err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    if (Err == 232 /* ERROR_NO_DATA: shut down */ || Err == 6 /* invalid handle */ || Volatile.Read(ref Stopped) != 0) return;
                    continue; // e.g. ERROR_INSUFFICIENT_BUFFER: the packet is dropped
                }

                try { Divert(Buffer, (int)Length, Address); }
                catch (Exception Ex) { Log($"Game redirector dropped a packet after an error: {Ex.Message}"); }
            }
        }

        private void Divert(byte[] Buffer, int Length, byte[] Address)
        {
            Verdict V;

            if (WinDivertNative.IsIpv6(Address))
            {
                V = Packet.TryReadIpv6(Buffer, Length, out byte Proto, out IPAddress Src, out int Port, out bool Syn)
                    ? Core.OnOutboundUnroutable(Proto, Src, Port, Syn)
                    : Verdict.Pass;

                if (V == Verdict.Pass) Send(Buffer, Length, Address);
                return;
            }

            if (!Packet.TryParse(Buffer, Length, out Packet P)) { Send(Buffer, Length, Address); return; } // fragments: see the README

            V = Core.OnOutbound(P, out UdpSend Udp);

            switch (V)
            {
                case Verdict.Pass:
                    Send(Buffer, Length, Address);
                    break;

                case Verdict.Reflect:
                    WinDivertNative.MarkInboundWithChecksums(Address);
                    Send(Buffer, P.Length, Address);
                    break;

                case Verdict.Udp:
                    var Inbound = (byte[])Address.Clone();
                    WinDivertNative.MarkInboundWithChecksums(Inbound);
                    string Who1 = Who(Udp.Route);
                    lock (UdpAddresses) { UdpAddresses[Udp.Local] = Inbound; UdpOwners[Udp.Local] = Who1; }
                    ReportOnce($"{Who1} UDP to {Udp.Target} goes through {Udp.Route.Entry}'s UDP relay.");
                    Count(Who1, 0);
                    UdpRelays.Send(Udp);
                    break;
            }
        }

        /// <summary>A reply from a relay: deliver it to the Roblox socket as if it came from the server.</summary>
        private void DeliverUdp(IPEndPoint Local, IPEndPoint From, byte[] Payload)
        {
            if (From.AddressFamily != AddressFamily.InterNetwork || Payload.Length > 65507) return;

            byte[] Address;
            string Owner;
            lock (UdpAddresses) { if (!UdpAddresses.TryGetValue(Local, out Address)) return; UdpOwners.TryGetValue(Local, out Owner); }

            Count(Owner ?? "Roblox", 1);

            byte[] P = Packet.BuildUdp(From.Address, From.Port, Local.Address, Local.Port, Payload);

            Send(P, P.Length, Address);
        }

        private void Send(byte[] Buffer, int Length, byte[] Address)
        {
            if (Volatile.Read(ref Stopped) != 0) return;
            WinDivertNative.WinDivertSend(Handle, Buffer, (uint)Length, out _, Address);
        }

        private static string Who(GameRoute Route) => Route.Account != null ? $"Roblox ({Route.Account.Username})" : "Roblox";

        /// <summary>Logs each distinct routing fact once, as evidence of where a proxied client's traffic goes.</summary>
        private void ReportOnce(string Line)
        {
            bool New;
            lock (Reported) New = Reported.Count < 500 && Reported.Add(Line);
            if (New) Log(Line);
        }

        private void Count(string Who, int Index)
        {
            lock (UdpCounts)
            {
                if (!UdpCounts.TryGetValue(Who, out long[] C)) UdpCounts[Who] = C = new long[2];
                C[Index]++;
            }
        }

        private void LogUdpSummary()
        {
            List<string> Lines;
            lock (UdpCounts) Lines = UdpCounts.Select(P => $"{P.Key} game UDP through the proxy so far: {P.Value[0]} packets sent, {P.Value[1]} received.").ToList();
            foreach (string L in Lines) Log(L);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref Stopped, 1) != 0) return;

            Summary.Dispose();
            LogUdpSummary();

            WinDivertNative.WinDivertShutdown(Handle, WinDivertNative.ShutdownBoth);
            foreach (Thread T in Workers) T.Join(2000);
            WinDivertNative.WinDivertClose(Handle);

            TcpProxy.Dispose();
            UdpRelays.Dispose();
            Firewall.Remove();

            Log("Game redirector stopped.");
        }

        /// <summary>
        /// Reflected connections arrive at the local proxy port as if from the internet, so Windows Firewall must allow
        /// that one port for this program. Connections that are not reflected flows are reset by GameTcpProxy.
        /// </summary>
        internal static class Firewall
        {
            public static void Allow(int Port)
            {
                Remove();
                string Exe = Process.GetCurrentProcess().MainModule.FileName;
                Netsh($"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow protocol=TCP localport={Port} program=\"{Exe}\" enable=yes");
            }

            public static void Remove() => Netsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");

            private static void Netsh(string Args)
            {
                try
                {
                    using (var P = Process.Start(new ProcessStartInfo("netsh", Args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
                    {
                        P.StandardOutput.ReadToEnd();
                        P.WaitForExit(10000);
                    }
                }
                catch (Exception) { }
            }
        }
    }
}
