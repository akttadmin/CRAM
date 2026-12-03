using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>The logic behind the main window: search, the Proxy column, proxies by group, the command palette, saved layout.</summary>
    [TestClass]
    public class UiLogicTests
    {
        private static Account Acc(string User, string Group = "Default", string Alias = "", string Description = "", string Proxy = null)
        {
            var A = new Account { Username = User, Group = Group, Alias = Alias, Description = Description };
            if (Proxy != null) A.Fields[AccountBrowser.ProxyFieldName] = Proxy;
            return A;
        }

        private static ProxyEntry Entry(string Url) { Assert.IsTrue(ProxyEntry.TryParse(Url, out ProxyEntry E)); return E; }

        // ---------------- search ----------------

        [TestMethod]
        public void Search_EmptyMatchesEverything()
        {
            Assert.IsTrue(AccountFilter.Matches(Acc("bob"), ""));
            Assert.IsTrue(AccountFilter.Matches(Acc("bob"), "   "));
            Assert.IsTrue(AccountFilter.Matches(Acc("bob"), null));
        }

        [DataTestMethod]
        [DataRow("BOB")]      // username, any case
        [DataRow("farm")]     // alias
        [DataRow("trading")]  // description
        [DataRow("mains")]    // group
        public void Search_MatchesTheVisibleText(string Query)
        {
            Assert.IsTrue(AccountFilter.Matches(Acc("bobby", "Mains", "FarmBot", "for trading"), Query));
        }

        [TestMethod]
        public void Search_EveryWordMustMatch()
        {
            var A = Acc("bobby", "Mains", "FarmBot");

            Assert.IsTrue(AccountFilter.Matches(A, "bob farm"));
            Assert.IsFalse(AccountFilter.Matches(A, "bob alice"));
        }

        [TestMethod]
        public void Search_GroupPrefix_MatchesOnlyTheGroup()
        {
            Assert.IsTrue(AccountFilter.Matches(Acc("x", "Farm Alts"), "group:farm"));
            Assert.IsFalse(AccountFilter.Matches(Acc("farmer", "Mains"), "group:farm"));
        }

        [TestMethod]
        public void Search_ProxyPrefixes()
        {
            var With = Acc("a", Proxy: "socks5://u:p@1.2.3.4:1080");
            var Without = Acc("b");

            Assert.IsTrue(AccountFilter.Matches(Without, "proxy:none"));
            Assert.IsFalse(AccountFilter.Matches(With, "proxy:none"));
            Assert.IsTrue(AccountFilter.Matches(With, "proxy:any"));
            Assert.IsFalse(AccountFilter.Matches(Without, "proxy:any"));
            Assert.IsTrue(AccountFilter.Matches(With, "proxy:1.2.3"));
            Assert.IsFalse(AccountFilter.Matches(With, "proxy:9.9"));
        }

        [TestMethod]
        public void Search_NeverMatchesOnTheProxyPassword()
        {
            Assert.IsFalse(AccountFilter.Matches(Acc("a", Proxy: "socks5://user:hunter2@1.2.3.4:1080"), "hunter2"));
            Assert.IsFalse(AccountFilter.Matches(Acc("a", Proxy: "socks5://user:hunter2@1.2.3.4:1080"), "proxy:hunter2"));
        }

        // ---------------- Proxy column ----------------

        [TestMethod]
        public void ProxyColumn_OwnProxy_ShowsSchemeAndAddress_NeverTheLogin()
        {
            string Text = ProxyColumn.Describe(Acc("a", Proxy: "socks5://user:hunter2@1.2.3.4:1080"), null, false);

            Assert.AreEqual("socks5 1.2.3.4:1080", Text);
        }

        [TestMethod]
        public void ProxyColumn_InvalidProxy_SaysBlocked()
        {
            StringAssert.Contains(ProxyColumn.Describe(Acc("a", Proxy: "nonsense"), null, false), "blocked");
        }

        [TestMethod]
        public void ProxyColumn_FallsBackToDefault_ThenPool_ThenDirect()
        {
            Assert.AreEqual("default: 5.6.7.8:80", ProxyColumn.Describe(Acc("a"), "http://5.6.7.8:80", true));
            Assert.AreEqual("pool (picked on first use)", ProxyColumn.Describe(Acc("a"), null, true));
            Assert.AreEqual("", ProxyColumn.Describe(Acc("a"), null, false));
        }

        // ---------------- proxies by group ----------------

        private static readonly List<ProxyEntry> P = new List<ProxyEntry> { Entry("socks5://1.1.1.1:1"), Entry("socks5://2.2.2.2:2"), Entry("socks5://3.3.3.3:3") };

        [TestMethod]
        public void ByGroup_EachAccountGetsTheNextProxy_AcrossTheChosenGroups()
        {
            var Accounts = new List<Account> { Acc("a1", "A"), Acc("b1", "B"), Acc("a2", "A"), Acc("c1", "C"), Acc("b2", "B") };

            var Plan = GroupProxies.Plan(Accounts, new[] { "A", "B" }, P, GroupProxyMode.EachAccount, OnlyWithoutProxy: false);

            CollectionAssert.AreEqual(new[] { "a1", "b1", "a2", "b2" }, Plan.Select(X => X.Account.Username).ToArray(), "list order; group C untouched");
            CollectionAssert.AreEqual(new[] { "1.1.1.1", "2.2.2.2", "3.3.3.3", "1.1.1.1" }, Plan.Select(X => X.Entry.Host).ToArray(), "cycles when proxies run out");
        }

        [TestMethod]
        public void ByGroup_SharedPerGroup_GivesEachGroupOneProxy()
        {
            var Accounts = new List<Account> { Acc("a1", "A"), Acc("b1", "B"), Acc("a2", "A") };

            var Plan = GroupProxies.Plan(Accounts, new[] { "A", "B" }, P, GroupProxyMode.OnePerGroup, false);

            Assert.AreEqual("1.1.1.1", Plan.Single(X => X.Account.Username == "a1").Entry.Host);
            Assert.AreEqual("1.1.1.1", Plan.Single(X => X.Account.Username == "a2").Entry.Host);
            Assert.AreEqual("2.2.2.2", Plan.Single(X => X.Account.Username == "b1").Entry.Host);
        }

        [TestMethod]
        public void ByGroup_OnlyWithoutProxy_LeavesAssignedAccountsAlone()
        {
            var Accounts = new List<Account> { Acc("a1", "A", Proxy: "socks5://9.9.9.9:9"), Acc("a2", "A") };

            var Plan = GroupProxies.Plan(Accounts, new[] { "A" }, P, GroupProxyMode.EachAccount, OnlyWithoutProxy: true);

            Assert.AreEqual("a2", Plan.Single().Account.Username);
            Assert.AreEqual("1.1.1.1", Plan.Single().Entry.Host, "numbering starts at the first account that gets one");
        }

        [TestMethod]
        public void ByGroup_NoProxiesOrGroups_PlansNothing()
        {
            var Accounts = new List<Account> { Acc("a1", "A") };

            Assert.AreEqual(0, GroupProxies.Plan(Accounts, new[] { "A" }, new List<ProxyEntry>(), GroupProxyMode.EachAccount, false).Count);
            Assert.AreEqual(0, GroupProxies.Plan(Accounts, new string[0], P, GroupProxyMode.EachAccount, false).Count);
        }

        // ---------------- command palette ----------------

        private static readonly List<PaletteCommand> Commands = new List<PaletteCommand>
        {
            new PaletteCommand("Join Server", "Launch", () => { }),
            new PaletteCommand("Set Proxy...", "Proxy", () => { }),
            new PaletteCommand("Assign Proxies to Groups...", "Proxy", () => { }),
            new PaletteCommand("Edit Theme", "View", () => { }),
            new PaletteCommand("Remove Account", "Accounts", () => { }) { Keywords = "delete" },
        };

        private static string[] Find(string Query) => CommandSearch.Rank(Commands, Query).Select(C => C.Name).ToArray();

        [TestMethod]
        public void Palette_EmptyQueryListsEverythingInOrder()
        {
            Assert.AreEqual(Commands.Count, Find("").Length);
            Assert.AreEqual("Join Server", Find("")[0]);
        }

        [TestMethod]
        public void Palette_PrefixOfAWordBeatsAMatchInsideAWord()
        {
            CollectionAssert.AreEqual(new[] { "Set Proxy...", "Assign Proxies to Groups..." }, Find("prox"));
        }

        [TestMethod]
        public void Palette_InitialsAndCategoryAndKeywordsMatch()
        {
            Assert.AreEqual("Join Server", Find("js")[0]);
            CollectionAssert.Contains(Find("launch"), "Join Server");
            CollectionAssert.Contains(Find("delete"), "Remove Account");
        }

        [TestMethod]
        public void Palette_NoMatch_IsEmpty()
        {
            Assert.AreEqual(0, Find("zzzz").Length);
        }

        [TestMethod]
        public void Palette_DisabledCommandsAreHidden()
        {
            var List = new List<PaletteCommand> { new PaletteCommand("Join Server", "Launch", () => { }) { IsEnabled = () => false } };

            Assert.AreEqual(0, CommandSearch.Rank(List, "join").Count());
        }

        // ---------------- window placement ----------------

        private static readonly Rectangle Screen1 = new Rectangle(0, 0, 1920, 1040);

        [TestMethod]
        public void Placement_RoundTrips()
        {
            var Saved = new WindowPlacement(new Rectangle(100, 50, 900, 500), Maximized: true);

            Assert.IsTrue(WindowPlacement.TryParse(Saved.ToString(), out WindowPlacement Back));
            Assert.AreEqual(Saved.Bounds, Back.Bounds);
            Assert.IsTrue(Back.Maximized);
        }

        [DataTestMethod]
        [DataRow("")]
        [DataRow("1,2,3")]
        [DataRow("a,b,c,d,0")]
        [DataRow("0,0,-5,100,0")]
        public void Placement_RejectsGarbage(string Text)
        {
            Assert.IsFalse(WindowPlacement.TryParse(Text, out _));
        }

        [TestMethod]
        public void Placement_OffScreen_IsMovedBackOntoTheScreen()
        {
            var Saved = new WindowPlacement(new Rectangle(5000, 3000, 900, 500), false);

            Rectangle Fitted = Saved.FitTo(new[] { Screen1 }, new Size(784, 301));

            Assert.IsTrue(Screen1.Contains(Fitted), Fitted.ToString());
            Assert.AreEqual(new Size(900, 500), Fitted.Size);
        }

        [TestMethod]
        public void Placement_LargerThanTheScreen_IsShrunk_AndNeverBelowTheMinimum()
        {
            Assert.AreEqual(Screen1.Size, new WindowPlacement(new Rectangle(0, 0, 5000, 5000), false).FitTo(new[] { Screen1 }, new Size(784, 301)).Size);
            Assert.AreEqual(new Size(784, 301), new WindowPlacement(new Rectangle(10, 10, 100, 100), false).FitTo(new[] { Screen1 }, new Size(784, 301)).Size);
        }

        [TestMethod]
        public void Placement_OnScreen_IsKept()
        {
            var Bounds = new Rectangle(100, 100, 900, 500);

            Assert.AreEqual(Bounds, new WindowPlacement(Bounds, false).FitTo(new[] { Screen1 }, new Size(784, 301)));
        }

        // ---------------- windows opened beside the main window ----------------

        private static readonly Size Child = new Size(400, 300);

        [TestMethod]
        public void Beside_RightOfTheMainWindow_WhenItFits()
        {
            Point P = WindowPlacement.Beside(new Rectangle(100, 100, 800, 500), Child, new[] { Screen1 }, Below: false);

            Assert.AreEqual(new Point(900, 100), P);
        }

        [TestMethod]
        public void Beside_LeftOfTheMainWindow_WhenOnlyThatFits()
        {
            Point P = WindowPlacement.Beside(new Rectangle(1000, 100, 800, 500), Child, new[] { Screen1 }, Below: false);

            Assert.AreEqual(new Point(600, 100), P);
        }

        [TestMethod]
        public void Beside_BelowTheMainWindow_WhenAskedAndItFits()
        {
            Point P = WindowPlacement.Beside(new Rectangle(100, 100, 800, 500), Child, new[] { Screen1 }, Below: true);

            Assert.AreEqual(new Point(100, 600), P);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Beside_MaximizedMainWindow_StaysFullyOnTheScreen(bool Below)
        {
            var Maximized = new Rectangle(-8, -8, 1936, 1056); // how Windows reports a maximized window

            Point P = WindowPlacement.Beside(Maximized, Child, new[] { Screen1 }, Below);

            Assert.IsTrue(Screen1.Contains(new Rectangle(P, Child)), P.ToString());
        }

        [TestMethod]
        public void Beside_UsesTheScreenTheMainWindowIsOn()
        {
            var Left = new Rectangle(-1920, 0, 1920, 1040);
            var Main = new Rectangle(-1900, 50, 1880, 900); // on the left monitor, no room either side

            Point P = WindowPlacement.Beside(Main, Child, new[] { Screen1, Left }, Below: false);

            Assert.IsTrue(Left.Contains(new Rectangle(P, Child)), P.ToString());
        }

        // ---------------- saved columns ----------------

        [TestMethod]
        public void Columns_RoundTrip()
        {
            var Saved = new List<(bool Visible, int Width)> { (true, 130), (false, 120), (true, 0) };

            string Text = ColumnLayout.ToText(Saved);

            Assert.IsTrue(ColumnLayout.TryParse(Text, 3, out List<(bool Visible, int Width)> Back));
            CollectionAssert.AreEqual(Saved, Back);
        }

        [DataTestMethod]
        [DataRow("1:130;0:120")]          // a column was added since it was saved
        [DataRow("1:130;0:120;1:5;1:5")]  // or removed
        [DataRow("1:130;x:120;1:0")]
        [DataRow("1:130;0:-4;1:0")]
        [DataRow("1:130;0:99999;1:0")]
        [DataRow("")]
        [DataRow(null)]
        public void Columns_RejectAnythingElse(string Text)
        {
            Assert.IsFalse(ColumnLayout.TryParse(Text, 3, out _));
        }

        // ---------------- group dropdown ----------------

        [TestMethod]
        public void GroupChoice_NullOrEmptyMeansAllGroups_OtherwiseExactGroup()
        {
            Assert.IsTrue(AccountFilter.Matches(Acc("a", "Mains"), "", null));
            Assert.IsTrue(AccountFilter.Matches(Acc("a", "Mains"), "", "mains"));
            Assert.IsFalse(AccountFilter.Matches(Acc("a", "Mains 2"), "", "Mains"), "exact group, not a part of one");
            Assert.IsFalse(AccountFilter.Matches(Acc("a", "Mains"), "zzz", "Mains"), "the search still applies");
        }

        // ---------------- menu bar -> palette ----------------

        private static System.Windows.Forms.MenuStrip SampleMenu(out List<string> Ran)
        {
            var Log = new List<string>();
            Ran = Log;

            var Menu = new System.Windows.Forms.MenuStrip();
            var Accounts = new System.Windows.Forms.ToolStripMenuItem("&Accounts");
            var Copy = new System.Windows.Forms.ToolStripMenuItem("&Copy");

            Accounts.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem("&Add Account...", null, (s, e) => Log.Add("add")) { ShortcutKeys = System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.N });
            Accounts.DropDownItems.Add(new System.Windows.Forms.ToolStripSeparator());
            Accounts.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem("Remove", null, (s, e) => Log.Add("remove")) { ShortcutKeyDisplayString = "Del", Tag = "delete" });
            Accounts.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem("Hidden", null, (s, e) => Log.Add("hidden")) { Enabled = false });
            Copy.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem("Username", null, (s, e) => Log.Add("copy user")));
            Accounts.DropDownItems.Add(Copy);
            Menu.Items.Add(Accounts);

            return Menu;
        }

        [TestMethod]
        public void MenuCommands_EveryClickableItem_WithItsPathAsCategory()
        {
            var Commands = MenuCommands.From(SampleMenu(out _).Items);

            CollectionAssert.AreEqual(new[] { "Add Account", "Remove", "Hidden", "Copy: Username" }, Commands.Select(C => C.Name).ToArray(), "no &, no ..., submenus prefixed, separators skipped");
            Assert.IsTrue(Commands.All(C => C.Category == "Accounts"));
        }

        [TestMethod]
        public void MenuCommands_CarryShortcutsKeywordsAndEnabledState()
        {
            var Commands = MenuCommands.From(SampleMenu(out _).Items);

            Assert.AreEqual("Ctrl+N", Commands[0].Shortcut);
            Assert.AreEqual("Del", Commands[1].Shortcut);
            Assert.AreEqual("delete", Commands[1].Keywords, "a string Tag is the item's search keywords");
            Assert.IsFalse(Commands[2].IsEnabled());
        }

        [TestMethod]
        public void MenuCommands_RunClicksTheMenuItem()
        {
            var Commands = MenuCommands.From(SampleMenu(out List<string> Ran).Items);

            Commands.Single(C => C.Name == "Copy: Username").Run();

            CollectionAssert.AreEqual(new[] { "copy user" }, Ran);
        }
    }
}
