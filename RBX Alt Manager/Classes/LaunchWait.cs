using System;
using System.Diagnostics;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    internal enum LaunchOutcome
    {
        /// <summary>The process ended: an old-style launcher that handed over to the client, or a client that closed.</summary>
        Exited,
        /// <summary>The process opened its window: the game client is up.</summary>
        WindowShown,
        /// <summary>Neither happened in time.</summary>
        TimedOut,
    }

    /// <summary>
    /// When a Roblox launch is over. The roblox-player: link used to start a short-lived launcher, so the account
    /// manager waited for it to exit; it now starts the game client itself, which runs until the player closes it.
    /// Waiting for that exit held up the next account of a bulk launch for as long as the first client stayed open.
    /// </summary>
    internal static class LaunchWait
    {
        public static LaunchOutcome Until(Func<bool> Exited, Func<bool> WindowShown, TimeSpan Timeout, int PollMs = 250)
        {
            var Clock = Stopwatch.StartNew();

            while (true)
            {
                try
                {
                    if (Exited()) return LaunchOutcome.Exited;
                    if (WindowShown()) return LaunchOutcome.WindowShown;
                }
                catch (Exception) { return LaunchOutcome.Exited; } // the process can no longer be queried

                if (Clock.Elapsed >= Timeout) return LaunchOutcome.TimedOut;

                Thread.Sleep(PollMs);
            }
        }

        public static LaunchOutcome For(Process P, TimeSpan Timeout) =>
            Until(() => P.HasExited, () => { P.Refresh(); return P.MainWindowHandle != IntPtr.Zero; }, Timeout);
    }
}
