using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Answers "which process owns this local port" for every packet without reading the system tables each time.
    /// Rules: a port missing from the snapshot forces a re-read (so a socket bound after the snapshot is seen);
    /// a port that a fresh read confirms has no user-mode owner (kernel sockets) is remembered until the snapshot
    /// ages; snapshots older than MaxAgeMs are re-read; Fresh lookups (TCP SYNs) always re-read.
    /// The remaining gap: a port that changes hands between two reads less than MaxAgeMs apart.
    /// Thread-safe (one lock; reads are rare).
    /// </summary>
    internal sealed class PortOwnerCache
    {
        private sealed class Slot
        {
            public PortOwners Table;
            public long TakenAt;
            public readonly Dictionary<(IPAddress, int), long> Unowned = new Dictionary<(IPAddress, int), long>();
        }

        private readonly Func<byte, bool, PortOwners> Read;
        private readonly Func<long> NowMs;
        private readonly int MaxAgeMs;
        private readonly Slot Tcp = new Slot(), Udp = new Slot(), Tcp6 = new Slot(), Udp6 = new Slot();

        /// <param name="Read">(protocol, IPv6) to a fresh table.</param>
        public PortOwnerCache(Func<byte, bool, PortOwners> Read, Func<long> NowMs, int MaxAgeMs = 1000)
        {
            this.Read = Read;
            this.NowMs = NowMs;
            this.MaxAgeMs = MaxAgeMs;
        }

        public static PortOwnerCache ForThisMachine() => new PortOwnerCache(PortOwners.Snapshot, () => Environment.TickCount & int.MaxValue);

        public int? Find(byte Protocol, IPAddress LocalAddress, int Port, bool Fresh)
        {
            lock (Tcp) return FindLocked(Protocol, LocalAddress, Port, Fresh);
        }

        private int? FindLocked(byte Protocol, IPAddress LocalAddress, int Port, bool Fresh)
        {
            bool V6 = LocalAddress.AddressFamily == AddressFamily.InterNetworkV6;
            Slot S = Protocol == Packet.Tcp ? (V6 ? Tcp6 : Tcp) : (V6 ? Udp6 : Udp);
            long Now = NowMs();
            bool ReadNow = false;

            if (Fresh || S.Table == null || Now - S.TakenAt > MaxAgeMs) { Refresh(S, Protocol, V6, Now); ReadNow = true; }

            int? Owner = S.Table.Find(LocalAddress, Port);

            if (Owner != null) return Owner;

            var Key = (LocalAddress, Port);

            if (!ReadNow && !(S.Unowned.TryGetValue(Key, out long ConfirmedAt) && ConfirmedAt == S.TakenAt))
            {
                Refresh(S, Protocol, V6, Now);
                Owner = S.Table.Find(LocalAddress, Port);
                if (Owner != null) return Owner;
            }

            S.Unowned[Key] = S.TakenAt;
            return null;
        }

        private void Refresh(Slot S, byte Protocol, bool V6, long Now)
        {
            S.Table = Read(Protocol, V6);
            S.TakenAt = Now;

            // Ports confirmed unowned stay confirmed by the new read unless it shows an owner; stale ones are forgotten.
            var Keep = new List<(IPAddress, int)>();
            foreach (var Entry in S.Unowned)
                if (Now - Entry.Value <= MaxAgeMs && S.Table.Find(Entry.Key.Item1, Entry.Key.Item2) == null) Keep.Add(Entry.Key);

            S.Unowned.Clear();
            foreach (var K in Keep) S.Unowned[K] = Now;
        }
    }
}
