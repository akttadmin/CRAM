using BrightIdeasSoftware;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RBX_Alt_Manager
{
    /// <summary>
    /// The main window's frame: menu bar, search and group filter, the account list beside a resizable side panel,
    /// the status bar, the command palette (Ctrl+K) and the saved layout. The designer's controls are re-parented
    /// here, so their handlers in AccountManager.cs are unchanged.
    /// </summary>
    public partial class AccountManager
    {
        private MenuStrip MainMenu;
        private StatusStrip MainStatus;
        private ToolStripStatusLabel StatusCounts, StatusProxy, StatusGame;
        private SplitContainer MainSplit;
        private TableLayoutPanel SidePanel;
        private BorderedTextBox SearchBox;
        private ComboBox GroupFilter;
        private Label SelectedHeader;
        private OLVColumn ProxyCol;
        private Timer StatusTimer;
        private ToolStripMenuItem ProxyBarMenu, ColumnsItem, ShowGroupsItem, HideUsernamesItem, CompactRowsItem, SidePanelItem;

        private const string PlacementSetting = "MainWindow";
        private const string SideWidthSetting = "SidePanelWidth";
        private const string ColumnsSetting = "AccountListColumns";
        private const string ShowGroupsSetting = "ShowGroups";
        private const string CompactSetting = "CompactRows";
        private const string SidePanelSetting = "ShowSidePanel";

        private static int Px(int Value) => (int)(Value * Program.Scale);

        private sealed class GroupChoice
        {
            public string Key; // null = every group
            public string Text;
            public override string ToString() => Text;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, string lParam);

        // ------------------------------------------------------------------ layout

        /// <summary>Called from the constructor after InitializeComponent and before Rescale, so Rescale scales the new layout too.</summary>
        private void BuildShell()
        {
            SuspendLayout();

            AutoScaleMode = AutoScaleMode.None; // the new font must not stretch the layout a second time
            Font = new Font("Segoe UI", 9f);
            AccountsView.Font = new Font("Segoe UI", 9.25f);
            MaximizeBox = true;
            ClientSize = new Size(1000, 580);
            MinimumSize = new Size(780, 460);

            BuildAccountList();
            BuildMenu();

            // search row
            SearchBox = new BorderedTextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 3, 6, 3) };
            SearchBox.HandleCreated += (s, e) => SendMessage(SearchBox.Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, "Search accounts  (Ctrl+F)   e.g.  farm   group:mains   proxy:none");
            SearchBox.TextChanged += (s, e) => ApplyFilter();
            SearchBox.KeyDown += SearchBox_KeyDown;

            GroupFilter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 3, 6, 3) };
            GroupFilter.DropDown += (s, e) => RefreshGroupChoices();
            GroupFilter.SelectedIndexChanged += (s, e) => ApplyFilter();
            RefreshGroupChoices();

            Add.Text = "Add Account";
            Add.Size = new Size(118, 27);
            Remove.Size = new Size(84, 27);
            foreach (Control C in new Control[] { Add, Remove }) { C.Anchor = AnchorStyles.None; C.Margin = new Padding(0, 2, 6, 2); }
            ArgumentsB.Anchor = ConfigButton.Anchor = AnchorStyles.None;

            var TopBar = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 6, RowCount = 1, Padding = new Padding(8, 6, 8, 2) };
            TopBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 5; i++) TopBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            TopBar.Controls.Add(SearchBox, 0, 0);
            TopBar.Controls.Add(GroupFilter, 1, 0);
            TopBar.Controls.Add(Add, 2, 0);
            TopBar.Controls.Add(Remove, 3, 0);
            TopBar.Controls.Add(ArgumentsB, 4, 0);
            TopBar.Controls.Add(ConfigButton, 5, 0);

            // list (left) and side panel (right)
            MainSplit = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2, SplitterWidth = 6, TabStop = false };
            MainSplit.Panel1.Padding = new Padding(8, 4, 0, 6);
            MainSplit.Panel2.Padding = new Padding(0, 0, 4, 6);

            AccountsView.Dock = DockStyle.Fill;
            var DownloadRow = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
            DLChromiumLabel.Anchor = DownloadProgressBar.Anchor = AnchorStyles.Left;
            DownloadRow.Controls.Add(DLChromiumLabel);
            DownloadRow.Controls.Add(DownloadProgressBar);
            MainSplit.Panel1.Controls.Add(AccountsView);
            MainSplit.Panel1.Controls.Add(DownloadRow);

            BuildSidePanel();
            MainSplit.Panel2.Controls.Add(SidePanel);

            // status bar
            StatusCounts = new ToolStripStatusLabel();
            StatusProxy = new ToolStripStatusLabel { Margin = new Padding(16, 3, 0, 2) };
            StatusGame = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleRight };
            StatusGame.Click += (s, e) => ProxyBarMenu.ShowDropDown();
            MainStatus = new StatusStrip { SizingGrip = true };
            MainStatus.Items.AddRange(new ToolStripItem[] { StatusCounts, StatusProxy, StatusGame });

            // Docking runs from the last control added to the first: status (bottom), menu, search row, then the rest.
            Controls.Clear();
            Controls.Add(PasswordPanel);
            Controls.Add(MainSplit);
            Controls.Add(TopBar);
            Controls.Add(MainMenu);
            Controls.Add(MainStatus);
            MainMenuStrip = MainMenu;

            // still used for their state and handlers, no longer shown
            HideUsernamesCheckbox.Visible = false;
            EditTheme.Visible = false;

            // The list's groups live in its window handle, which WinForms recreates when some properties change
            // (and moving the list into the new layout does it too); build them again whenever that happens.
            AccountsView.HandleCreated += (s, e) => { if (IsHandleCreated) BeginInvoke(new Action(RebuildGroups)); };
            Shown += (s, e) => RebuildGroups();

            AccountsView.KeyDown += AccountsView_ShellKeyDown;
            AccountsView.SelectedIndexChanged += (s, e) => UpdateSelectionState();
            AccountsView.ItemsChanged += (s, e) => UpdateStatus();

            ResumeLayout(false);
        }

        private void BuildAccountList()
        {
            ProxyCol = new OLVColumn("Proxy", null)
            {
                IsEditable = false,
                Sortable = false,
                Width = 170,
                AspectGetter = O => O is Account A ? ProxyColumn.Describe(A, ProxiedClients.DefaultProxy, General.Get<bool>("UseProxies")) : "",
            };

            AccountsView.AllColumns.Add(ProxyCol);
            Description.FillsFreeSpace = true;
            AccountsView.UseFiltering = true;
            AccountsView.RebuildColumns();
        }

        private static Label Header(string Text) => new Label
        {
            Text = Text,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI Semibold", 9.75f),
            Tag = "UseControlFont", // keep this font (scaled) when Rescale runs
            Margin = new Padding(3, 10, 3, 4),
        };

        /// <summary>One row: the first control stretches, the rest keep their size.</summary>
        private static TableLayoutPanel Line(Control Fill, params Control[] Rest)
        {
            var Row = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 1 + Rest.Length, RowCount = 1, Margin = Padding.Empty };

            Row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Fill.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            Fill.Margin = new Padding(3);
            Row.Controls.Add(Fill, 0, 0);

            for (int i = 0; i < Rest.Length; i++)
            {
                Row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                Rest[i].Anchor = AnchorStyles.None;
                Rest[i].Margin = new Padding(3);
                Row.Controls.Add(Rest[i], i + 1, 0);
            }

            return Row;
        }

        /// <summary>Two controls side by side, half the width each.</summary>
        private static TableLayoutPanel Pair(Control Left, Control Right)
        {
            var Row = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };

            Row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            Row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

            foreach (Control C in new[] { Left, Right })
            {
                C.Dock = DockStyle.Fill;
                C.Margin = new Padding(3);
                if (C is Button) C.Height = 27;
            }

            Row.Controls.Add(Left, 0, 0);
            Row.Controls.Add(Right, 1, 0);
            return Row;
        }

        private void BuildSidePanel()
        {
            SidePanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, Padding = new Padding(0, 0, 4, 0) };
            SidePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            void Row(Control C)
            {
                SidePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                SidePanel.Controls.Add(C, 0, SidePanel.RowStyles.Count - 1);
            }

            CurrentPlace.AutoSize = false;
            CurrentPlace.AutoEllipsis = true;
            CurrentPlace.Height = 18;
            CurrentPlace.Dock = DockStyle.Fill;

            LabelPlaceID.Text = "Place ID";
            LabelJobID.Text = "Job ID (optional)";
            LabelUserID.Text = "Follow a user";
            JoinServer.Text = "Join Server";
            JoinServer.Font = new Font("Segoe UI Semibold", 9f);
            JoinServer.Tag = "UseControlFont";
            ServerList.Text = "Servers && Games";
            SetAlias.Text = "Set Alias";
            SetDescription.Text = "Save Description";
            BrowserButton.Text = "Account Utilities";
            LaunchNexus.Text = "Account Control";
            Follow.Width = 72;
            SetAlias.Width = 72;
            Follow.Height = SetAlias.Height = 25;
            DescriptionBox.Height = 64;
            DescriptionBox.Dock = DockStyle.Fill;
            DescriptionBox.Margin = new Padding(3);

            Row(Header("Launch"));
            Row(CurrentPlace);
            Row(Pair(LabelPlaceID, LabelJobID));
            Row(Pair(Line(PlaceID, HistoryIcon), Line(JobID, ShuffleIcon, SaveToAccount)));
            Row(Pair(JoinServer, ServerList));
            Row(LabelUserID);
            Row(Line(UserID, Follow));

            SelectedHeader = Header("Account");
            Row(SelectedHeader);
            Row(Line(Alias, SetAlias));
            Row(DescriptionBox);
            Row(Pair(SetDescription, OpenBrowser));
            Row(Pair(BrowserButton, LaunchNexus));

            LabelUserID.Margin = new Padding(3, 6, 3, 0);
            LabelPlaceID.Dock = LabelJobID.Dock = DockStyle.Fill;

            SidePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // an empty last row takes whatever space is left
            SidePanel.RowCount = SidePanel.RowStyles.Count;
        }

        // ------------------------------------------------------------------ menu

        private static ToolStripMenuItem Item(string Text, EventHandler Click, Keys Shortcut = Keys.None, string Display = null, string Keywords = null) =>
            new ToolStripMenuItem(Text, null, Click) { ShortcutKeys = Shortcut, ShortcutKeyDisplayString = Display, Tag = Keywords };

        private static ToolStripMenuItem Sub(string Text, params ToolStripItem[] Items)
        {
            var M = new ToolStripMenuItem(Text);
            M.DropDownItems.AddRange(Items);
            return M;
        }

        private static ToolStripSeparator Sep() => new ToolStripSeparator();

        private void BuildMenu()
        {
            bool Dev = Developer.Get<bool>("DevMode");

            var AccountsMenu = Sub("&Accounts",
                Item("&Add Account...", (s, e) => Add_Click(Add, e), Keys.Control | Keys.N, Keywords: "login new sign in"),
                Sub("&Import",
                    Item("Username:Password List...", bulkUserPassToolStripMenuItem_Click, Keywords: "bulk combo"),
                    Item("By Cookie...", byCookieToolStripMenuItem_Click, Keywords: "token roblosecurity"),
                    Item("Custom URL / JS Login...", customURLJSToolStripMenuItem_Click)),
                Item("&Remove Selected...", Remove_Click, Display: "Del", Keywords: "delete"),
                Sep(),
                Item("Edit Alias", (s, e) => { Alias.Focus(); Alias.SelectAll(); }, Keywords: "rename nickname"),
                Item("Edit Description", (s, e) => { DescriptionBox.Focus(); DescriptionBox.SelectAll(); }, Keywords: "note"),
                Item("Select All", (s, e) => { AccountsView.SelectAll(); AccountsView.Focus(); }, Keys.Control | Keys.Shift | Keys.A),
                Sub("&Copy",
                    Item("Username", (s, e) => copyUsernameToolStripMenuItem_Click(copyUsernameToolStripMenuItem, e)),
                    Item("Password", (s, e) => copyPasswordToolStripMenuItem_Click(copyPasswordToolStripMenuItem, e)),
                    Item("Username:Password", (s, e) => copyUserPassComboToolStripMenuItem_Click(copyUserPassComboToolStripMenuItem, e), Keywords: "combo"),
                    Item("Profile Link", (s, e) => copyProfileToolStripMenuItem_Click(copyProfileToolStripMenuItem, e)),
                    Item("User ID", (s, e) => copyUserIdToolStripMenuItem_Click(copyUserIdToolStripMenuItem, e)),
                    Item("Group", (s, e) => copyGroupToolStripMenuItem_Click(copyGroupToolStripMenuItem, e))),
                Sub("&Group",
                    Item("Move Selected to Group...", (s, e) => moveToToolStripMenuItem_Click(moveToToolStripMenuItem, e), Keys.Control | Keys.M),
                    Item("Sort Alphabetically", (s, e) => sortAlphabeticallyToolStripMenuItem_Click(sortAlphabeticallyToolStripMenuItem, e)),
                    Item("How Groups Work", groupsToolStripMenuItem_Click)),
                Item("Quick Log In...", (s, e) => quickLogInToolStripMenuItem_Click(quickLogInToolStripMenuItem, e), Keywords: "code"),
                Item("Dump Details", (s, e) => ShowDetailsToolStripMenuItem_Click(ShowDetailsToolStripMenuItem, e)));

            if (Dev)
                AccountsMenu.DropDownItems.Add(Sub("&Developer",
                    Item("View Fields", (s, e) => viewFieldsToolStripMenuItem_Click(viewFieldsToolStripMenuItem, e)),
                    Item("Get Authentication Ticket", (s, e) => getAuthenticationTicketToolStripMenuItem_Click(getAuthenticationTicketToolStripMenuItem, e)),
                    Item("Copy Security Token", (s, e) => copySecurityTokenToolStripMenuItem_Click(copySecurityTokenToolStripMenuItem, e)),
                    Item("Copy rbx-player Link", (s, e) => copyRbxplayerLinkToolStripMenuItem_Click(copyRbxplayerLinkToolStripMenuItem, e)),
                    Item("Copy App Link", (s, e) => copyAppLinkToolStripMenuItem_Click(copyAppLinkToolStripMenuItem, e))));

            var LaunchMenu = Sub("&Launch",
                Item("&Join Server", JoinServer_Click, Keys.Control | Keys.J, Keywords: "play launch start game"),
                Item("Stop Launching", (s, e) => { CancelLaunching(); LaunchProgress = null; }, Keywords: "cancel bulk abort"),
                Item("&Follow User", (s, e) => { if (string.IsNullOrWhiteSpace(UserID.Text)) UserID.Focus(); else Follow_Click(Follow, e); }, Keys.Control | Keys.Shift | Keys.F, Keywords: "join friend"),
                Item("Edit Place ID", (s, e) => { PlaceID.Focus(); PlaceID.SelectAll(); }, Keys.Control | Keys.L, Keywords: "game"),
                Item("Recent Games", (s, e) => RGForm.ShowForm(), Keywords: "history"),
                Item("Shuffle Job ID (random server)", ShuffleIcon_Click, Keywords: "random"),
                Item("Save Place && Job to Account", SaveToAccount_Click),
                Sep(),
                Item("&Servers && Games...", ServerList_Click, Keys.Control | Keys.G, Keywords: "server list favorites"),
                Item("Account &Control...", LaunchNexus_Click, Keywords: "nexus"),
                Sep(),
                Item("Open &Browser", OpenBrowser_Click, Keys.Control | Keys.B),
                Sub("Browser",
                    Item("Open Custom URL...", customURLToolStripMenuItem_Click),
                    Item("Open URL and Run JS...", URLJSToolStripMenuItem_Click),
                    Item("Join Roblox Group...", joinGroupToolStripMenuItem_Click)));

            if (Dev) LaunchMenu.DropDownItems.Add(Item("Launch Arguments...", ArgumentsB_Click));

            ProxyBarMenu = new ToolStripMenuItem("&Proxy"); // filled by SetupProxies

            ColumnsItem = new ToolStripMenuItem("Columns");
            ColumnsItem.DropDownItems.Add(new ToolStripMenuItem("-")); // so it opens; rebuilt on opening
            ColumnsItem.DropDownOpening += (s, e) => FillColumnsMenu();

            ShowGroupsItem = Item("Show Groups", (s, e) => toggleToolStripMenuItem_Click(toggleToolStripMenuItem, e));
            HideUsernamesItem = Item("Hide Usernames", (s, e) => HideUsernamesCheckbox.Checked = !HideUsernamesCheckbox.Checked, Keywords: "streamer privacy");
            CompactRowsItem = Item("Compact Rows", (s, e) => SetCompactRows(!CompactRowsItem.Checked), Keywords: "density");
            SidePanelItem = Item("Side Panel", (s, e) => SetSidePanel(MainSplit.Panel2Collapsed), Keys.F9);

            var ViewMenu = Sub("&View",
                Item("Search", (s, e) => { SearchBox.Focus(); SearchBox.SelectAll(); }, Keys.Control | Keys.F, Keywords: "find filter"),
                Item("Clear Search && Group Filter", (s, e) => ClearFilter()),
                Sep(),
                ColumnsItem, ShowGroupsItem, HideUsernamesItem, CompactRowsItem, SidePanelItem,
                Sep(),
                Sub("Text Colors",
                    Item("Account List...", (s, e) => PickTextColor("account list", () => ThemeEditor.AccountForeground, C => ThemeEditor.AccountForeground = C), Keywords: "colour color font"),
                    Item("Group Headers...", (s, e) => PickTextColor("group headers", () => GroupHeaderColor, C => ThemeEditor.GroupForeground = C), Keywords: "colour color font blue"),
                    Item("Labels...", (s, e) => PickTextColor("labels", () => ThemeEditor.LabelForeground, C => ThemeEditor.LabelForeground = C), Keywords: "colour color font"),
                    Item("Buttons...", (s, e) => PickTextColor("buttons", () => ThemeEditor.ButtonsForeground, C => ThemeEditor.ButtonsForeground = C), Keywords: "colour color font"),
                    Item("Text Boxes...", (s, e) => PickTextColor("text boxes", () => ThemeEditor.TextBoxesForeground, C => ThemeEditor.TextBoxesForeground = C), Keywords: "colour color font"),
                    Item("Menus && Windows...", (s, e) => PickTextColor("menus and windows", () => ThemeEditor.FormsForeground, C => ThemeEditor.FormsForeground = C), Keywords: "colour color font"),
                    Sep(),
                    Item("Group Headers Like Account List", (s, e) => SetTextColor(() => ThemeEditor.GroupForeground = Color.Empty), Keywords: "colour color reset default")),
                Item("Edit Theme...", EditTheme_Click, Keywords: "colors dark light background"),
                Item("Reset Layout", (s, e) => ResetLayout(), Keywords: "default window columns"));

            ViewMenu.DropDownOpening += (s, e) =>
            {
                ShowGroupsItem.Checked = AccountsView.ShowGroups;
                HideUsernamesItem.Checked = HideUsernamesCheckbox.Checked;
                SidePanelItem.Checked = !MainSplit.Panel2Collapsed;
            };

            var ToolsMenu = Sub("&Tools",
                Item("Account &Utilities...", BrowserButton_Click, Keywords: "password email pin"),
                Item("Account &Control...", LaunchNexus_Click, Keywords: "nexus"),
                Item("Open Data Folder", (s, e) => Process.Start("explorer.exe", Environment.CurrentDirectory)),
                Sep(),
                Item("&Settings...", ConfigButton_Click, Keys.Control | Keys.Oemcomma, "Ctrl+,", Keywords: "options preferences config"));

            var HelpMenu = Sub("&Help",
                Item("Command Palette", (s, e) => OpenPalette(), Keys.Control | Keys.K, Keywords: "find command search actions"),
                Item("Keyboard Shortcuts", (s, e) => ShowShortcuts()),
                Item("Search Tips", (s, e) => ShowSearchTips()),
                Item("How Groups Work", groupsToolStripMenuItem_Click),
                Sep(),
                Item("About", infoToolStripMenuItem1_Click, Keywords: "info license credits"));

            MainMenu = new MenuStrip { Padding = new Padding(6, 2, 0, 2) };
            MainMenu.Items.AddRange(new ToolStripItem[] { AccountsMenu, LaunchMenu, ProxyBarMenu, ViewMenu, ToolsMenu, HelpMenu });
        }

        private void FillColumnsMenu()
        {
            ColumnsItem.DropDownItems.Clear();

            foreach (OLVColumn Column in AccountsView.AllColumns.Where(C => C != Group && C != Username))
            {
                OLVColumn Target = Column;
                var Toggle = new ToolStripMenuItem(Column.Text) { Checked = Column.IsVisible };

                Toggle.Click += (s, e) =>
                {
                    Target.IsVisible = !Target.IsVisible;
                    AccountsView.RebuildColumns();
                };

                ColumnsItem.DropDownItems.Add(Toggle);
            }
        }

        /// <summary>The proxy commands, for the menu bar and the account right-click menu alike.</summary>
        private void FillProxyMenu(ToolStripMenuItem Menu, bool MenuBar)
        {
            Menu.DropDownItems.Add(Item("Set Proxy for Selected...", SetProxy_Click, MenuBar ? Keys.Control | Keys.P : Keys.None, Keywords: "assign"));
            Menu.DropDownItems.Add(Item("Test Proxy", TestProxy_Click, MenuBar ? Keys.Control | Keys.T : Keys.None, Keywords: "check ip udp"));
            Menu.DropDownItems.Add(Item("Clear Proxy", ClearProxy_Click, Keywords: "remove"));
            Menu.DropDownItems.Add(Item("Assign Proxies to Groups...", AssignGroupProxies_Click, MenuBar ? Keys.Control | Keys.Shift | Keys.P : Keys.None, Keywords: "group bulk"));

            if (MenuBar)
            {
                Menu.DropDownItems.Add(Item("Show Accounts Without a Proxy", (s, e) => { SearchBox.Text = "proxy:none"; AccountsView.Focus(); }, Keywords: "filter"));
                Menu.DropDownItems.Add(Sep());

                var Pool = new ToolStripMenuItem("Use proxies.txt for Accounts Without One");
                Pool.Click += (s, e) =>
                {
                    General.Set("UseProxies", General.Get<bool>("UseProxies") ? "false" : "true");
                    IniSettings.Save("RAMSettings.ini");
                    ProxiedClients.Prune();
                    RefreshView();
                };
                Menu.DropDownOpening += (s, e) => Pool.Checked = General.Get<bool>("UseProxies");
                Menu.DropDownItems.Add(Pool);
                Menu.DropDownItems.Add(Item("Edit proxies.txt", (s, e) => EditProxiesFile()));
            }

            Menu.DropDownItems.Add(Sep());
            Menu.DropDownItems.Add(Item("Default Proxy (all other traffic)...", DefaultProxy_Click));
            Menu.DropDownItems.Add(Sep());

            var GameClientItem = new ToolStripMenuItem("Route Roblox Game Client Through Proxy") { Tag = "windivert udp game" };
            GameClientItem.Click += (s, e) =>
            {
                General.Set(GameClientSetting, GameProxy.Enabled() ? "false" : "true");
                IniSettings.Save("RAMSettings.ini");
            };
            Menu.DropDownOpening += (s, e) => GameClientItem.Checked = GameProxy.Enabled();
            Menu.DropDownItems.Add(GameClientItem);
            Menu.DropDownItems.Add(Item("Install WinDivert Driver...", InstallWinDivert_Click));

            if (!Program.Elevated) Menu.DropDownItems.Add(Item("Restart as Administrator", RestartElevated_Click, Keywords: "admin elevated"));
        }

        private void EditProxiesFile()
        {
            if (!File.Exists(ProxiesPath))
                File.WriteAllText(ProxiesPath, "# One proxy per line, e.g.\r\n# socks5://user:pass@1.2.3.4:1080\r\n# 1.2.3.4:1080:user:pass\r\n");

            Process.Start("notepad.exe", $"\"{ProxiesPath}\"");
        }

        // ------------------------------------------------------------------ commands

        private void AssignGroupProxies_Click(object sender, EventArgs e)
        {
            var PreChecked = AccountsView.SelectedObjects.Cast<Account>().Select(A => A.Group).Distinct().ToList();

            using var Dialog = new GroupProxyForm(AccountsList.ToList(), PreChecked, ProxiesPath) { Icon = Icon };

            if (Dialog.ShowDialog(this) != DialogResult.OK || Dialog.Plan.Count == 0) return;

            foreach (var (Acc, Entry) in Dialog.Plan)
                Acc.Fields[AccountBrowser.ProxyFieldName] = Entry.CanonicalUrl;

            SaveAccounts();
            ProxiedClients.Prune();
            RefreshView();

            Program.Logger.Info($"Assigned proxies by group to {Dialog.Plan.Count} account(s): {string.Join(", ", Dialog.Plan.Select(P => P.Entry).Distinct())}");
        }

        private List<PaletteCommand> PaletteCommands() => MenuCommands.From(MainMenu.Items);

        /// <summary>For a typed query, one "Go to" command per account, so the palette also finds accounts.</summary>
        private IEnumerable<PaletteCommand> AccountCommands(string Query)
        {
            bool Hide = HideUsernamesCheckbox.Checked;

            foreach (Account A in AccountsList.ToList())
            {
                string Name = Hide ? (string.IsNullOrEmpty(A.Alias) ? null : A.Alias) : (string.IsNullOrEmpty(A.Alias) ? A.Username : $"{A.Username} ({A.Alias})");

                if (Name == null) continue;

                Account Target = A;
                yield return new PaletteCommand($"Go to {Name}", "Account", () => GoTo(Target)) { Keywords = $"{(Hide ? "" : A.Username)} {A.Alias} {A.Group}" };
            }
        }

        private void OpenPalette()
        {
            if (PasswordPanel.Visible) return;

            CommandPalette.Open(this, PaletteCommands(), AccountCommands);
        }

        private void GoTo(Account A)
        {
            if (AccountsView.ModelFilter != null && !AccountFilter.Matches(A, SearchBox.Text, (GroupFilter.SelectedItem as GroupChoice)?.Key))
                ClearFilter();

            AccountsView.SelectedObject = A;
            AccountsView.EnsureModelVisible(A);
            AccountsView.Focus();
        }

        private void ShowShortcuts()
        {
            var Lines = PaletteCommands().Where(C => !string.IsNullOrEmpty(C.Shortcut)).Select(C => $"{C.Shortcut}\t{C.Name}");

            MessageBox.Show(string.Join("\n", Lines) + "\n\nIn the account list: Enter joins the server, Delete removes, F2 renames (alias), Ctrl+A selects all." +
                "\nIn the search box: Esc clears, Enter or Down moves to the list.", "Keyboard Shortcuts", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void ShowSearchTips() =>
            MessageBox.Show("Type any part of a username, alias, description or group; every word must match.\n\n" +
                "group:farm  \taccounts whose group contains \"farm\"\n" +
                "proxy:none  \taccounts without their own proxy\n" +
                "proxy:any   \taccounts with their own proxy\n" +
                "proxy:1.2.3 \taccounts whose proxy address contains 1.2.3\n\n" +
                "The dropdown next to the search box shows a single group.", "Search Tips", MessageBoxButtons.OK, MessageBoxIcon.Information);

        // ------------------------------------------------------------------ search, selection, status

        private void ApplyFilter()
        {
            string Query = SearchBox.Text;
            string Group = (GroupFilter.SelectedItem as GroupChoice)?.Key;

            bool Filtering = !string.IsNullOrWhiteSpace(Query) || Group != null;

            AccountsView.ModelFilter = Filtering ? new ModelFilter(O => O is Account A && AccountFilter.Matches(A, Query, Group)) : null;
            AccountsView.EmptyListMsg = Filtering ? "No accounts match the search or group filter.  (Esc in the search box clears it.)"
                : "No accounts yet.  Use Add Account (Ctrl+N), or Accounts > Import.";

            UpdateStatus();
        }

        private void ClearFilter()
        {
            SearchBox.Text = "";
            if (GroupFilter.Items.Count > 0) GroupFilter.SelectedIndex = 0;
        }

        private void RefreshGroupChoices()
        {
            string Selected = (GroupFilter.SelectedItem as GroupChoice)?.Key;
            var Choices = new List<GroupChoice> { new GroupChoice { Key = null, Text = "All groups" } };

            Choices.AddRange((AccountsList ?? new List<Account>()).ToList()
                .GroupBy(A => A.Group ?? "Default", StringComparer.OrdinalIgnoreCase)
                .OrderBy(G => G.Key, StringComparer.OrdinalIgnoreCase)
                .Select(G => new GroupChoice { Key = G.Key, Text = $"{GroupProxyForm.Title(G.Key)} ({G.Count()})" }));

            GroupFilter.BeginUpdate();
            GroupFilter.Items.Clear();
            GroupFilter.Items.AddRange(Choices.Cast<object>().ToArray());
            GroupFilter.SelectedIndex = Math.Max(0, Choices.FindIndex(C => C.Key != null && string.Equals(C.Key, Selected, StringComparison.OrdinalIgnoreCase)));
            GroupFilter.EndUpdate();
        }

        private void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                if (SearchBox.TextLength > 0) SearchBox.Clear(); else AccountsView.Focus();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Down)
            {
                if (AccountsView.SelectedObjects.Count == 0 && AccountsView.GetItemCount() > 0)
                    AccountsView.SelectedObject = AccountsView.GetModelObject(0);

                AccountsView.Focus();
                e.SuppressKeyPress = true;
            }
        }

        private void AccountsView_ShellKeyDown(object sender, KeyEventArgs e)
        {
            if (AccountsView.IsCellEditing) return;

            if (e.KeyCode == Keys.Delete && e.Modifiers == Keys.None) { Remove_Click(Remove, e); e.Handled = true; }
            else if (e.KeyCode == Keys.Enter && e.Modifiers == Keys.None && AccountsView.SelectedObjects.Count > 0) { JoinServer_Click(JoinServer, e); e.SuppressKeyPress = true; }
        }

        private string DisplayName(Account A) => HideUsernamesCheckbox.Checked ? (string.IsNullOrEmpty(A.Alias) ? "(hidden)" : A.Alias) : A.Username;

        private void UpdateSelectionState()
        {
            int Count = AccountsView.SelectedObjects.Count;

            SelectedHeader.Text = Count == 0 ? "Account (none selected)" : Count == 1 && SelectedAccount != null ? $"Account: {DisplayName(SelectedAccount)}" : $"{Count} accounts selected";

            if (Count == 0) { Alias.Text = ""; DescriptionBox.Text = ""; } // not the last account's

            foreach (Control C in new Control[] { JoinServer, Follow, SetAlias, SetDescription, SaveToAccount })
                C.Enabled = Count > 0;

            UpdateStatus();
        }

        private void UpdateStatus()
        {
            if (StatusCounts == null || AccountsList == null) return;

            int Total = AccountsList.Count, Shown = AccountsView.GetItemCount(), Selected = AccountsView.SelectedObjects.Count;

            string Counts = $"{Total} account{(Total == 1 ? "" : "s")}" + (Shown != Total ? $"  ·  {Shown} shown" : "") + (Selected > 0 ? $"  ·  {Selected} selected" : "");
            if (LaunchProgress is string Launching) Counts = $"{Launching}  ·  {Counts}";
            string Proxy = ProxiedClients.DefaultProxy != null && ProxyEntry.TryParse(ProxiedClients.DefaultProxy, out ProxyEntry D) ? $"Default proxy: {D.HostPort}"
                : General.Get<bool>("UseProxies") ? "Accounts without a proxy: pick from proxies.txt" : "Accounts without a proxy: direct";
            string Game = !GameProxy.Enabled() ? "Game client routing: off"
                : Program.Elevated ? "Game client routing: on" : "Game client routing: needs administrator (click)";

            if (StatusCounts.Text != Counts) StatusCounts.Text = Counts;
            if (StatusProxy.Text != Proxy) StatusProxy.Text = Proxy;
            if (StatusGame.Text != Game) StatusGame.Text = Game;
        }

        // ------------------------------------------------------------------ view options and saved layout

        private void SetCompactRows(bool Compact)
        {
            CompactRowsItem.Checked = Compact;
            AccountsView.RowHeight = AccountsView.Font.Height + (Compact ? Px(2) : Px(10)); // explicit both ways: -1 would not shrink existing rows
            General.Set(CompactSetting, Compact ? "true" : "false");

            RebuildGroups(); // changing the row height can drop the list's groups
        }

        private void RebuildGroups()
        {
            if (AccountsView.ShowGroups && !AccountsView.IsDisposed) AccountsView.BuildGroups();
        }

        private void SetSidePanel(bool Show)
        {
            MainSplit.Panel2Collapsed = !Show;
            General.Set(SidePanelSetting, Show ? "true" : "false");
        }

        private void SetSideWidth(int Width)
        {
            try
            {
                MainSplit.Panel1MinSize = Px(300);
                MainSplit.Panel2MinSize = Px(260);
                MainSplit.SplitterDistance = Math.Max(MainSplit.Panel1MinSize, MainSplit.Width - MainSplit.SplitterWidth - Math.Max(Width, MainSplit.Panel2MinSize));
            }
            catch (InvalidOperationException) { } // window narrower than both minimums together; keep the current split
        }

        /// <summary>End of AccountManager_Load: theme the new parts, restore the saved layout, start the status bar.</summary>
        private void ShellLoad()
        {
            MinimumSize = new Size(Px(780), Px(460));

            if (General.Exists(PlacementSetting) && WindowPlacement.TryParse(General.Get(PlacementSetting), out WindowPlacement Saved))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = Saved.FitTo(Screen.AllScreens.Select(S => S.WorkingArea).ToList(), MinimumSize);
                if (Saved.Maximized) WindowState = FormWindowState.Maximized;
            }
            else
                CenterToScreen();

            PerformLayout();
            SetSideWidth(General.Exists(SideWidthSetting) ? General.Get<int>(SideWidthSetting) : Px(310));

            RestoreColumns();

            if (General.Exists(ShowGroupsSetting) && General.Get<bool>(ShowGroupsSetting) != AccountsView.ShowGroups)
                AccountsView.ShowGroups = !AccountsView.ShowGroups;

            if (AccountsView.HeaderStyle != ColumnHeaderStyle.None)
                AccountsView.HeaderStyle = AccountsView.ShowGroups ? ColumnHeaderStyle.Nonclickable : ColumnHeaderStyle.Clickable;

            SetCompactRows(General.Exists(CompactSetting) && General.Get<bool>(CompactSetting));
            SetSidePanel(!General.Exists(SidePanelSetting) || General.Get<bool>(SidePanelSetting));

            RefreshGroupChoices();
            ApplyFilter();
            UpdateSelectionState();

            FormClosed += (s, e) => SaveLayout();

            StatusTimer = new Timer { Interval = 1000, Enabled = true };
            StatusTimer.Tick += (s, e) => UpdateStatus();
        }

        /// <summary>Saved column visibility and widths. Username stays visible (Hide Usernames controls its width).</summary>
        private void RestoreColumns()
        {
            var Columns = AccountsView.AllColumns;

            if (!ColumnLayout.TryParse(General.Exists(ColumnsSetting) ? General.Get(ColumnsSetting) : null, Columns.Count, out var Saved)) return;

            for (int i = 0; i < Columns.Count; i++)
            {
                OLVColumn C = Columns[i];

                if (C == Group) continue;
                if (C == Username) { if (Saved[i].Width > 0 && !HideUsernamesCheckbox.Checked) C.Width = Saved[i].Width; continue; }

                C.IsVisible = Saved[i].Visible;
                if (Saved[i].Width > 0) C.Width = Saved[i].Width;
            }

            AccountsView.RebuildColumns();
        }

        private void SaveLayout()
        {
            Rectangle Normal = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;

            General.Set(PlacementSetting, new WindowPlacement(Normal, WindowState == FormWindowState.Maximized).ToString());
            if (!MainSplit.Panel2Collapsed) General.Set(SideWidthSetting, MainSplit.Panel2.Width.ToString());
            General.Set(ColumnsSetting, ColumnLayout.ToText(AccountsView.AllColumns.Select(C => (C.IsVisible, C.Width))));
            General.Set(ShowGroupsSetting, AccountsView.ShowGroups ? "true" : "false");
            IniSettings.Save("RAMSettings.ini");
        }

        private static Color GroupHeaderColor => ThemeEditor.GroupForeground.IsEmpty ? ThemeEditor.AccountForeground : ThemeEditor.GroupForeground;

        /// <summary>Lets the user pick one text colour, then applies it everywhere and saves the theme.</summary>
        private void PickTextColor(string What, Func<Color> Current, Action<Color> Set)
        {
            using (var Dialog = new ColorDialog { Color = Current(), FullOpen = true, AnyColor = true })
            {
                if (Dialog.ShowDialog(this) != DialogResult.OK) return;

                SetTextColor(() => Set(Dialog.Color));
                Program.Logger.Info($"Text colour of {What} set to {ThemeEditor.ToHexString(Dialog.Color)}");
            }
        }

        private void SetTextColor(Action Change)
        {
            Change();
            ThemeEditor.SaveTheme();
            ApplyTheme();
            AccountsView.Invalidate();
        }

        private void ResetLayout()
        {
            if (MessageBox.Show("Reset the window size, side panel, columns and row height to their defaults?", "Reset Layout", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            foreach (string Setting in new[] { PlacementSetting, SideWidthSetting, ColumnsSetting, CompactSetting, SidePanelSetting })
                General.RemoveProperty(Setting);

            WindowState = FormWindowState.Normal;
            Size = new Size(Px(1016), Px(640));
            CenterToScreen();

            AccountAlias.IsVisible = Description.IsVisible = ProxyCol.IsVisible = true;
            LastUsedColumn.IsVisible = false;
            AccountsView.RebuildColumns();
            AccountAlias.Width = Px(120);
            ProxyCol.Width = Px(170);
            if (!HideUsernamesCheckbox.Checked) Username.Width = Px(130);

            SetCompactRows(false);
            SetSidePanel(true);
            SetSideWidth(Px(310));
            IniSettings.Save("RAMSettings.ini");
        }

        /// <summary>Colours for the parts the designer did not have (menus, status bar, filters).</summary>
        /// <summary>
        /// Puts a window next to this one, fully on this window's screen. Windows used to open at this window's right
        /// or bottom edge, which is off the screen once this window is large or maximized.
        /// </summary>
        private void PlaceBeside(Form Child, bool Below)
        {
            if (Child.WindowState != FormWindowState.Normal) Child.WindowState = FormWindowState.Normal;

            Rectangle Main = WindowState == FormWindowState.Minimized ? RestoreBounds : Bounds;

            Child.StartPosition = FormStartPosition.Manual;
            Child.Location = WindowPlacement.Beside(Main, Child.Size, Screen.AllScreens.Select(S => S.WorkingArea).ToList(), Below);
        }

        private void ApplyShellTheme()
        {
            if (MainMenu == null) return;

            var Renderer = new ThemedMenuRenderer();

            ToolStripManager.Renderer = Renderer; // right-click menus and dropdowns
            foreach (ToolStrip Strip in new ToolStrip[] { MainMenu, MainStatus, AccountsStrip, AddAccountsStrip, OpenBrowserStrip })
            {
                Strip.Renderer = Renderer;
                Strip.BackColor = ThemeEditor.FormsBackground;
                Strip.ForeColor = ThemeEditor.FormsForeground;
            }

            MainSplit.BackColor = ThemedMenuRenderer.Blend(ThemeEditor.FormsBackground, ThemeEditor.FormsForeground, 0.08f);
            MainSplit.Panel1.BackColor = MainSplit.Panel2.BackColor = ThemeEditor.FormsBackground;

            GroupFilter.BackColor = ThemeEditor.TextBoxesBackground;
            GroupFilter.ForeColor = ThemeEditor.TextBoxesForeground;
            GroupFilter.FlatStyle = ThemeEditor.ButtonStyle == FlatStyle.Standard ? FlatStyle.Standard : FlatStyle.Flat;
            StatusGame.IsLink = false;

            if (AccountsView.EmptyListMsgOverlay is TextOverlay Empty) // a quiet line of text instead of a beige balloon
            {
                Empty.BackColor = ThemeEditor.AccountBackground;
                Empty.BorderWidth = 0;
                Empty.TextColor = ThemedMenuRenderer.Blend(ThemeEditor.AccountForeground, ThemeEditor.AccountBackground, 0.4f);
                Empty.Font = new Font("Segoe UI", 10f * (Program.ScaleFonts ? Program.Scale : 1f));
            }
        }
    }
}
