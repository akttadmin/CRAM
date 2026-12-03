using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System.Collections.Generic;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// Which account a Roblox process belongs to (by the browser tracker id the app puts on its command line),
    /// and what happens to its traffic. Anything that cannot be decided safely is blocked.
    /// </summary>
    [TestClass]
    public class GameRoutingTests
    {
        private const string PlayerCmd = "\"C:\\Roblox\\RobloxPlayerBeta.exe\" --app -t TICKET -j https://assetgame.roblox.com/x -b 123456789 --launchtime=1";

        private static Account Acc(string Tracker, string Proxy = null)
        {
            var A = new Account { BrowserTrackerID = Tracker, Username = "user" + Tracker };
            if (Proxy != null) A.Fields[AccountBrowser.ProxyFieldName] = Proxy;
            return A;
        }

        private static GameRoute Route(string Image, string Cmd, params Account[] Accounts) =>
            GameRouting.ForProcess(Image, Cmd, Accounts, A => ProxySelection.Decide(A.GetField(AccountBrowser.ProxyFieldName), null, false, null, 1, new System.Random(1)));

        [TestMethod]
        public void NonRobloxProcess_Passes()
        {
            Assert.AreEqual(GameAction.Pass, Route("chrome", "chrome.exe -b 123456789", Acc("123456789", "socks5://1.2.3.4:1080")).Action);
        }

        [TestMethod]
        public void RobloxForAProxiedAccount_IsProxied()
        {
            GameRoute R = Route("RobloxPlayerBeta", PlayerCmd, Acc("1"), Acc("123456789", "socks5://u:p@1.2.3.4:1080"));

            Assert.AreEqual(GameAction.Proxy, R.Action);
            Assert.AreEqual("1.2.3.4", R.Entry.Host);
            Assert.AreEqual("user123456789", R.Account.Username);
        }

        [TestMethod]
        public void TheLauncherIsMatchedByItsProtocolLink()
        {
            string Launcher = "\"C:\\Roblox\\RobloxPlayerLauncher.exe\" roblox-player:1+launchmode:play+gameinfo:T+browsertrackerid:123456789+robloxLocale:en_us";

            Assert.AreEqual(GameAction.Proxy, Route("RobloxPlayerLauncher", Launcher, Acc("123456789", "socks5://1.2.3.4:1080")).Action);
        }

        [TestMethod]
        public void RobloxForAnAccountWithoutProxy_Passes()
        {
            Assert.AreEqual(GameAction.Pass, Route("RobloxPlayerBeta", PlayerCmd, Acc("123456789")).Action);
        }

        [TestMethod]
        public void RobloxNotLaunchedByTheApp_Passes()
        {
            Assert.AreEqual(GameAction.Pass, Route("RobloxPlayerBeta", "RobloxPlayerBeta.exe --app", Acc("123456789", "socks5://1.2.3.4:1080")).Action);
            Assert.AreEqual(GameAction.Pass, Route("RobloxPlayerBeta", PlayerCmd.Replace("123456789", "999"), Acc("123456789", "socks5://1.2.3.4:1080")).Action);
        }

        [TestMethod]
        public void RobloxWithAnUnreadableCommandLine_IsBlocked()
        {
            GameRoute R = Route("RobloxPlayerBeta", null, Acc("123456789", "socks5://1.2.3.4:1080"));

            Assert.AreEqual(GameAction.Block, R.Action, "cannot tell whose it is, so it must not go direct");
        }

        [TestMethod]
        public void RobloxForAnAccountWithAnInvalidProxy_IsBlocked()
        {
            GameRoute R = Route("RobloxPlayerBeta", PlayerCmd, Acc("123456789", "socks5://u:hunter2@nonsense"));

            Assert.AreEqual(GameAction.Block, R.Action);
            Assert.IsFalse(R.Reason.Contains("hunter2"));
        }

        [DataTestMethod]
        [DataRow("http://1.2.3.4:8080")]
        [DataRow("socks4://1.2.3.4:1080")]
        public void RobloxForAnAccountOnANonSocks5Proxy_IsBlocked(string Proxy)
        {
            GameRoute R = Route("RobloxPlayerBeta", PlayerCmd, Acc("123456789", Proxy));

            Assert.AreEqual(GameAction.Block, R.Action, "its UDP game traffic could not be proxied");
            StringAssert.Contains(R.Reason, "SOCKS5");
        }

        [TestMethod]
        public void TrackerMustMatchWholeNumber()
        {
            Assert.AreEqual(GameAction.Pass, Route("RobloxPlayerBeta", PlayerCmd, Acc("12345678", "socks5://1.2.3.4:1080")).Action);
        }

        // ---------------- before launching ----------------

        private static readonly ProxyHealth.Result UdpOk = new ProxyHealth.Result { Ok = true }, UdpNo = new ProxyHealth.Result { Error = "the proxy does not support UDP" };

        private static ProxyDecision Via(string Proxy) => ProxySelection.Decide(Proxy, null, false, null, 1, new System.Random(1));

        [TestMethod]
        public void Launch_Direct_NeedsNothing()
        {
            Assert.IsNull(GameRouting.LaunchProblem(ProxyDecision.Direct(), Elevated: false, DriverProblem: "missing", CheckUdp: _ => UdpNo));
        }

        [TestMethod]
        public void Launch_Blocked_IsRefused()
        {
            StringAssert.Contains(GameRouting.LaunchProblem(Via("garbage"), true, null, _ => UdpOk), "invalid");
        }

        [TestMethod]
        public void Launch_Proxied_NeedsAdmin()
        {
            StringAssert.Contains(GameRouting.LaunchProblem(Via("socks5://1.2.3.4:1080"), false, null, _ => UdpOk), "administrator");
        }

        [TestMethod]
        public void Launch_Proxied_NeedsTheDriver()
        {
            Assert.AreEqual("WinDivert is missing", GameRouting.LaunchProblem(Via("socks5://1.2.3.4:1080"), true, "WinDivert is missing", _ => UdpOk));
        }

        [TestMethod]
        public void Launch_Proxied_NeedsUdpSupport()
        {
            StringAssert.Contains(GameRouting.LaunchProblem(Via("socks5://1.2.3.4:1080"), true, null, _ => UdpNo), "does not support UDP");
        }

        [TestMethod]
        public void Launch_Proxied_NonSocks5_IsRefusedBeforeAnyCheck()
        {
            bool Checked = false;

            StringAssert.Contains(GameRouting.LaunchProblem(Via("http://1.2.3.4:8080"), true, null, _ => { Checked = true; return UdpOk; }), "SOCKS5");
            Assert.IsFalse(Checked);
        }

        [TestMethod]
        public void Launch_Proxied_AllGood_IsAllowed()
        {
            Assert.IsNull(GameRouting.LaunchProblem(Via("socks5://1.2.3.4:1080"), true, null, _ => UdpOk));
        }
    }
}
