using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// The resolver behind every proxied path: an account's pinned proxy, then the default, then the pool.
    /// The rule (Rove's): "no proxy" is only ever the explicit absence of every setting. Anything configured
    /// but unusable is Blocked, never Direct.
    /// </summary>
    [TestClass]
    public class ProxySelectionTests
    {
        private const string Pinned = "socks5://10.0.0.1:1080@a:b";
        private const string Default = "socks5://10.0.0.2:1080@c:d";
        private static readonly string[] Pool = { "socks5://10.0.1.1:1080", "socks5://10.0.1.2:1080", "socks5://10.0.1.3:1080" };

        private static ProxyDecision Decide(string PinnedProxy = null, string DefaultProxy = null, bool UsePool = false, string[] PoolLines = null, int Limit = 10, int Seed = 1, IReadOnlyDictionary<string, int> Counts = null) =>
            ProxySelection.Decide(PinnedProxy, DefaultProxy, UsePool, PoolLines ?? Pool, Limit, new Random(Seed), Counts);

        // ---------------- the only road to Direct ----------------

        [TestMethod]
        public void NothingConfigured_AndPoolOff_IsTheOnlyDirect()
        {
            var D = Decide(UsePool: false);

            Assert.AreEqual(ProxyRoute.Direct, D.Route);
            Assert.AreEqual(0, D.Candidates.Count);
            Assert.IsNull(D.Reason);
        }

        [TestMethod]
        public void BlankPinnedAndDefault_AreTreatedAsNotSet()
        {
            Assert.AreEqual(ProxyRoute.Direct, Decide(PinnedProxy: "  ", DefaultProxy: "", UsePool: false).Route);
        }

        // ---------------- pinned and default ----------------

        [TestMethod]
        public void Pinned_WinsOverDefaultAndPool()
        {
            var D = Decide(PinnedProxy: Pinned, DefaultProxy: Default, UsePool: true);

            Assert.AreEqual(ProxyRoute.Proxy, D.Route);
            Assert.AreEqual("10.0.0.1", D.Candidates.Single().Host);
            Assert.AreSame(D.Candidates[0], D.Entry);
            Assert.IsFalse(D.FromPool);
        }

        [TestMethod]
        public void AccountProxyInvalid_IsBlocked_EvenWhenDefaultAndPoolExist()
        {
            var D = Decide(PinnedProxy: "socks5://user:hunter2@1.2.3.4:99999", DefaultProxy: Default, UsePool: true);

            Assert.AreEqual(ProxyRoute.Blocked, D.Route);
            Assert.AreEqual(0, D.Candidates.Count);
            StringAssert.Contains(D.Reason, "account's proxy");
            Assert.IsFalse(D.Reason.Contains("hunter2"), "reasons are shown to the user and logged");
        }

        [TestMethod]
        public void Default_IsUsedWhenNotPinned()
        {
            var D = Decide(DefaultProxy: Default, UsePool: true);

            Assert.AreEqual(ProxyRoute.Proxy, D.Route);
            Assert.AreEqual("10.0.0.2", D.Entry.Host);
            Assert.IsFalse(D.FromPool);
        }

        [TestMethod]
        public void DefaultProxyInvalid_IsBlocked_NotPool_NotDirect()
        {
            var D = Decide(DefaultProxy: "garbage", UsePool: true);

            Assert.AreEqual(ProxyRoute.Blocked, D.Route);
            StringAssert.Contains(D.Reason, "default proxy");
        }

        // ---------------- pool ----------------

        [TestMethod]
        public void Pool_IsUsedWhenNothingElseIsSet()
        {
            var D = Decide(UsePool: true);

            Assert.AreEqual(ProxyRoute.Proxy, D.Route);
            Assert.AreEqual(3, D.Candidates.Count);
            Assert.IsTrue(D.FromPool);
        }

        [TestMethod]
        public void Pool_Empty_IsBlocked_NotDirect()
        {
            var D = Decide(UsePool: true, PoolLines: new string[0]);

            Assert.AreEqual(ProxyRoute.Blocked, D.Route);
            StringAssert.Contains(D.Reason, "no proxies");
        }

        [TestMethod]
        public void Pool_MissingFile_IsBlocked()
        {
            Assert.AreEqual(ProxyRoute.Blocked, ProxySelection.Decide(null, null, true, null, 10, new Random(1)).Route);
        }

        [TestMethod]
        public void Pool_WithABadLine_IsBlocked_AndNamesTheLine()
        {
            var D = Decide(UsePool: true, PoolLines: new[] { "# header", "", "socks5://10.0.1.9:1080", "socks5://user:hunter2@nonsense" });

            Assert.AreEqual(ProxyRoute.Blocked, D.Route, "one bad line rejects the pool rather than silently shrinking it");
            StringAssert.Contains(D.Reason, "line 4");
            Assert.IsFalse(D.Reason.Contains("hunter2"));
        }

        [TestMethod]
        public void Pool_SkipsCommentsAndBlankLines()
        {
            Assert.AreEqual("10.0.1.9", Decide(UsePool: true, PoolLines: new[] { "# header", "", "  ", "socks5://10.0.1.9:1080" }).Entry.Host);
        }

        [TestMethod]
        public void Pool_IsIgnoredWhenUseProxiesIsOff()
        {
            Assert.AreEqual(ProxyRoute.Direct, Decide(UsePool: false, PoolLines: new[] { "garbage" }).Route);
        }

        [TestMethod]
        public void Pool_SpreadsAccounts_LeastAssignedFirst()
        {
            var Counts = new Dictionary<string, int>
            {
                ["socks5://10.0.1.1:1080"] = 3,
                ["socks5://10.0.1.2:1080"] = 0,
                ["socks5://10.0.1.3:1080"] = 1,
            };

            for (int Seed = 0; Seed < 20; Seed++) // order must not depend on the random tie-breaker
                CollectionAssert.AreEqual(new[] { "10.0.1.2", "10.0.1.3", "10.0.1.1" }, Decide(UsePool: true, Seed: Seed, Counts: Counts).Candidates.Select(C => C.Host).ToArray());
        }

        [TestMethod]
        public void Pool_CountsMatchAnySpellingOfTheProxy()
        {
            var Counts = new Dictionary<string, int> { ["socks5://10.0.1.1:1080"] = 5 };

            Assert.AreEqual("10.0.1.2", Decide(UsePool: true, PoolLines: new[] { "SOCKS5://10.0.1.1:1080/", "socks5://10.0.1.2:1080" }, Counts: Counts).Entry.Host);
        }

        [TestMethod]
        public void Pool_DuplicateSpellings_AreOneCandidate()
        {
            Assert.AreEqual(1, Decide(UsePool: true, PoolLines: new[] { "socks5://10.0.1.1:1080", "SOCKS5://10.0.1.1:1080/" }).Candidates.Count);
        }

        [TestMethod]
        public void Pool_RespectsTestLimit()
        {
            Assert.AreEqual(2, Decide(UsePool: true, Limit: 2).Candidates.Count);
        }

        [TestMethod]
        public void Pool_TiesAreShuffled()
        {
            string[] Lines = Enumerable.Range(1, 20).Select(i => $"socks5://10.0.2.{i}:1080").ToArray();
            string[] InOrder = Enumerable.Range(1, 20).Select(i => $"10.0.2.{i}").ToArray();

            var Hosts = Decide(UsePool: true, PoolLines: Lines, Limit: 20, Seed: 42).Candidates.Select(C => C.Host).ToArray();

            CollectionAssert.AreEquivalent(InOrder, Hosts);
            CollectionAssert.AreNotEqual(InOrder, Hosts);
        }

        [TestMethod]
        public void CountAssignments_GroupsSpellingsAndSkipsInvalid()
        {
            var Counts = ProxySelection.CountAssignments(new[] { "socks5://10.0.1.1:1080", "SOCKS5://10.0.1.1:1080/", "garbage", "", null, "socks5://10.0.1.2:1080" });

            Assert.AreEqual(2, Counts["socks5://10.0.1.1:1080"]);
            Assert.AreEqual(1, Counts["socks5://10.0.1.2:1080"]);
            Assert.AreEqual(2, Counts.Count);
        }

        // ---------------- proxy lists (proxies.txt and bulk paste) ----------------

        [TestMethod]
        public void ProxyList_ParsesEveryLine_SkippingCommentsAndBlanks()
        {
            Assert.IsTrue(ProxyList.TryParse(new[] { "# mine", "1.2.3.4:1080:u:p", "", "socks5://5.6.7.8:1080" }, out List<ProxyEntry> Entries, out string Error), Error);

            CollectionAssert.AreEqual(new[] { "1.2.3.4", "5.6.7.8" }, Entries.Select(E => E.Host).ToArray());
        }

        [TestMethod]
        public void ProxyList_OneBadLine_RejectsTheWholeList_WithItsLineNumber()
        {
            Assert.IsFalse(ProxyList.TryParse(new[] { "socks5://1.2.3.4:1080", "", "socks5://u:hunter2@1.2.3.4:0" }, out List<ProxyEntry> Entries, out string Error));

            Assert.AreEqual(0, Entries.Count);
            StringAssert.StartsWith(Error, "line 3");
            StringAssert.Contains(Error, "port");
            Assert.IsFalse(Error.Contains("hunter2"));
        }

        [TestMethod]
        public void ProxyList_Empty_ParsesToNothing()
        {
            Assert.IsTrue(ProxyList.TryParse(new[] { "", "# none" }, out List<ProxyEntry> Entries, out _));
            Assert.AreEqual(0, Entries.Count);
        }

        [TestMethod]
        public void RoundRobin_AssignsInOrder_AndCycles()
        {
            ProxyList.TryParse(new[] { "1.1.1.1:1", "2.2.2.2:2", "3.3.3.3:3" }, out List<ProxyEntry> Entries, out _);

            CollectionAssert.AreEqual(new[] { "1.1.1.1", "2.2.2.2", "3.3.3.3", "1.1.1.1", "2.2.2.2" }, ProxyList.RoundRobin(Entries, 5).Select(E => E.Host).ToArray());
        }

        [TestMethod]
        public void RoundRobin_MoreProxiesThanAccounts_UsesTheFirstOnes()
        {
            ProxyList.TryParse(new[] { "1.1.1.1:1", "2.2.2.2:2", "3.3.3.3:3" }, out List<ProxyEntry> Entries, out _);

            CollectionAssert.AreEqual(new[] { "1.1.1.1", "2.2.2.2" }, ProxyList.RoundRobin(Entries, 2).Select(E => E.Host).ToArray());
        }

        [TestMethod]
        public void RoundRobin_NoProxies_GivesNothing()
        {
            Assert.AreEqual(0, ProxyList.RoundRobin(new List<ProxyEntry>(), 3).Count);
        }

        // ---------------- Chromium ----------------

        [TestMethod]
        public void ChromiumArgs_PointAtTheBridge_AndBlockLocalDnsAndWebRtcLeaks()
        {
            var Args = ProxySelection.ChromiumArgs("127.0.0.1:54321");

            CollectionAssert.Contains(Args, "--proxy-server=127.0.0.1:54321");
            CollectionAssert.Contains(Args, "--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"");
            CollectionAssert.Contains(Args, "--force-webrtc-ip-handling-policy=disable_non_proxied_udp");
            CollectionAssert.Contains(Args, "--webrtc-ip-handling-policy=disable_non_proxied_udp");
        }

        [TestMethod]
        public void Blocked_ChromiumArgs_PointAtUnreachable()
        {
            CollectionAssert.Contains(ProxySelection.BlockedChromiumArgs(), "--proxy-server=127.0.0.1:9");
            CollectionAssert.Contains(ProxySelection.BlockedChromiumArgs(), "--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"");
        }
    }
}
