using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// One SOCKS5 UDP association per Roblox UDP socket (process + local endpoint), so each reply can be delivered back
    /// to the socket it belongs to. Datagrams sent while an association opens are queued (up to a limit); if it cannot
    /// be opened they are dropped, never sent direct, and opening is retried after a pause.
    /// </summary>
    internal sealed class GameUdpRelays : IDisposable
    {
        private sealed class Relay
        {
            public ProxyEntry Entry;
            public Socks5Udp Association;
            public readonly Queue<UdpSend> Pending = new Queue<UdpSend>();
            public long RetryAt, LastUsed;
            public bool Opening;
        }

        private const int MaxPending = 64;

        private readonly Action<IPEndPoint, IPEndPoint, byte[]> Deliver;
        private readonly int TimeoutMs, IdleMs, RetryMs;
        private readonly Dictionary<(int, IPEndPoint), Relay> Relays = new Dictionary<(int, IPEndPoint), Relay>();
        private readonly Timer Sweeper;
        private bool Disposed;

        /// <summary>Raised with a safe description when an association cannot be opened.</summary>
        public event Action<string> Failed;

        /// <param name="Deliver">(client socket, sender, payload): inject a reply for the client socket.</param>
        public GameUdpRelays(Action<IPEndPoint, IPEndPoint, byte[]> Deliver, int TimeoutMs = 10000, int IdleMs = 120000, int RetryMs = 5000)
        {
            this.Deliver = Deliver;
            this.TimeoutMs = TimeoutMs;
            this.IdleMs = IdleMs;
            this.RetryMs = RetryMs;

            Sweeper = new Timer(_ => Prune(), null, 30000, 30000);
        }

        private static long Now => Environment.TickCount & int.MaxValue;

        public int Count { get { lock (Relays) return Relays.Count; } }

        public void Send(UdpSend S)
        {
            Relay R;
            Socks5Udp Ready = null;

            lock (Relays)
            {
                if (Disposed) return;

                var Key = (S.Pid, S.Local);

                if (Relays.TryGetValue(Key, out R) && !R.Entry.Equals(S.Route.Entry))
                {
                    R.Association?.Dispose(); // the account's proxy changed
                    Relays.Remove(Key);
                    R = null;
                }

                if (R == null) Relays[Key] = R = new Relay { Entry = S.Route.Entry };

                R.LastUsed = Now;

                if (R.Association != null) Ready = R.Association;
                else if (R.Opening) { if (R.Pending.Count < MaxPending) R.Pending.Enqueue(S); return; }
                else if (Now < R.RetryAt) return;
                else
                {
                    R.Opening = true;
                    R.Pending.Enqueue(S);
                    _ = Open(Key, R, S.Local);
                    return;
                }
            }

            _ = SendOne(Ready, S);
        }

        private async Task Open((int, IPEndPoint) Key, Relay R, IPEndPoint Local)
        {
            Socks5Udp A;

            try { A = await Socks5Udp.OpenAsync(R.Entry, TimeoutMs).ConfigureAwait(false); }
            catch (Exception Ex)
            {
                lock (Relays) { R.Opening = false; R.Pending.Clear(); R.RetryAt = Now + RetryMs; }
                Failed?.Invoke($"Roblox game traffic through {R.Entry} was dropped: {Ex.Message}");
                return;
            }

            UdpSend[] Flush;

            lock (Relays)
            {
                R.Opening = false;

                if (Disposed || !Relays.TryGetValue(Key, out Relay Current) || Current != R) { A.Dispose(); return; }

                R.Association = A;
                Flush = R.Pending.ToArray();
                R.Pending.Clear();
            }

            _ = ReceiveLoop(Key, R, A, Local);

            foreach (UdpSend S in Flush) await SendOne(A, S).ConfigureAwait(false);
        }

        private static async Task SendOne(Socks5Udp A, UdpSend S)
        {
            try { await A.SendAsync(S.Target.Address, S.Target.Port, S.Payload).ConfigureAwait(false); }
            catch (Exception) { } // the receive loop notices a dead association
        }

        private async Task ReceiveLoop((int, IPEndPoint) Key, Relay R, Socks5Udp A, IPEndPoint Local)
        {
            try
            {
                Task Closed = A.Closed;

                while (true)
                {
                    var Next = A.ReceiveAsync();

                    if (await Task.WhenAny(Next, Closed).ConfigureAwait(false) == Closed) break;

                    var (From, Payload) = await Next.ConfigureAwait(false);

                    lock (Relays) R.LastUsed = Now;

                    Deliver(Local, From, Payload);
                }
            }
            catch (Exception) { }

            // The association ended (proxy closed it, or we disposed it): the next datagram opens a new one.
            lock (Relays) if (Relays.TryGetValue(Key, out Relay Current) && Current == R) Relays.Remove(Key);
            A.Dispose();
        }

        private void Prune()
        {
            lock (Relays)
            {
                foreach (var Key in Relays.Where(P => Now - P.Value.LastUsed > IdleMs && !P.Value.Opening).Select(P => P.Key).ToList())
                {
                    Relays[Key].Association?.Dispose();
                    Relays.Remove(Key);
                }
            }
        }

        public void Dispose()
        {
            Sweeper.Dispose();

            lock (Relays)
            {
                Disposed = true;
                foreach (Relay R in Relays.Values) R.Association?.Dispose();
                Relays.Clear();
            }
        }
    }
}
