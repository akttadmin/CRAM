using System;
using System.Collections.Generic;
using System.Net;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Answers "which process owns this local port" for every packet without reading the system tables each time.
    /// Rules: a port missing from the snapshot forces a re-read (so a socket bound after the snapshot is seen);
    /// a port that a fresh read confirms has no user-mode owner (kernel sockets) is remembered until the snapshot
    /// ages; snapshots older than MaxAgeMs are re-read; Fresh lookups (TCP SYNs) always re-read.
    /// The remaining gap: a port that changes hands between two reads less than MaxAgeMs apart.
    /// Not thread-safe; the redirector calls it from one capture thread per protocol.
    /// </summary>
    internal sealed class PortOwnerCache
    {
        private sealed class Slot
        {
            public PortOwners Table;
            public long TakenAt;
            public readonly Dictionary<(uint, int), long> Unowned = new Dictionary<(uint, int), long>();
        }

        private readonly Func<byte, PortOwners> Read;
        private readonly Func<long> NowMs;
        private readonly int MaxAgeMs;
        private readonly Slot Tcp = new Slot(), Udp = new Slot();

        public PortOwnerCache(Func<byte, PortOwners> Read, Func<long> NowMs, int MaxAgeMs = 1000)
        {
            this.Read = Read;
            this.NowMs = NowMs;
            this.MaxAgeMs = MaxAgeMs;
        }

        public static PortOwnerCache System() => new PortOwnerCache(PortOwners.Snapshot, () => Environment.TickCount & int.MaxValue);

        public int? Find(byte Protocol, IPAddress LocalAddress, int Port, bool Fresh)
        {
            Slot S = Protocol == Packet.Tcp ? Tcp : Udp;
            long Now = NowMs();
            bool ReadNow = false;

            if (Fresh || S.Table == null || Now - S.TakenAt > MaxAgeMs) { Refresh(S, Protocol, Now); ReadNow = true; }

            int? Owner = S.Table.Find(LocalAddress, Port);

            if (Owner != null) return Owner;

            var Key = (BitConverter.ToUInt32(LocalAddress.GetAddressBytes(), 0), Port);

            if (!ReadNow && !(S.Unowned.TryGetValue(Key, out long ConfirmedAt) && ConfirmedAt == S.TakenAt))
            {
                Refresh(S, Protocol, Now);
                Owner = S.Table.Find(LocalAddress, Port);
                if (Owner != null) return Owner;
            }

            S.Unowned[Key] = S.TakenAt;
            return null;
        }

        private void Refresh(Slot S, byte Protocol, long Now)
        {
            S.Table = Read(Protocol);
            S.TakenAt = Now;

            // Ports confirmed unowned stay confirmed by the new read unless it shows an owner; stale ones are forgotten.
            var Keep = new List<(uint, int)>();
            foreach (var Entry in S.Unowned)
                if (Now - Entry.Value <= MaxAgeMs && S.Table.Find(new IPAddress(Entry.Key.Item1), Entry.Key.Item2) == null) Keep.Add(Entry.Key);

            S.Unowned.Clear();
            foreach (var K in Keep) S.Unowned[K] = Now;
        }
    }
}
