using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System.Threading.Tasks;
using static RBX_Alt_Manager.Tests.ProxyWireTests;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// The manual "Test Proxy" check: it opens one tunnel through the proxy and reports either the time it took
    /// or the exact reason it failed (Rove's proxy_check reports {ok, ms, error}).
    /// </summary>
    [TestClass]
    public class ProxyHealthTests
    {
        [TestMethod]
        public async Task WorkingProxy_IsOk_AndReportsLatency()
        {
            var Echo = StartEcho(out int EchoPort);

            try
            {
                using (var Fake = new FakeSocksServer { RelayToLoopback = true, Login = "u:p" })
                {
                    ProxyHealth.Result R = await ProxyHealth.CheckAsync(Entry($"socks5://u:p@127.0.0.1:{Fake.Port}"), "127.0.0.1", EchoPort, 5000);

                    Assert.IsTrue(R.Ok, R.Error);
                    Assert.IsNull(R.Error);
                    Assert.IsTrue(R.LatencyMs >= 0 && R.LatencyMs < 5000, $"latency {R.LatencyMs}");
                }
            }
            finally { Echo.Stop(); }
        }

        [TestMethod]
        public async Task WrongPassword_SaysTheLoginWasRejected()
        {
            using (var Fake = new FakeSocksServer { Login = "u:right" })
            {
                ProxyHealth.Result R = await ProxyHealth.CheckAsync(Entry($"socks5://u:hunter2@127.0.0.1:{Fake.Port}"), "leak-check.invalid", 443, 5000);

                Assert.IsFalse(R.Ok);
                StringAssert.Contains(R.Error, "rejected the username or password");
                Assert.IsFalse(R.ToString().Contains("hunter2"));
            }
        }

        [TestMethod]
        public async Task MissingLogin_SaysTheProxyNeedsOne()
        {
            using (var Fake = new FakeSocksServer { Login = "u:p" })
            {
                ProxyHealth.Result R = await ProxyHealth.CheckAsync(Entry($"socks5://127.0.0.1:{Fake.Port}"), "leak-check.invalid", 443, 5000);

                Assert.IsFalse(R.Ok);
                StringAssert.Contains(R.Error, "needs a username and password");
            }
        }

        [TestMethod]
        public async Task ProxyDown_SaysItCouldNotBeReached()
        {
            ProxyHealth.Result R = await ProxyHealth.CheckAsync(Entry($"socks5://127.0.0.1:{DeadPort()}"), "leak-check.invalid", 443, 5000);

            Assert.IsFalse(R.Ok);
            StringAssert.Contains(R.Error, "could not reach the proxy");
        }

        [TestMethod]
        public async Task RefusedTarget_ReportsTheProxysReason()
        {
            using (var Fake = new FakeSocksServer()) // refuses every CONNECT with REP 02
            {
                ProxyHealth.Result R = await ProxyHealth.CheckAsync(Entry($"socks5://127.0.0.1:{Fake.Port}"), "leak-check.invalid", 443, 5000);

                Assert.IsFalse(R.Ok);
                StringAssert.Contains(R.Error, "rules do not allow");
                Assert.AreEqual("leak-check.invalid", (await SingleSeen(Fake)).Host, "the check itself must not resolve the name locally");
            }
        }
    }
}
