using System;
using System.Collections.Generic;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    internal enum ProxyRoute { Direct, Proxy, Blocked }

    /// <summary>Where one account's (or the app's) traffic goes. Blocked means nothing may leave.</summary>
    internal sealed class ProxyDecision
    {
        public ProxyRoute Route { get; private set; }

        /// <summary>Proxies to try, in order. One for a pinned/default proxy; up to the test limit for the pool.</summary>
        public List<ProxyEntry> Candidates { get; private set; } = new List<ProxyEntry>();

        /// <summary>The first candidate, or null.</summary>
        public ProxyEntry Entry => Candidates.FirstOrDefault();

        /// <summary>True when the candidates came from the proxies.txt pool; the one that works gets pinned to the account.</summary>
        public bool FromPool { get; private set; }

        /// <summary>Why the route is Blocked, in words safe to show and log (never a password).</summary>
        public string Reason { get; private set; }

        public static ProxyDecision Direct() => new ProxyDecision { Route = ProxyRoute.Direct };

        public static ProxyDecision Via(IEnumerable<ProxyEntry> Candidates, bool FromPool = false) => new ProxyDecision { Route = ProxyRoute.Proxy, Candidates = Candidates.ToList(), FromPool = FromPool };

        public static ProxyDecision Blocked(string Why) => new ProxyDecision { Route = ProxyRoute.Blocked, Reason = Why };
    }

    /// <summary>Lists of proxies, one per line (proxies.txt and the bulk "Set Proxy" paste).</summary>
    internal static class ProxyList
    {
        /// <summary>
        /// Parses every non-blank, non-# line. One bad line rejects the whole list and is named by its 1-based number,
        /// so a typo is fixed rather than silently shrinking the list.
        /// </summary>
        public static bool TryParse(IEnumerable<string> Lines, out List<ProxyEntry> Entries, out string Error)
        {
            Entries = new List<ProxyEntry>();
            Error = null;

            int Number = 0;

            foreach (string Line in Lines ?? Enumerable.Empty<string>())
            {
                Number++;

                if (string.IsNullOrWhiteSpace(Line) || Line.TrimStart().StartsWith("#")) continue;

                if (!ProxyEntry.TryParse(Line, out ProxyEntry Entry, out string Why))
                {
                    Entries.Clear();
                    Error = $"line {Number}: {Why}";
                    return false;
                }

                Entries.Add(Entry);
            }

            return true;
        }

        /// <summary>One proxy per target, in order, cycling when there are fewer proxies than targets (P1, P2, P3, P1, ...).</summary>
        public static List<ProxyEntry> RoundRobin(IReadOnlyList<ProxyEntry> Entries, int Count)
        {
            var Result = new List<ProxyEntry>();

            if (Entries == null || Entries.Count == 0) return Result;

            for (int i = 0; i < Count; i++) Result.Add(Entries[i % Entries.Count]);

            return Result;
        }
    }

    /// <summary>
    /// Decides the route for one account, without doing any I/O.
    /// Priority: the account's pinned proxy, then the app-wide default, then (if UseProxies is on) the proxies.txt pool.
    /// Every configured source fails closed: an invalid or empty setting is Blocked, never Direct.
    /// </summary>
    internal static class ProxySelection
    {
        /// <summary>A port nothing listens on: where blocked traffic is pointed, so code that forgets to check still fails.</summary>
        public const string Unreachable = "127.0.0.1:9";

        public static ProxyDecision Decide(string Pinned, string Default, bool UsePool, IEnumerable<string> PoolLines, int Limit, Random Rng, IReadOnlyDictionary<string, int> AssignedCounts = null)
        {
            if (!string.IsNullOrWhiteSpace(Pinned)) return Single(Pinned, "this account's proxy");
            if (!string.IsNullOrWhiteSpace(Default)) return Single(Default, "the default proxy");

            if (!UsePool) return ProxyDecision.Direct(); // the only road to Direct

            if (PoolLines == null) return ProxyDecision.Blocked("Use Proxies is on but proxies.txt was not found.");

            if (!ProxyList.TryParse(PoolLines, out List<ProxyEntry> Entries, out string Error))
                return ProxyDecision.Blocked($"proxies.txt {Error}");

            var Valid = Entries.Distinct().ToList();

            if (Valid.Count == 0) return ProxyDecision.Blocked("Use Proxies is on but proxies.txt has no proxies.");

            // Least-assigned first so accounts spread across the pool; random among equals.
            var Ordered = Valid
                .Select(Entry => new { Entry, Uses = AssignedCounts != null && AssignedCounts.TryGetValue(Entry.CanonicalUrl, out int N) ? N : 0, Tie = Rng.Next() })
                .OrderBy(X => X.Uses).ThenBy(X => X.Tie)
                .Take(Math.Max(1, Limit))
                .Select(X => X.Entry);

            return ProxyDecision.Via(Ordered, FromPool: true);
        }

        /// <summary>How many accounts are pinned to each proxy, keyed by canonical URL.</summary>
        public static Dictionary<string, int> CountAssignments(IEnumerable<string> PinnedProxies)
        {
            var Counts = new Dictionary<string, int>();

            foreach (string Raw in PinnedProxies)
                if (ProxyEntry.TryParse(Raw, out ProxyEntry Entry))
                    Counts[Entry.CanonicalUrl] = Counts.TryGetValue(Entry.CanonicalUrl, out int N) ? N + 1 : 1;

            return Counts;
        }

        /// <summary>
        /// Chromium arguments for browsing through a local bridge. Besides the proxy itself:
        /// host-resolver-rules makes every local DNS lookup fail (the bridge receives names, so none are needed),
        /// and the WebRTC policy stops STUN from revealing the real IP over UDP outside the proxy.
        /// </summary>
        public static List<string> ChromiumArgs(string BridgeAuthority) => new List<string>
        {
            $"--proxy-server={BridgeAuthority}",
            "--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"",
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            "--webrtc-ip-handling-policy=disable_non_proxied_udp",
        };

        /// <summary>Chromium arguments for a Blocked route: every request goes to a dead port.</summary>
        public static List<string> BlockedChromiumArgs() => ChromiumArgs(Unreachable);

        private static ProxyDecision Single(string Raw, string What) =>
            ProxyEntry.TryParse(Raw, out ProxyEntry Entry, out string Error)
                ? ProxyDecision.Via(new[] { Entry })
                : ProxyDecision.Blocked($"{char.ToUpperInvariant(What[0])}{What.Substring(1)} is invalid: {Error}.");
    }
}
