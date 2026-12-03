using System;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// The roblox-player: link now starts the game client itself, which runs until the player closes it. A launch
    /// is therefore over once that process shows a window (or exits, as an old-style launcher does), not when it exits.
    /// </summary>
    [TestClass]
    public class LaunchWaitTests
    {
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

        [TestMethod]
        public void ClientThatNeverExits_DoneOnceItsWindowShows()
        {
            int Polls = 0;
            var Clock = Stopwatch.StartNew();

            LaunchOutcome Result = LaunchWait.Until(Exited: () => false, WindowShown: () => ++Polls >= 3, Long, PollMs: 1);

            Assert.AreEqual(LaunchOutcome.WindowShown, Result);
            Assert.IsTrue(Clock.Elapsed < TimeSpan.FromSeconds(2), Clock.Elapsed.ToString());
        }

        [TestMethod]
        public void LauncherThatExits_DoneWhenItExits()
        {
            int Polls = 0;

            Assert.AreEqual(LaunchOutcome.Exited, LaunchWait.Until(Exited: () => ++Polls >= 3, WindowShown: () => false, Long, PollMs: 1));
        }

        [TestMethod]
        public void NothingHappens_GivesUpAtTheTimeout()
        {
            var Clock = Stopwatch.StartNew();

            LaunchOutcome Result = LaunchWait.Until(() => false, () => false, TimeSpan.FromMilliseconds(150), PollMs: 5);

            Assert.AreEqual(LaunchOutcome.TimedOut, Result);
            Assert.IsTrue(Clock.Elapsed >= TimeSpan.FromMilliseconds(150) && Clock.Elapsed < TimeSpan.FromSeconds(3), Clock.Elapsed.ToString());
        }

        [TestMethod]
        public void ProcessThatCanNoLongerBeQueried_CountsAsExited()
        {
            Assert.AreEqual(LaunchOutcome.Exited, LaunchWait.Until(() => throw new InvalidOperationException("gone"), () => false, Long, PollMs: 1));
        }

        [TestMethod]
        public void RealProcessThatKeepsRunning_DoesNotBlockUntilItExits()
        {
            // A stand-in for the game client: a process that runs for a minute and has no window.
            using (var P = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false }))
            {
                try
                {
                    var Clock = Stopwatch.StartNew();

                    LaunchOutcome Result = LaunchWait.For(P, TimeSpan.FromMilliseconds(400));

                    Assert.AreEqual(LaunchOutcome.TimedOut, Result);
                    Assert.IsTrue(Clock.Elapsed < TimeSpan.FromSeconds(5), Clock.Elapsed.ToString());
                }
                finally { try { P.Kill(); } catch { } }
            }
        }
    }
}
