using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The account search box. Every word must match the username, alias, description or group (any case).
    /// "group:x" matches the group only; "proxy:none", "proxy:any" and "proxy:x" match the account's own proxy
    /// (x against its address, never its login).
    /// </summary>
    internal static class AccountFilter
    {
        public static bool Matches(Account A, string Query)
        {
            if (string.IsNullOrWhiteSpace(Query)) return true;

            foreach (string Word in Query.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                if (!WordMatches(A, Word)) return false;

            return true;
        }

        /// <summary>The search plus the group dropdown: null or empty Group means every group, otherwise exactly that group (any case).</summary>
        public static bool Matches(Account A, string Query, string Group) =>
            (string.IsNullOrEmpty(Group) || string.Equals(A.Group, Group, StringComparison.OrdinalIgnoreCase)) && Matches(A, Query);

        private static bool WordMatches(Account A, string Word)
        {
            if (Word.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
                return Has(A.Group, Word.Substring(6));

            if (Word.StartsWith("proxy:", StringComparison.OrdinalIgnoreCase))
            {
                string Value = Word.Substring(6);
                string Own = A.GetField(AccountBrowser.ProxyFieldName);
                bool HasOwn = !string.IsNullOrWhiteSpace(Own);

                if (Value.Equals("none", StringComparison.OrdinalIgnoreCase)) return !HasOwn;
                if (Value.Equals("any", StringComparison.OrdinalIgnoreCase)) return HasOwn;

                return HasOwn && ProxyEntry.TryParse(Own, out ProxyEntry E) && Has($"{E.SchemeName} {E.HostPort}", Value);
            }

            return Has(A.Username, Word) || Has(A.Alias, Word) || Has(A.Description, Word) || Has(A.Group, Word);
        }

        private static bool Has(string Text, string Part) => Text != null && Text.IndexOf(Part, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>The account list's Proxy column: where the account's traffic goes, without ever showing a login.</summary>
    internal static class ProxyColumn
    {
        public static string Describe(Account A, string DefaultProxy, bool UsePool)
        {
            string Own = A.GetField(AccountBrowser.ProxyFieldName);

            if (!string.IsNullOrWhiteSpace(Own))
                return ProxyEntry.TryParse(Own, out ProxyEntry E) ? $"{E.SchemeName} {E.HostPort}" : "invalid (blocked)";

            if (!string.IsNullOrWhiteSpace(DefaultProxy))
                return ProxyEntry.TryParse(DefaultProxy, out ProxyEntry D) ? $"default: {D.HostPort}" : "invalid default (blocked)";

            return UsePool ? "pool (picked on first use)" : "";
        }
    }

    internal enum GroupProxyMode
    {
        /// <summary>Every account gets the next proxy in the list (cycling), so accounts do not share an IP while proxies last.</summary>
        EachAccount,
        /// <summary>All accounts of a group share one proxy; each group gets the next one.</summary>
        OnePerGroup,
    }

    /// <summary>Assigning proxies to whole account groups at once.</summary>
    internal static class GroupProxies
    {
        public static List<(Account Account, ProxyEntry Entry)> Plan(IEnumerable<Account> Accounts, IEnumerable<string> Groups, IReadOnlyList<ProxyEntry> Entries, GroupProxyMode Mode, bool OnlyWithoutProxy)
        {
            var Result = new List<(Account, ProxyEntry)>();
            List<string> Chosen = Groups.ToList();

            if (Entries == null || Entries.Count == 0 || Chosen.Count == 0) return Result;

            int GroupIndex(string G) => Chosen.FindIndex(C => string.Equals(C, G, StringComparison.OrdinalIgnoreCase));

            int Next = 0;

            foreach (Account A in Accounts)
            {
                int G = GroupIndex(A.Group);

                if (G < 0) continue;
                if (OnlyWithoutProxy && !string.IsNullOrWhiteSpace(A.GetField(AccountBrowser.ProxyFieldName))) continue;

                Result.Add((A, Mode == GroupProxyMode.OnePerGroup ? Entries[G % Entries.Count] : Entries[Next++ % Entries.Count]));
            }

            return Result;
        }
    }

    /// <summary>One entry of the command palette.</summary>
    internal sealed class PaletteCommand
    {
        public PaletteCommand(string Name, string Category, Action Run)
        {
            this.Name = Name;
            this.Category = Category;
            this.Run = Run;
        }

        public string Name { get; }
        public string Category { get; }
        public Action Run { get; }

        /// <summary>Extra words it should be found by (e.g. "delete" for Remove).</summary>
        public string Keywords { get; set; } = "";

        /// <summary>Shown next to the name, e.g. "Ctrl+J".</summary>
        public string Shortcut { get; set; } = "";

        public Func<bool> IsEnabled { get; set; } = () => true;
    }

    /// <summary>
    /// Ranks commands for a typed query. Every word must match. A word scores 3 when it starts a word of the name or
    /// spells the name's initials, 2 when it appears inside the name, 1 when it matches the category or keywords.
    /// Ties keep the commands' own order.
    /// </summary>
    internal static class CommandSearch
    {
        public static IEnumerable<PaletteCommand> Rank(IReadOnlyList<PaletteCommand> Commands, string Query)
        {
            string[] Words = (Query ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            return Commands
                .Select((C, Index) => (C, Index, Score: C.IsEnabled() ? Score(C, Words) : -1))
                .Where(X => X.Score >= 0)
                .OrderByDescending(X => X.Score).ThenBy(X => X.Index)
                .Select(X => X.C)
                .ToList();
        }

        private static int Score(PaletteCommand C, string[] Words)
        {
            string[] NameWords = C.Name.Split(new[] { ' ', '.', '-', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
            string Initials = string.Concat(NameWords.Select(W => char.ToLowerInvariant(W[0])));
            int Total = 0;

            foreach (string Word in Words)
            {
                string W = Word.ToLowerInvariant();
                int S;

                if (NameWords.Any(N => N.StartsWith(W, StringComparison.OrdinalIgnoreCase)) || (W.Length > 1 && Initials.StartsWith(W))) S = 3;
                else if (C.Name.IndexOf(W, StringComparison.OrdinalIgnoreCase) >= 0) S = 2;
                else if (C.Category.IndexOf(W, StringComparison.OrdinalIgnoreCase) >= 0 || C.Keywords.IndexOf(W, StringComparison.OrdinalIgnoreCase) >= 0) S = 1;
                else return -1;

                Total += S;
            }

            return Total;
        }
    }

    /// <summary>
    /// The command palette's commands, read from the menu bar so the two never disagree: every clickable item, named
    /// "Submenu: Item" below the top level, with the top-level menu as its category and a string Tag as extra keywords.
    /// </summary>
    internal static class MenuCommands
    {
        public static List<PaletteCommand> From(ToolStripItemCollection TopLevel)
        {
            var Result = new List<PaletteCommand>();

            foreach (ToolStripMenuItem Top in TopLevel.OfType<ToolStripMenuItem>())
                Add(Result, Top.DropDownItems, Clean(Top.Text), "");

            return Result;
        }

        private static void Add(List<PaletteCommand> Result, ToolStripItemCollection Items, string Category, string Prefix)
        {
            foreach (ToolStripMenuItem Item in Items.OfType<ToolStripMenuItem>())
            {
                string Name = Prefix + Clean(Item.Text);

                if (Item.HasDropDownItems) { Add(Result, Item.DropDownItems, Category, Name + ": "); continue; }

                ToolStripMenuItem Target = Item;

                Result.Add(new PaletteCommand(Name, Category, () => Target.PerformClick())
                {
                    Shortcut = !string.IsNullOrEmpty(Item.ShortcutKeyDisplayString) ? Item.ShortcutKeyDisplayString
                        : Item.ShortcutKeys != Keys.None ? new KeysConverter().ConvertToString(Item.ShortcutKeys) : "",
                    Keywords = Item.Tag as string ?? "",
                    IsEnabled = () => Target.Enabled && Target.Available,
                });
            }
        }

        private static string Clean(string Text) => (Text ?? "").Replace("&&", "\0").Replace("&", "").Replace("\0", "&").Replace("...", "").Trim();
    }

    /// <summary>
    /// The account list's columns as saved in the settings: "visible:width" per column, in order ("1:130;0:120;...").
    /// Plain text on purpose (the list's own SaveState uses BinaryFormatter, which is unsafe to read back from a file).
    /// A saved layout is used only when it has exactly as many columns as the list now has.
    /// </summary>
    internal static class ColumnLayout
    {
        private const int MaxWidth = 5000;

        public static string ToText(IEnumerable<(bool Visible, int Width)> Columns) =>
            string.Join(";", Columns.Select(C => $"{(C.Visible ? 1 : 0)}:{C.Width.ToString(CultureInfo.InvariantCulture)}"));

        public static bool TryParse(string Text, int ColumnCount, out List<(bool Visible, int Width)> Columns)
        {
            Columns = null;

            if (string.IsNullOrEmpty(Text)) return false;

            string[] Parts = Text.Split(';');

            if (Parts.Length != ColumnCount) return false;

            var Result = new List<(bool, int)>();

            foreach (string Part in Parts)
            {
                string[] Pair = Part.Split(':');

                if (Pair.Length != 2 || (Pair[0] != "0" && Pair[0] != "1")) return false;
                if (!int.TryParse(Pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out int Width) || Width > MaxWidth) return false;

                Result.Add((Pair[0] == "1", Width));
            }

            Columns = Result;
            return true;
        }
    }

    /// <summary>The main window's saved position ("x,y,width,height,maximized") and fitting it back onto a screen.</summary>
    internal sealed class WindowPlacement
    {
        public WindowPlacement(Rectangle Bounds, bool Maximized)
        {
            this.Bounds = Bounds;
            this.Maximized = Maximized;
        }

        public Rectangle Bounds { get; }
        public bool Maximized { get; }

        public override string ToString() => string.Join(",", Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height, Maximized ? 1 : 0);

        public static bool TryParse(string Text, out WindowPlacement Result)
        {
            Result = null;
            string[] Parts = (Text ?? "").Split(',');

            if (Parts.Length != 5) return false;

            var N = new int[5];

            for (int i = 0; i < 5; i++)
                if (!int.TryParse(Parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out N[i])) return false;

            if (N[2] <= 0 || N[3] <= 0) return false;

            Result = new WindowPlacement(new Rectangle(N[0], N[1], N[2], N[3]), N[4] == 1);
            return true;
        }

        /// <summary>The saved bounds, resized to between Minimum and the screen's size and moved fully onto the screen it overlaps most.</summary>
        public Rectangle FitTo(IReadOnlyList<Rectangle> Screens, Size Minimum)
        {
            Rectangle Screen = Screens
                .OrderByDescending(S => { Rectangle I = Rectangle.Intersect(S, Bounds); return I.Width * (long)I.Height; })
                .First();

            int W = Math.Min(Math.Max(Bounds.Width, Minimum.Width), Screen.Width);
            int H = Math.Min(Math.Max(Bounds.Height, Minimum.Height), Screen.Height);
            int X = Math.Min(Math.Max(Bounds.X, Screen.Left), Screen.Right - W);
            int Y = Math.Min(Math.Max(Bounds.Y, Screen.Top), Screen.Bottom - H);

            return new Rectangle(X, Y, W, H);
        }

        /// <summary>
        /// Where to open a window next to the main window (Main = its bounds) so that it is fully on the main window's
        /// screen: to its right, else its left (or with Below, below it, else above it), else centred over it.
        /// </summary>
        public static Point Beside(Rectangle Main, Size Child, IReadOnlyList<Rectangle> Screens, bool Below)
        {
            Rectangle S = Screens
                .OrderByDescending(R => { Rectangle I = Rectangle.Intersect(R, Main); return I.Width * (long)I.Height; })
                .First();

            int ClampX(int X) => Math.Max(S.Left, Math.Min(X, S.Right - Child.Width));
            int ClampY(int Y) => Math.Max(S.Top, Math.Min(Y, S.Bottom - Child.Height));

            if (Below)
            {
                if (Main.Bottom + Child.Height <= S.Bottom) return new Point(ClampX(Main.Left), Main.Bottom);
                if (Main.Top - Child.Height >= S.Top) return new Point(ClampX(Main.Left), Main.Top - Child.Height);
            }
            else
            {
                if (Main.Right + Child.Width <= S.Right) return new Point(Main.Right, ClampY(Main.Top));
                if (Main.Left - Child.Width >= S.Left) return new Point(Main.Left - Child.Width, ClampY(Main.Top));
            }

            return new Point(ClampX(Main.Left + (Main.Width - Child.Width) / 2), ClampY(Main.Top + (Main.Height - Child.Height) / 2));
        }
    }
}
