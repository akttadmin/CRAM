using RBX_Alt_Manager.Forms;
using System.Drawing;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>Draws menus, the menu bar and the status bar in the current theme's colours.</summary>
    internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        public ThemedMenuRenderer() : base(new ThemedColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? ThemeEditor.FormsForeground : Muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = ThemeEditor.FormsForeground;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // The default check glyph is black; draw a tick in the text colour so it shows on dark themes.
            Rectangle R = e.ImageRectangle;

            using (var Back = new SolidBrush(Highlight)) e.Graphics.FillRectangle(Back, R);
            using (var Pen = new Pen(ThemeEditor.FormsForeground, 2f))
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.DrawLines(Pen, new[] { new Point(R.Left + 3, R.Top + R.Height / 2), new Point(R.Left + R.Width / 2 - 1, R.Bottom - 4), new Point(R.Right - 3, R.Top + 3) });
            }
        }

        internal static Color Muted => Blend(ThemeEditor.FormsForeground, ThemeEditor.FormsBackground, 0.5f);
        internal static Color Highlight => ThemeEditor.FormsBackground.DarkenOrBrighten(0.25f);
        internal static Color Border => ThemeEditor.FormsBackground.DarkenOrBrighten(0.4f);

        internal static Color Blend(Color A, Color B, float T) =>
            Color.FromArgb((int)(A.R + (B.R - A.R) * T), (int)(A.G + (B.G - A.G) * T), (int)(A.B + (B.B - A.B) * T));

        private sealed class ThemedColors : ProfessionalColorTable
        {
            private static Color Back => ThemeEditor.FormsBackground;

            public override Color MenuStripGradientBegin => Back;
            public override Color MenuStripGradientEnd => Back;
            public override Color StatusStripGradientBegin => Back;
            public override Color StatusStripGradientEnd => Back;
            public override Color ToolStripDropDownBackground => Back;
            public override Color ToolStripGradientBegin => Back;
            public override Color ToolStripGradientMiddle => Back;
            public override Color ToolStripGradientEnd => Back;
            public override Color ToolStripBorder => Back;
            public override Color ImageMarginGradientBegin => Back;
            public override Color ImageMarginGradientMiddle => Back;
            public override Color ImageMarginGradientEnd => Back;
            public override Color MenuBorder => Border;
            public override Color MenuItemBorder => Highlight;
            public override Color MenuItemSelected => Highlight;
            public override Color MenuItemSelectedGradientBegin => Highlight;
            public override Color MenuItemSelectedGradientEnd => Highlight;
            public override Color MenuItemPressedGradientBegin => Highlight;
            public override Color MenuItemPressedGradientMiddle => Highlight;
            public override Color MenuItemPressedGradientEnd => Highlight;
            public override Color ButtonSelectedBorder => Highlight;
            public override Color ButtonSelectedHighlight => Highlight;
            public override Color ButtonSelectedGradientBegin => Highlight;
            public override Color ButtonSelectedGradientEnd => Highlight;
            public override Color CheckBackground => Highlight;
            public override Color CheckSelectedBackground => Highlight;
            public override Color CheckPressedBackground => Highlight;
            public override Color SeparatorDark => Border;
            public override Color SeparatorLight => Back;
        }
    }
}
