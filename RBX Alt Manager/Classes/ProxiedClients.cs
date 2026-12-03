using RestSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The one place Roblox API traffic gets its route (see ArchitectureTests). For an account:
    ///   1. its pinned proxy (the "Proxy" field), else
    ///   2. the app-wide <see cref="DefaultProxy"/>, else
    ///   3. if Use Proxies is on, a proxies.txt pick, saved onto the account so it stays on that IP, else
    ///   4. the shared client unchanged (direct): only when none of the above is configured.
    /// Anything configured but unusable is Blocked: requests go to a dead port, never directly.
    /// One local bridge is kept per distinct proxy and shared by every account and base URL that uses it.
    /// </summary>
    internal static class ProxiedClients
    {
        private sealed class Route : IDisposable
        {
            public IWebProxy WebProxy;
            public SocksBridge Bridge; // null for the blocked route
            public readonly ConcurrentDictionary<string, RestClient> Clients = new ConcurrentDictionary<string, RestClient>();

            public void Dispose()
            {
                foreach (RestClient Client in Clients.Values) Client.Dispose();

                Bridge?.Dispose();
            }
        }

        /// <summary>Sends everything to <see cref="DeadEnd"/>, where nothing listens, and never bypasses a host.</summary>
        private sealed class DeadEndProxy : IWebProxy
        {
            public ICredentials Credentials { get; set; }
            public Uri GetProxy(Uri Destination) => new Uri($"http://{DeadEnd}");
            public bool IsBypassed(Uri Host) => false;
        }

        /// <summary>Where blocked requests are sent. Always <see cref="ProxySelection.Unreachable"/> except in tests that watch it.</summary>
        internal static string DeadEnd = ProxySelection.Unreachable;

        private const string BlockedKey = "blocked:";

        private static readonly ConcurrentDictionary<string, Lazy<Route>> Routes = new ConcurrentDictionary<string, Lazy<Route>>();
        private static readonly object PinLock = new object();
        private static readonly Random Rng = new Random();

        private static string _DefaultProxy;

        /// <summary>Proxy for all traffic not covered by an account's own pinned proxy. Blank means none.</summary>
        public static string DefaultProxy
        {
            get => _DefaultProxy;
            set => _DefaultProxy = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        /// <summary>Whether the proxies.txt pool is on (the "UseProxies" setting).</summary>
        public static Func<bool> UsePool = () => false;

        /// <summary>The pool's lines, or null when proxies.txt does not exist.</summary>
        public static Func<IEnumerable<string>> PoolLines = () => null;

        /// <summary>Every account, to count how many are on each pool proxy.</summary>
        public static Func<IEnumerable<Account>> Accounts = () => Enumerable.Empty<Account>();

        /// <summary>Saves a pool pick onto an account (persisting it). Replaced by the app at startup.</summary>
        public static Action<Account, string> Pin = (Account, Url) => Account.Fields[AccountBrowser.ProxyFieldName] = Url;

        /// <summary>Number of live routes (one per distinct proxy in use). For diagnostics and tests.</summary>
        internal static int RouteCount => Routes.Count;

        /// <summary>Client for requests not made on behalf of a specific account (game lists, thumbnails, ...).</summary>
        public static RestClient Anonymous(RestClient Shared) => For(null, Shared);

        public static RestClient For(Account Account, RestClient Shared)
        {
            ProxyDecision Decision = Decide(Account, PinPoolPick: true);

            if (Decision.Route == ProxyRoute.Direct) return Shared;

            string Key = Decision.Route == ProxyRoute.Proxy ? Decision.Entry.CanonicalUrl : BlockedKey;
            Route Route = Routes.GetOrAdd(Key, K => new Lazy<Route>(() => CreateRoute(Decision))).Value;
            string BaseUrl = Shared.Options.BaseUrl?.ToString() ?? string.Empty;

            return Route.Clients.GetOrAdd($"{BaseUrl}|{Shared.Options.UserAgent}", _ => new RestClient(new RestClientOptions(BaseUrl)
            {
                UserAgent = Shared.Options.UserAgent,
                Proxy = Route.WebProxy
            }));
        }

        /// <summary>The route an account's traffic takes right now, without creating anything. Null = anonymous traffic.</summary>
        public static ProxyDecision Decide(Account Account) => Decide(Account, PinPoolPick: false);

        private static ProxyDecision Decide(Account Account, bool PinPoolPick)
        {
            string Pinned = Account?.GetField(AccountBrowser.ProxyFieldName);

            // The pool only serves accounts: public lookups carry no account identity.
            bool Pool = Account != null && string.IsNullOrWhiteSpace(Pinned) && DefaultProxy == null && UsePool();

            if (!Pool) return ProxySelection.Decide(Pinned, DefaultProxy, false, null, 1, Rng);

            lock (PinLock) // two requests for one fresh account must not pin two different proxies
            {
                Pinned = Account.GetField(AccountBrowser.ProxyFieldName);

                if (!string.IsNullOrWhiteSpace(Pinned)) return ProxySelection.Decide(Pinned, null, false, null, 1, Rng);

                var Counts = ProxySelection.CountAssignments(Accounts().Select(A => A?.GetField(AccountBrowser.ProxyFieldName)));
                ProxyDecision Decision = ProxySelection.Decide(null, null, true, PoolLines(), 1, Rng, Counts);

                if (PinPoolPick && Decision.Route == ProxyRoute.Proxy)
                {
                    Pin(Account, Decision.Entry.CanonicalUrl);
                    Program.Logger?.Info($"Assigned pool proxy {Decision.Entry} to {Account.Username}");
                }

                return Decision;
            }
        }

        /// <summary>
        /// Disposes routes that neither an account nor <see cref="DefaultProxy"/> uses any more.
        /// Call after proxy assignments change. A request already running on a pruned route may fail.
        /// </summary>
        public static void Prune()
        {
            var InUse = new HashSet<string>(Accounts().Select(A => Key(A?.GetField(AccountBrowser.ProxyFieldName))).Where(K => K != null));

            if (DefaultProxy != null) InUse.Add(Key(DefaultProxy));

            foreach (string Key in Routes.Keys.ToList())
                if (!InUse.Contains(Key) && Routes.TryRemove(Key, out Lazy<Route> Removed) && Removed.IsValueCreated)
                    Removed.Value.Dispose();
        }

        /// <summary>Disposes every bridge and client. Call on shutdown.</summary>
        public static void Reset()
        {
            foreach (string Key in Routes.Keys.ToList())
                if (Routes.TryRemove(Key, out Lazy<Route> Removed) && Removed.IsValueCreated)
                    Removed.Value.Dispose();
        }

        private static string Key(string Raw)
        {
            if (string.IsNullOrWhiteSpace(Raw)) return null;

            return ProxyEntry.TryParse(Raw, out ProxyEntry Entry) ? Entry.CanonicalUrl : BlockedKey;
        }

        private static Route CreateRoute(ProxyDecision Decision)
        {
            if (Decision.Route != ProxyRoute.Proxy)
            {
                Program.Logger?.Warn($"Requests are blocked: {Decision.Reason}");

                return new Route { WebProxy = new DeadEndProxy() };
            }

            var Bridge = new SocksBridge(Decision.Entry);

            Program.Logger?.Info($"Routing API traffic through {Decision.Entry}");

            return new Route { WebProxy = Bridge, Bridge = Bridge };
        }
    }
}
