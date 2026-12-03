using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    /// <summary>
    /// Ctrl+K: type part of any command (or its initials, its menu, or an account name) and press Enter.
    /// Closes when it loses focus; the chosen command runs after the palette has closed.
    /// </summary>
    internal sealed class CommandPalette : Form
    {
        private readonly TextBox Query;
        private readonly ListBox Results;
        private readonly IReadOnlyList<PaletteCommand> Commands;
        private readonly Func<string, IEnumerable<PaletteCommand>> Extra;
        private PaletteCommand Chosen;

        /// <param name="Extra">Commands that only appear for a typed query (e.g. one per matching account).</param>
        public CommandPalette(IReadOnlyList<PaletteCommand> Commands, Func<string, IEnumerable<PaletteCommand>> Extra = null)
        {
            this.Commands = Commands;
            this.Extra = Extra;

            float S = Program.Scale;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            Padding = new Padding(1);
            BackColor = ThemedMenuRenderer.Border;
            Font = new Font("Segoe UI", 10f * (Program.ScaleFonts ? S : 1f));
            Size = new Size((int)(560 * S), (int)(380 * S));

            var Inner = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = ThemeEditor.FormsBackground, Padding = new Padding((int)(8 * S)) };
            Inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Inner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            Query = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, BackColor = ThemeEditor.TextBoxesBackground, ForeColor = ThemeEditor.TextBoxesForeground, Margin = new Padding(0, 0, 0, (int)(6 * S)) };
            Results = new ListBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = (int)(Font.Height * 1.6f),
                IntegralHeight = false,
                BackColor = ThemeEditor.FormsBackground,
                ForeColor = ThemeEditor.FormsForeground,
            };

            var Hint = new Label
            {
                AutoSize = true,
                Text = "Enter to run   ·   ↑↓ to choose   ·   Esc to close",
                ForeColor = ThemedMenuRenderer.Muted,
                Font = new Font(Font.FontFamily, Font.Size * 0.8f),
                Margin = new Padding(0, (int)(4 * S), 0, 0),
            };

            Inner.Controls.Add(Query, 0, 0);
            Inner.Controls.Add(Results, 0, 1);
            Inner.Controls.Add(Hint, 0, 2);
            Controls.Add(Inner);

            Query.TextChanged += (s, e) => Fill();
            Results.DrawItem += DrawResult;
            Results.MouseClick += (s, e) => { int i = Results.IndexFromPoint(e.Location); if (i >= 0) { Results.SelectedIndex = i; Run(); } };
            Deactivate += (s, e) => { if (!Closing) Close(); }; // clicking elsewhere closes it

            Fill();
        }

        private bool Closing;

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            Closing = true; // closing moves focus, which deactivates the form; that must not close it a second time
            base.OnFormClosing(e);
        }

        public static void Open(Form Owner, IReadOnlyList<PaletteCommand> Commands, Func<string, IEnumerable<PaletteCommand>> Extra = null)
        {
            var Palette = new CommandPalette(Commands, Extra);
            Rectangle O = Owner.Bounds;

            Palette.Location = new Point(O.Left + (O.Width - Palette.Width) / 2, O.Top + Math.Min(O.Height / 6, (int)(90 * Program.Scale)));
            Palette.FormClosed += (s, e) =>
            {
                // A closed modeless form disposes itself; the command runs once the palette is gone.
                if (Palette.Chosen is PaletteCommand Run) Owner.BeginInvoke(new Action(() => Run.Run()));
            };
            Palette.Show(Owner);
            Palette.Query.Focus();
        }

        private void Fill()
        {
            var Ranked = CommandSearch.Rank(Commands, Query.Text).ToList();

            if (Extra != null && !string.IsNullOrWhiteSpace(Query.Text))
                Ranked.AddRange(CommandSearch.Rank(Extra(Query.Text).ToList(), Query.Text));

            Results.BeginUpdate();
            Results.Items.Clear();
            Results.Items.AddRange(Ranked.Cast<object>().ToArray());
            if (Results.Items.Count > 0) Results.SelectedIndex = 0;
            Results.EndUpdate();
        }

        private void DrawResult(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;

            var C = (PaletteCommand)Results.Items[e.Index];
            bool Selected = (e.State & DrawItemState.Selected) != 0;

            using (var Back = new SolidBrush(Selected ? ThemedMenuRenderer.Highlight : ThemeEditor.FormsBackground))
                e.Graphics.FillRectangle(Back, e.Bounds);

            string Right = string.IsNullOrEmpty(C.Shortcut) ? C.Category : $"{C.Category}   {C.Shortcut}";
            var Pad = (int)(8 * Program.Scale);
            var Flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            Size RightSize = TextRenderer.MeasureText(Right, Font);
            var NameBounds = new Rectangle(e.Bounds.Left + Pad, e.Bounds.Top, e.Bounds.Width - RightSize.Width - Pad * 3, e.Bounds.Height);
            var RightBounds = new Rectangle(e.Bounds.Right - RightSize.Width - Pad, e.Bounds.Top, RightSize.Width, e.Bounds.Height);

            TextRenderer.DrawText(e.Graphics, C.Name, Font, NameBounds, ThemeEditor.FormsForeground, Flags);
            TextRenderer.DrawText(e.Graphics, Right, Font, RightBounds, ThemedMenuRenderer.Muted, Flags | TextFormatFlags.Right);
        }

        private void Run()
        {
            if (Results.SelectedItem is PaletteCommand C) { Chosen = C; Close(); }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Escape: Close(); return true;
                case Keys.Enter: Run(); return true;
                case Keys.Down: Step(1); return true;
                case Keys.Up: Step(-1); return true;
                case Keys.PageDown: Step(8); return true;
                case Keys.PageUp: Step(-8); return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void Step(int By)
        {
            if (Results.Items.Count == 0) return;

            Results.SelectedIndex = Math.Max(0, Math.Min(Results.Items.Count - 1, Results.SelectedIndex + By));
        }
    }
}
