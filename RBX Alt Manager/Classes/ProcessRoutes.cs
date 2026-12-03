using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Process id to route, fast enough for every packet: a process's name (and, for Roblox, its command line) is
    /// read once per TtlMs; the account's proxy decision is made on every call, so a changed proxy applies at once.
    /// Thread-safe.
    /// </summary>
    internal sealed class ProcessRoutes
    {
        private sealed class Info
        {
            public string Image, CommandLine;
            public long ReadAt;
            public GameAction LastAction;
        }

        private readonly Func<int, string> ImageOf, CommandLineOf;
        private readonly Func<IEnumerable<Account>> Accounts;
        private readonly Func<Account, ProxyDecision> Decide;
        private readonly Func<long> NowMs;
        private readonly int TtlMs;
        private readonly Dictionary<int, Info> Known = new Dictionary<int, Info>();

        public ProcessRoutes(Func<int, string> ImageOf, Func<int, string> CommandLineOf, Func<IEnumerable<Account>> Accounts, Func<Account, ProxyDecision> Decide, Func<long> NowMs, int TtlMs = 10000)
        {
            this.ImageOf = ImageOf;
            this.CommandLineOf = CommandLineOf;
            this.Accounts = Accounts;
            this.Decide = Decide;
            this.NowMs = NowMs;
            this.TtlMs = TtlMs;
        }

        /// <summary>Reads real processes: name from the process list, command line through WMI (Roblox only).</summary>
        public static ProcessRoutes ForThisMachine(Func<IEnumerable<Account>> Accounts, Func<Account, ProxyDecision> Decide) => new ProcessRoutes(
            Pid => { try { using (var P = Process.GetProcessById(Pid)) return P.ProcessName; } catch (Exception) { return null; } },
            Pid => { try { using (var P = Process.GetProcessById(Pid)) return P.GetCommandLine(); } catch (Exception) { return null; } },
            Accounts, Decide, () => Environment.TickCount & int.MaxValue);

        public GameRoute RouteOf(int Pid)
        {
            Info I;
            long Now = NowMs();

            lock (Known)
            {
                if (!Known.TryGetValue(Pid, out I) || Now - I.ReadAt > TtlMs)
                {
                    string Image = ImageOf(Pid);
                    Known[Pid] = I = new Info { Image = Image, CommandLine = GameRouting.IsRoblox(Image) ? CommandLineOf(Pid) : null, ReadAt = Now };
                }
            }

            if (!GameRouting.IsRoblox(I.Image)) return GameRoute.Pass;

            GameRoute Route;

            try { Route = GameRouting.ForProcess(I.Image, I.CommandLine, Accounts().ToList(), Decide); }
            catch (Exception) { Route = GameRoute.Blocked("the account list could not be read"); }

            I.LastAction = Route.Action;
            return Route;
        }

        /// <summary>Roblox processes last routed through a proxy or blocked, that are still running.</summary>
        public IEnumerable<int> Active(Func<int, bool> IsRunning)
        {
            List<int> Pids;
            lock (Known) Pids = Known.Where(K => K.Value.LastAction != GameAction.Pass).Select(K => K.Key).ToList();
            return Pids.Where(IsRunning).ToList();
        }
    }
}
