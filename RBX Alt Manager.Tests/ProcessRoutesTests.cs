using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>Process id to route, for every packet: process details are read once per process, the account's proxy every time.</summary>
    [TestClass]
    public class ProcessRoutesTests
    {
        private const int Roblox = 10, Chrome = 20, Gone = 30, WebView = 40, WebViewChild = 41, ChromeChild = 50;

        private long Now;
        private int ImageReads, CommandReads;
        private Account Acc;
        private List<Account> Accounts;
        private Func<IEnumerable<Account>> AccountsSource;
        private ProcessRoutes Routes;

        [TestInitialize]
        public void Setup()
        {
            Now = 0; ImageReads = 0; CommandReads = 0;
            Acc = new Account { BrowserTrackerID = "123456789", Username = "a" };
            Acc.Fields[AccountBrowser.ProxyFieldName] = "socks5://1.2.3.4:1080";
            Accounts = new List<Account> { Acc };
            AccountsSource = () => Accounts;

            Routes = new ProcessRoutes(
                Pid => { ImageReads++; return Pid == Roblox ? "RobloxPlayerBeta" : Pid == Chrome ? "chrome" : Pid == WebView || Pid == WebViewChild ? "msedgewebview2" : Pid == ChromeChild ? "chrome" : null; },
                Pid => { CommandReads++; return "RobloxPlayerBeta.exe --app -t X -b 123456789"; },
                () => AccountsSource(),
                A => ProxySelection.Decide(A.GetField(AccountBrowser.ProxyFieldName), null, false, null, 1, new Random(1)),
                () => Now, TtlMs: 10000,
                ParentOf: Pid => Pid == WebView ? Roblox : Pid == WebViewChild ? WebView : Pid == ChromeChild ? Chrome : Pid == Roblox ? 1 : (int?)null);
        }

        [TestMethod]
        public void OtherProgram_Passes_WithoutReadingItsCommandLine()
        {
            Assert.AreEqual(GameAction.Pass, Routes.RouteOf(Chrome).Action);
            Assert.AreEqual(0, CommandReads);
        }

        [TestMethod]
        public void ExitedProcess_Passes()
        {
            Assert.AreEqual(GameAction.Pass, Routes.RouteOf(Gone).Action);
        }

        [TestMethod]
        public void ProcessDetails_AreReadOnce()
        {
            for (int i = 0; i < 5; i++) Assert.AreEqual(GameAction.Proxy, Routes.RouteOf(Roblox).Action);

            Assert.AreEqual(1, ImageReads);
            Assert.AreEqual(1, CommandReads);
        }

        [TestMethod]
        public void ProcessDetails_AreReadAgainAfterTheTtl()
        {
            Routes.RouteOf(Roblox);
            Now += 10001;
            Routes.RouteOf(Roblox);

            Assert.AreEqual(2, ImageReads);
        }

        [TestMethod]
        public void AChangedProxy_AppliesImmediately()
        {
            Assert.AreEqual(GameAction.Proxy, Routes.RouteOf(Roblox).Action);

            Acc.Fields[AccountBrowser.ProxyFieldName] = "garbage";

            Assert.AreEqual(GameAction.Block, Routes.RouteOf(Roblox).Action);
        }

        [TestMethod]
        public void AccountListUnavailable_BlocksRoblox_ButNotOthers()
        {
            AccountsSource = () => throw new InvalidOperationException("Collection was modified");

            Assert.AreEqual(GameAction.Block, Routes.RouteOf(Roblox).Action);
            Assert.AreEqual(GameAction.Pass, Routes.RouteOf(Chrome).Action);
        }

        [TestMethod]
        public void ProcessesStartedByAProxiedClient_FollowItsRoute()
        {
            // Roblox opens some pages in WebView2; those processes do not carry the tracker id.
            Assert.AreEqual(GameAction.Proxy, Routes.RouteOf(WebView).Action);
            Assert.AreEqual(GameAction.Proxy, Routes.RouteOf(WebViewChild).Action, "grandchildren too");

            Acc.Fields[AccountBrowser.ProxyFieldName] = "garbage";
            Assert.AreEqual(GameAction.Block, Routes.RouteOf(WebView).Action);
        }

        [TestMethod]
        public void ProcessesStartedByOtherPrograms_Pass()
        {
            Assert.AreEqual(GameAction.Pass, Routes.RouteOf(ChromeChild).Action);
        }

        [TestMethod]
        public void Active_ListsRobloxProcessesThatAreProxiedOrBlocked()
        {
            Routes.RouteOf(Roblox);
            Routes.RouteOf(Chrome);

            CollectionAssert.AreEqual(new[] { Roblox }, Routes.Active(Pid => true).ToArray());
            Assert.AreEqual(0, Routes.Active(Pid => false).Count(), "exited processes are not active");
        }
    }
}
