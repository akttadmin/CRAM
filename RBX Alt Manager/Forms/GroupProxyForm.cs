using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    /// <summary>
    /// Assign proxies to whole groups at once: tick groups, paste proxies (or load proxies.txt), pick how they are
    /// shared, and see how many accounts will change before anything does. The plan comes from GroupProxies.Plan.
    /// </summary>
    internal sealed class GroupProxyForm : Form
    {
        private readonly IReadOnlyList<Account> Accounts;
        private readonly CheckedListBox Groups;
        private readonly TextBox Proxies;
        private readonly RadioButton EachAccount, OnePerGroup;
        private readonly CheckBox OnlyWithout;
        private readonly Label Preview;
        private readonly Button Assign;

        /// <summary>What to assign, once the dialog returns OK.</summary>
        public List<(Account Account, ProxyEntry Entry)> Plan { get; private set; } = new List<(Account, ProxyEntry)>();

        private sealed class GroupItem
        {
            public string Key;
            public string Text;
            public override string ToString() => Text;
        }

        public GroupProxyForm(IReadOnlyList<Account> Accounts, IEnumerable<string> PreChecked, string ProxiesFile)
        {
            this.Accounts = Accounts;

            float S = Program.Scale;

            Text = "Assign Proxies to Groups";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            Font = new Font("Segoe UI", 9f * (Program.ScaleFonts ? S : 1f));
            Size = new Size((int)(720 * S), (int)(480 * S));
            MinimumSize = new Size((int)(560 * S), (int)(380 * S));
            Padding = new Padding((int)(10 * S));

            var Layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5 };
            Layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            Layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            Layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            Groups = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false };

            var Checked = new HashSet<string>(PreChecked ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

            foreach (var G in Accounts.GroupBy(A => A.Group ?? "Default", StringComparer.OrdinalIgnoreCase).OrderBy(G => G.Key, StringComparer.OrdinalIgnoreCase))
            {
                int With = G.Count(A => !string.IsNullOrWhiteSpace(A.GetField(AccountBrowser.ProxyFieldName)));
                var Item = new GroupItem { Key = G.Key, Text = $"{Title(G.Key)}   ({G.Count()} accounts, {With} with a proxy)" };

                Groups.Items.Add(Item, Checked.Contains(G.Key));
            }

            Proxies = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true, WordWrap = false, Font = new Font("Consolas", Font.Size) };

            var LoadFile = new Button { Text = "Load proxies.txt", AutoSize = true, Enabled = File.Exists(ProxiesFile) };
            LoadFile.Click += (s, e) => { try { Proxies.Text = File.ReadAllText(ProxiesFile).Replace("\r\n", "\n").Replace("\n", Environment.NewLine); } catch (IOException) { } };

            var ProxyHeader = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
            ProxyHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ProxyHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            ProxyHeader.Controls.Add(new Label { Text = "Proxies, one per line (socks5://user:pass@host:port or host:port:user:pass)", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            ProxyHeader.Controls.Add(LoadFile, 1, 0);

            EachAccount = new RadioButton { Text = "A different proxy for each account (cycles when there are fewer proxies than accounts)", AutoSize = true, Checked = true };
            OnePerGroup = new RadioButton { Text = "One proxy per group (every account in a group shares it)", AutoSize = true };
            OnlyWithout = new CheckBox { Text = "Skip accounts that already have a proxy", AutoSize = true, Checked = true };

            var Options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, (int)(6 * S), 0, 0) };
            Options.Controls.AddRange(new Control[] { EachAccount, OnePerGroup, OnlyWithout });

            Preview = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, (int)(8 * S), 3, (int)(4 * S)) };

            Assign = new Button { Text = "Assign", AutoSize = true, DialogResult = DialogResult.OK };
            var Cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            var Buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
            Buttons.Controls.AddRange(new Control[] { Cancel, Assign });

            Layout.Controls.Add(new Label { Text = "Groups", AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Bottom }, 0, 0);
            Layout.Controls.Add(ProxyHeader, 1, 0);
            Layout.Controls.Add(Groups, 0, 1);
            Layout.Controls.Add(Proxies, 1, 1);
            Layout.Controls.Add(Options, 0, 2);
            Layout.SetColumnSpan(Options, 2);
            Layout.Controls.Add(Preview, 0, 3);
            Layout.SetColumnSpan(Preview, 2);
            Layout.Controls.Add(Buttons, 0, 4);
            Layout.SetColumnSpan(Buttons, 2);
            Controls.Add(Layout);

            AcceptButton = Assign;
            CancelButton = Cancel;

            Groups.ItemCheck += (s, e) => BeginInvoke(new Action(Recalculate)); // the check state changes after this event
            Proxies.TextChanged += (s, e) => Recalculate();
            EachAccount.CheckedChanged += (s, e) => Recalculate();
            OnlyWithout.CheckedChanged += (s, e) => Recalculate();

            Controls.ApplyTheme();
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;
            foreach (Control C in new Control[] { Groups, Options, EachAccount, OnePerGroup, OnlyWithout, ProxyHeader })
            {
                C.BackColor = C is CheckedListBox ? ThemeEditor.TextBoxesBackground : ThemeEditor.FormsBackground;
                C.ForeColor = C is CheckedListBox ? ThemeEditor.TextBoxesForeground : ThemeEditor.FormsForeground;
            }

            Recalculate();
        }

        /// <summary>A group's name as the account list shows it (without its leading sort number).</summary>
        internal static string Title(string Group)
        {
            Match M = Regex.Match(Group ?? "", @"\d{1,3}\s?");
            return M.Success && M.Index == 0 && M.Length < Group.Length ? Group.Substring(M.Length) : Group;
        }

        private void Recalculate()
        {
            Plan = new List<(Account, ProxyEntry)>();
            Assign.Enabled = false;

            var Chosen = Groups.CheckedItems.Cast<GroupItem>().Select(G => G.Key).ToList();

            if (!ProxyList.TryParse(Proxies.Lines, out List<ProxyEntry> Entries, out string Error))
            {
                Preview.Text = $"Can't use this list: {Error}.";
                Preview.ForeColor = Color.IndianRed;
                return;
            }

            Preview.ForeColor = ThemeEditor.FormsForeground;

            if (Chosen.Count == 0) { Preview.Text = "Tick the groups to assign proxies to."; return; }
            if (Entries.Count == 0) { Preview.Text = "Paste the proxies to assign (or load proxies.txt)."; return; }

            Plan = GroupProxies.Plan(Accounts, Chosen, Entries, OnePerGroup.Checked ? GroupProxyMode.OnePerGroup : GroupProxyMode.EachAccount, OnlyWithout.Checked);

            int Used = Plan.Select(P => P.Entry.CanonicalUrl).Distinct().Count();
            int Replacing = Plan.Count(P => !string.IsNullOrWhiteSpace(P.Account.GetField(AccountBrowser.ProxyFieldName)));

            Preview.Text = Plan.Count == 0
                ? "No account would change (every account in these groups already has a proxy)."
                : $"{Plan.Count} account(s) in {Chosen.Count} group(s) will use {Used} of your {Entries.Count} proxies" +
                  (Replacing > 0 ? $"; {Replacing} of them already have one, which will be replaced." : ".") +
                  (OnePerGroup.Checked && Chosen.Count > Entries.Count ? "  Some groups will share a proxy (more groups than proxies)." : "") +
                  (EachAccount.Checked && Plan.Count > Entries.Count ? "  Some accounts will share a proxy (more accounts than proxies)." : "");

            Assign.Enabled = Plan.Count > 0;
        }
    }
}
