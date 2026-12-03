using System;
using System.Collections.Generic;
using System.Net;

namespace RBX_Alt_Manager.Classes
{
    internal enum Verdict
    {
        /// <summary>Re-inject unchanged.</summary>
        Pass,
        /// <summary>Do not re-inject.</summary>
        Drop,
        /// <summary>The packet was rewritten; re-inject it as inbound.</summary>
        Reflect,
        /// <summary>Hand the datagram (UdpSend) to the SOCKS5 relay; do not re-inject the original.</summary>
        Udp,
    }

    /// <summary>A datagram from a proxied Roblox socket, to be sent through its account's SOCKS5 relay.</summary>
    internal sealed class UdpSend
    {
        public int Pid;
        public GameRoute Route;
        public IPEndPoint Local, Target;
        public byte[] Payload;
    }

    /// <summary>
    /// The redirector's rules, independent of the capture driver. TCP uses "reflection" (as in WinDivert's streamdump
    /// example): an outbound packet L:lp -> R:rp from a proxied process becomes R:lp -> L:ProxyPort and is re-injected
    /// inbound, so it arrives at our local listener, which tunnels it to R:rp through the account's proxy. The
    /// listener's replies L:ProxyPort -> R:lp become R:rp -> L:lp, so the client still sees the real server.
    /// UDP from a proxied process is handed to a SOCKS5 relay. Blocked processes are dropped. Thread-safe.
    /// </summary>
    internal sealed class RedirectCore
    {
        private sealed class Flow
        {
            public IPAddress Remote;
            public int RemotePort;
            public GameRoute Route;
        }

        public int ProxyPort { get; }

        private readonly Func<byte, IPAddress, int, bool, int?> OwnerOf;
        private readonly Func<int, GameRoute> RouteOf;
        private readonly Dictionary<int, Flow> Flows = new Dictionary<int, Flow>();

        /// <param name="OwnerOf">(protocol, local address, local port, fresh) to the owning process id, or null.</param>
        /// <param name="RouteOf">Process id to its route.</param>
        public RedirectCore(int ProxyPort, Func<byte, IPAddress, int, bool, int?> OwnerOf, Func<int, GameRoute> RouteOf)
        {
            this.ProxyPort = ProxyPort;
            this.OwnerOf = OwnerOf;
            this.RouteOf = RouteOf;
        }

        public int TcpFlows { get { lock (Flows) return Flows.Count; } }

        public Verdict OnOutbound(Packet P, out UdpSend Udp)
        {
            Udp = null;

            bool Tcp = P.Protocol == Packet.Tcp;

            // Replies from our own listener back to a reflected client.
            if (Tcp && P.SourcePort == ProxyPort)
            {
                Flow F;
                lock (Flows) Flows.TryGetValue(P.DestinationPort, out F);

                if (F == null || !F.Remote.Equals(P.Destination)) return Verdict.Drop;

                P.Rewrite(F.Remote, F.RemotePort, P.Source, P.DestinationPort);
                return Verdict.Reflect;
            }

            int? Pid = OwnerOf(P.Protocol, P.Source, P.SourcePort, Tcp && P.IsSyn);

            if (Pid == null) return Verdict.Pass;

            GameRoute Route = RouteOf(Pid.Value);

            if (Route.Action == GameAction.Pass) return Verdict.Pass;
            if (Route.Action == GameAction.Block) return Verdict.Drop;

            if (!Tcp)
            {
                Udp = new UdpSend
                {
                    Pid = Pid.Value,
                    Route = Route,
                    Local = new IPEndPoint(P.Source, P.SourcePort),
                    Target = new IPEndPoint(P.Destination, P.DestinationPort),
                    Payload = P.Payload(),
                };

                return Verdict.Udp;
            }

            lock (Flows)
            {
                if (P.IsSyn) Flows[P.SourcePort] = new Flow { Remote = P.Destination, RemotePort = P.DestinationPort, Route = Route };
                else if (!Flows.TryGetValue(P.SourcePort, out Flow F) || !F.Remote.Equals(P.Destination) || F.RemotePort != P.DestinationPort)
                    return Verdict.Drop; // a connection that did not start through the redirector must not go direct
            }

            P.Rewrite(P.Destination, P.SourcePort, P.Source, ProxyPort);
            return Verdict.Reflect;
        }

        /// <summary>
        /// For TCP/UDP packets that cannot be relayed (IPv6: the SOCKS5 relays here are IPv4 only). Dropped for
        /// proxied and blocked processes, so the Roblox client falls back to IPv4, which is redirected; passed otherwise.
        /// </summary>
        public Verdict OnOutboundUnroutable(byte Protocol, IPAddress Source, int SourcePort, bool Syn)
        {
            int? Pid = OwnerOf(Protocol, Source, SourcePort, Protocol == Packet.Tcp && Syn);

            return Pid == null || RouteOf(Pid.Value).Action == GameAction.Pass ? Verdict.Pass : Verdict.Drop;
        }

        /// <summary>For the local listener: where a reflected connection from Remote:RemotePort was really going.</summary>
        public bool TryGetTcpTarget(IPAddress Remote, int RemotePort, out IPEndPoint Target, out GameRoute Route)
        {
            Target = null; Route = null;

            Flow F;
            lock (Flows) Flows.TryGetValue(RemotePort, out F);

            if (F == null || !F.Remote.Equals(Remote)) return false;

            Target = new IPEndPoint(F.Remote, F.RemotePort);
            Route = F.Route;
            return true;
        }

        public void ReleaseTcp(int LocalPort) { lock (Flows) Flows.Remove(LocalPort); }
    }
}
