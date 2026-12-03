using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    internal enum GameAction { Pass, Proxy, Block }

    /// <summary>What the redirector does with one process's traffic.</summary>
    internal sealed class GameRoute
    {
        public GameAction Action { get; private set; }
        public ProxyEntry Entry { get; private set; }
        public Account Account { get; private set; }

        /// <summary>Why it is blocked; safe to show and log.</summary>
        public string Reason { get; private set; }

        public static readonly GameRoute Pass = new GameRoute { Action = GameAction.Pass };

        public static GameRoute Via(ProxyEntry Entry, Account Account) => new GameRoute { Action = GameAction.Proxy, Entry = Entry, Account = Account };

        public static GameRoute Blocked(string Why, Account Account = null) => new GameRoute { Action = GameAction.Block, Reason = Why, Account = Account };
    }

    /// <summary>
    /// Decides, for the Roblox game client, which account a process belongs to and how its traffic is routed.
    /// The app launches every client with the account's browser tracker id ("-b id" for the player,
    /// "browsertrackerid:id" for the launcher), which ties a process to its account without guessing from timing.
    /// </summary>
    internal static class GameRouting
    {
        private static readonly Regex Tracker = new Regex(@"(?:\s-b\s+|browsertrackerid:)(\d+)(?!\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Roblox processes that talk to the network for a launch: the player, and the launcher/bootstrapper.</summary>
        public static bool IsRoblox(string ImageName) =>
            ImageName != null && ImageName.StartsWith("RobloxPlayer", StringComparison.OrdinalIgnoreCase);

        public static GameRoute ForProcess(string ImageName, string CommandLine, IEnumerable<Account> Accounts, Func<Account, ProxyDecision> Decide)
        {
            if (!IsRoblox(ImageName)) return GameRoute.Pass;

            if (CommandLine == null) return GameRoute.Blocked("could not read the Roblox process's command line to tell which account it belongs to");

            Match M = Tracker.Match(CommandLine);

            if (!M.Success) return GameRoute.Pass; // not launched by this app

            Account Account = Accounts.FirstOrDefault(A => A?.BrowserTrackerID == M.Groups[1].Value);

            if (Account == null) return GameRoute.Pass;

            ProxyDecision Decision = Decide(Account);

            switch (Decision.Route)
            {
                case ProxyRoute.Direct: return GameRoute.Pass;
                case ProxyRoute.Blocked: return GameRoute.Blocked(Decision.Reason, Account);
            }

            if (Decision.Entry.Scheme != ProxyScheme.Socks5)
                return GameRoute.Blocked($"Roblox game traffic is UDP and needs a SOCKS5 proxy with UDP support; {Decision.Entry} is not SOCKS5", Account);

            return GameRoute.Via(Decision.Entry, Account);
        }

        /// <summary>
        /// Checked before launching a client. Null means go ahead. A proxied account is launched only when the
        /// redirector can run (administrator, driver present) and its proxy carries UDP; otherwise the launch is
        /// refused rather than letting the client connect from the real IP.
        /// </summary>
        public static string LaunchProblem(ProxyDecision Decision, bool Elevated, string DriverProblem, Func<ProxyEntry, ProxyHealth.Result> CheckUdp)
        {
            if (Decision.Route == ProxyRoute.Direct) return null;
            if (Decision.Route == ProxyRoute.Blocked) return Decision.Reason;

            if (Decision.Entry.Scheme != ProxyScheme.Socks5)
                return $"Roblox game traffic is UDP and needs a SOCKS5 proxy with UDP support; {Decision.Entry} is not SOCKS5.";

            if (!Elevated) return "Routing the Roblox client through a proxy needs administrator rights. Restart the account manager as administrator.";

            if (DriverProblem != null) return DriverProblem;

            ProxyHealth.Result Udp = CheckUdp(Decision.Entry);

            return Udp.Ok ? null : $"{Decision.Entry} cannot carry Roblox game traffic: {Udp.Error}.";
        }
    }
}
