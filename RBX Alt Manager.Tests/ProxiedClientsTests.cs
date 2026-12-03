using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>ProxiedClients is the one place account API traffic gets its route (Rove's agent_builder() choke point).</summary>
    [TestClass]
    public class ProxiedClientsTests
    {
        // Nothing listens on these ports; bridges are created but never used for real traffic in these tests.
        private const string ProxyA = "socks5://127.0.0.1:1@user:pass";
        private const string ProxyB = "socks5://127.0.0.1:2@user:pass";

        private RestClient Shared;
        private List<Account> Accounts;

        [TestInitialize]
        public void Setup()
        {
            Shared = new RestClient("https://example.invalid/");
            Accounts = new List<Account>();

            ProxiedClients.Accounts = () => Accounts;
            ProxiedClients.Pin = (Account, Url) => Account.Fields[AccountBrowser.ProxyFieldName] = Url;
        }

        [TestCleanup]
        public void Cleanup()
        {
            ProxiedClients.DefaultProxy = null;
            ProxiedClients.UsePool = () => false;
            ProxiedClients.PoolLines = () => null;
            ProxiedClients.Reset();
            Shared.Dispose();
        }

        private Account WithProxy(string Proxy)
        {
            var Account = new Account();

            if (Proxy != null) Account.Fields[AccountBrowser.ProxyFieldName] = Proxy;

            Accounts.Add(Account);
            return Account;
        }

        private void PoolOf(params string[] Lines)
        {
            ProxiedClients.UsePool = () => true;
            ProxiedClients.PoolLines = () => Lines;
        }

        // ---------------- direct only when nothing is configured ----------------

        [TestMethod]
        public void AccountWithoutProxy_AndNothingElse_GetsSharedClient()
        {
            Assert.AreSame(Shared, ProxiedClients.For(WithProxy(null), Shared));
        }

        [TestMethod]
        public void Anonymous_WithoutDefault_GetsSharedClient()
        {
            Assert.AreSame(Shared, ProxiedClients.Anonymous(Shared));
        }

        [TestMethod]
        public void BlankDefault_IsTreatedAsNone()
        {
            ProxiedClients.DefaultProxy = "   ";

            Assert.AreSame(Shared, ProxiedClients.Anonymous(Shared));
        }

        // ---------------- pinned and default ----------------

        [TestMethod]
        public void AccountWithProxy_GetsDedicatedClient()
        {
            Assert.AreNotSame(Shared, ProxiedClients.For(WithProxy(ProxyA), Shared));
        }

        [TestMethod]
        public void AccountsOnSameProxy_ShareClient()
        {
            Assert.AreSame(ProxiedClients.For(WithProxy(ProxyA), Shared), ProxiedClients.For(WithProxy(ProxyA), Shared));
        }

        [TestMethod]
        public void DifferentSpellingsOfOneProxy_ShareOneRoute()
        {
            RestClient A = ProxiedClients.For(WithProxy("socks5://127.0.0.1:1@user:pass"), Shared);
            RestClient B = ProxiedClients.For(WithProxy("socks5://user:pass@127.0.0.1:1"), Shared);
            RestClient C = ProxiedClients.For(WithProxy("SOCKS5H://127.0.0.1:1:user:pass"), Shared);

            Assert.AreSame(A, B);
            Assert.AreSame(A, C);
            Assert.AreEqual(1, ProxiedClients.RouteCount);
        }

        [TestMethod]
        public void AccountsOnDifferentProxies_GetDifferentClients()
        {
            Assert.AreNotSame(ProxiedClients.For(WithProxy(ProxyA), Shared), ProxiedClients.For(WithProxy(ProxyB), Shared));
        }

        [TestMethod]
        public void ProxiedClient_KeepsSharedBaseUrlAndUserAgent()
        {
            using (var Custom = new RestClient(new RestClientOptions("https://gamejoin.example.invalid/") { UserAgent = "Roblox/WinInet" }))
            {
                RestClient Client = ProxiedClients.For(WithProxy(ProxyA), Custom);

                Assert.AreEqual(Custom.Options.BaseUrl, Client.Options.BaseUrl);
                Assert.AreEqual("Roblox/WinInet", Client.Options.UserAgent);
            }
        }

        [TestMethod]
        public void Anonymous_WithDefault_GetsProxiedClient()
        {
            ProxiedClients.DefaultProxy = ProxyA;

            Assert.AreNotSame(Shared, ProxiedClients.Anonymous(Shared));
        }

        [TestMethod]
        public void UnpinnedAccount_WithDefault_UsesDefaultRoute()
        {
            ProxiedClients.DefaultProxy = ProxyA;

            Assert.AreSame(ProxiedClients.Anonymous(Shared), ProxiedClients.For(WithProxy(null), Shared));
        }

        [TestMethod]
        public void PinnedAccount_OverridesDefault()
        {
            ProxiedClients.DefaultProxy = ProxyA;

            Assert.AreNotSame(ProxiedClients.Anonymous(Shared), ProxiedClients.For(WithProxy(ProxyB), Shared));
        }

        // ---------------- blocked ----------------

        [TestMethod]
        public void InvalidDefault_IsBlocked_NotShared()
        {
            ProxiedClients.DefaultProxy = "not a proxy";

            Assert.AreNotSame(Shared, ProxiedClients.Anonymous(Shared), "an invalid default must not fall back to a direct connection");
            Assert.AreEqual(ProxyRoute.Blocked, ProxiedClients.Decide(null).Route);
        }

        /// <summary>
        /// A blocked request must go to the dead end and nowhere else. The dead end (normally 127.0.0.1:9, where nothing
        /// listens) is pointed at a listener here so the test can see the request arrive there instead of leaving direct.
        /// (.NET Framework sends loopback targets direct whatever the proxy says, so the target must not be loopback;
        /// real traffic goes to *.roblox.com.)
        /// </summary>
        [TestMethod]
        public async Task Blocked_Client_SendsOnlyToTheDeadEnd()
        {
            var DeadEnd = new TcpListener(IPAddress.Loopback, 0);
            DeadEnd.Start();
            string Saved = ProxiedClients.DeadEnd;
            ProxiedClients.DeadEnd = $"127.0.0.1:{((IPEndPoint)DeadEnd.LocalEndpoint).Port}";

            try
            {
                Task<TcpClient> Arrived = DeadEnd.AcceptTcpClientAsync();
                RestResponse Response = await ProxiedClients.For(WithProxy("socks5://user:pass@nonsense"), Shared).ExecuteAsync(new RestRequest("x") { Timeout = 3000 });

                Assert.IsFalse(Response.IsSuccessful);
                Assert.AreSame(Arrived, await Task.WhenAny(Arrived, Task.Delay(1000)), "the blocked request did not go to the dead end");
                Arrived.Result.Dispose();
            }
            finally
            {
                ProxiedClients.DeadEnd = Saved;
                DeadEnd.Stop();
            }
        }

        [TestMethod]
        public void DeadEnd_IsNormallyUnreachable() => Assert.AreEqual("127.0.0.1:9", ProxiedClients.DeadEnd);

        // ---------------- pool: sticky per account ----------------

        [TestMethod]
        public void UnpinnedAccount_WithPoolOn_IsPinnedToTheLeastAssignedPoolProxy()
        {
            WithProxy("socks5://127.0.0.1:1"); // another account already on the first pool proxy
            Account Fresh = WithProxy(null);
            PoolOf("socks5://127.0.0.1:1", "socks5://127.0.0.1:2");

            RestClient Client = ProxiedClients.For(Fresh, Shared);

            Assert.AreNotSame(Shared, Client);
            Assert.AreEqual("socks5://127.0.0.1:2", Fresh.GetField(AccountBrowser.ProxyFieldName), "the pick is saved on the account");
            Assert.AreSame(Client, ProxiedClients.For(Fresh, Shared));
        }

        [TestMethod]
        public void PoolPick_IsSticky_AcrossARestart()
        {
            Account Fresh = WithProxy(null);
            PoolOf("socks5://127.0.0.1:2");
            ProxiedClients.For(Fresh, Shared);

            ProxiedClients.Reset(); // a new run of the app
            PoolOf("socks5://127.0.0.1:1", "socks5://127.0.0.1:3"); // the pool changed and no longer lists the pick

            ProxiedClients.For(Fresh, Shared);

            Assert.AreEqual("socks5://127.0.0.1:2", Fresh.GetField(AccountBrowser.ProxyFieldName), "an account keeps its IP; it is never silently swapped");
        }

        [TestMethod]
        public void UnpinnedAccount_WithAnEmptyPool_IsBlocked()
        {
            Account Fresh = WithProxy(null);
            PoolOf("# nothing here");

            Assert.AreNotSame(Shared, ProxiedClients.For(Fresh, Shared));
            Assert.AreEqual(ProxyRoute.Blocked, ProxiedClients.Decide(Fresh).Route);
            Assert.AreEqual(string.Empty, Fresh.GetField(AccountBrowser.ProxyFieldName));
        }

        [TestMethod]
        public void Anonymous_WithPoolOnly_StaysDirect()
        {
            PoolOf("socks5://127.0.0.1:1");

            Assert.AreSame(Shared, ProxiedClients.Anonymous(Shared), "public lookups carry no account identity, so the pool is for accounts only");
        }

        // ---------------- bridge lifecycle ----------------

        [TestMethod]
        public void Reset_DropsAllRoutes()
        {
            ProxiedClients.For(WithProxy(ProxyA), Shared);
            ProxiedClients.For(WithProxy(ProxyB), Shared);

            ProxiedClients.Reset();

            Assert.AreEqual(0, ProxiedClients.RouteCount);
        }

        [TestMethod]
        public void Prune_RemovesRoutesNoAccountUses()
        {
            Account Kept = WithProxy(ProxyA);
            Account Dropped = WithProxy(ProxyB);

            ProxiedClients.For(Kept, Shared);
            ProxiedClients.For(Dropped, Shared);

            Accounts.Remove(Dropped);
            ProxiedClients.Prune();

            Assert.AreEqual(1, ProxiedClients.RouteCount);
        }

        [TestMethod]
        public void Prune_KeepsDefaultRoute()
        {
            ProxiedClients.DefaultProxy = ProxyA;
            ProxiedClients.Anonymous(Shared);

            ProxiedClients.Prune();

            Assert.AreEqual(1, ProxiedClients.RouteCount);
        }

        [TestMethod]
        public void ChangingDefault_ReleasesOldDefaultRouteOnPrune()
        {
            ProxiedClients.DefaultProxy = ProxyA;
            ProxiedClients.Anonymous(Shared);

            ProxiedClients.DefaultProxy = ProxyB;
            ProxiedClients.Prune();

            Assert.AreEqual(0, ProxiedClients.RouteCount);
        }

        // ---------------- redaction ----------------

        [TestMethod]
        public void FieldsForDisplay_ShowWhereTheProxyIs_ButNeverItsLogin()
        {
            Account A = WithProxy("socks5://someuser:hunter2@1.2.3.4:1080");
            A.Fields["SavedPlaceId"] = "123";

            Dictionary<string, string> Shown = A.FieldsForDisplay();

            Assert.AreEqual("socks5://1.2.3.4:1080 (with login)", Shown[AccountBrowser.ProxyFieldName]);
            Assert.AreEqual("123", Shown["SavedPlaceId"]);
            Assert.IsFalse(string.Join(" ", Shown.Values).Contains("hunter2"));
            Assert.IsFalse(string.Join(" ", Shown.Values).Contains("someuser"));
            StringAssert.Contains(A.GetField(AccountBrowser.ProxyFieldName), "hunter2", "the stored value itself is unchanged");
        }

        [TestMethod]
        public void FieldsForDisplay_ShowABrokenProxyAsInvalid_NotAsNothing()
        {
            Assert.AreEqual("invalid proxy (requests are blocked)", WithProxy("socks5://u:hunter2@nonsense").FieldsForDisplay()[AccountBrowser.ProxyFieldName]);
        }

        [TestMethod]
        public void FieldsForDisplay_WithoutProxy_IsUnchanged()
        {
            Account A = WithProxy(null);
            A.Fields["Note"] = "hi";

            CollectionAssert.AreEquivalent(A.Fields.ToList(), A.FieldsForDisplay().ToList());
        }
    }
}
