using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// When and how the Roblox game client is proxied. A proxied account's client is launched only after the
    /// redirector is running, the app is elevated and the proxy has passed a UDP check; otherwise the launch is
    /// refused with the reason. The redirector starts on the first proxied launch and stops once no proxied client
    /// is left (it routes every outbound packet of the machine through this process while it runs).
    /// </summary>
    internal static class GameProxy
    {
        public const int StopAfterIdleMs = 90000;

        /// <summary>Whether proxied accounts' game clients are routed through their proxies (Proxy menu setting).</summary>
        public static Func<bool> Enabled = () => false;

        public static Func<IEnumerable<Account>> Accounts = () => Enumerable.Empty<Account>();
        public static Action<string> Log = _ => { };

        private static readonly object Gate = new object();
        private static GameRedirector Redirector;
        private static ProcessRoutes Routes;
        private static Timer StopTimer;
        private static long LastLaunch;

        private static long Now => Environment.TickCount & int.MaxValue;

        public static bool Running { get { lock (Gate) return Redirector != null; } }

        /// <summary>
        /// Call before launching an account's client (it may block for a UDP check). Null means go ahead; for a
        /// proxied account the redirector is then running. Otherwise the reason the launch must not happen.
        /// </summary>
        public static string BeforeLaunch(Account Account)
        {
            if (!Enabled()) return null;

            ProxyDecision Decision = ProxiedClients.Decide(Account);

            string Problem = GameRouting.LaunchProblem(Decision, Program.Elevated, Decision.Route == ProxyRoute.Proxy ? WinDivertFiles.Problem() : null,
                Entry => ProxyHealth.CheckUdpAsync(Entry, Math.Max(AccountManager.ProxyTimeoutMs, 5000)).GetAwaiter().GetResult());

            if (Problem != null || Decision.Route == ProxyRoute.Direct) return Problem;

            lock (Gate)
            {
                LastLaunch = Now;

                if (Redirector != null) return null;

                try
                {
                    Routes = ProcessRoutes.ForThisMachine(Accounts, ProxiedClients.Decide);
                    Redirector = new GameRedirector(Routes.RouteOf, Log);
                    StopTimer = new Timer(_ => StopIfIdle(), null, 15000, 15000);
                }
                catch (Exception Ex)
                {
                    Routes = null;
                    Redirector = null;
                    return Ex is System.ComponentModel.Win32Exception ? Ex.Message : $"Could not start the game redirector: {Ex.Message}";
                }
            }

            return null;
        }

        /// <summary>Roblox clients currently routed (or blocked) by the redirector.</summary>
        public static List<int> ActiveClients()
        {
            ProcessRoutes R;
            lock (Gate) R = Routes;
            return R?.Active(IsRunning).ToList() ?? new List<int>();
        }

        private static void StopIfIdle()
        {
            lock (Gate)
            {
                if (Redirector == null || Now - LastLaunch < StopAfterIdleMs || Routes.Active(IsRunning).Any()) return;
                StopLocked();
            }
        }

        public static void Stop() { lock (Gate) StopLocked(); }

        private static void StopLocked()
        {
            StopTimer?.Dispose();
            StopTimer = null;
            Redirector?.Dispose();
            Redirector = null;
            Routes = null;
        }

        private static bool IsRunning(int Pid)
        {
            try { using (var P = Process.GetProcessById(Pid)) return !P.HasExited; }
            catch (Exception) { return false; }
        }
    }
}
