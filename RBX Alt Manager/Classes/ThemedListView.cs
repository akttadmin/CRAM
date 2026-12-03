using BrightIdeasSoftware;
using RBX_Alt_Manager.Forms;
using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The account list. Windows draws group headers in its theme's blue, which no list setting changes and which is
    /// hard to read on dark themes; this list draws them itself, in the theme's group colour.
    /// </summary>
    public class ThemedListView : ObjectListView
    {
        private const int CDDS_PREPAINT = 0x1;
        private const int CDRF_SKIPDEFAULT = 0x4;
        private const int LVCDI_GROUP = 0x1;

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct NMHDR { public IntPtr hwndFrom; public IntPtr idFrom; public int code; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NMCUSTOMDRAW { public NMHDR hdr; public int dwDrawStage; public IntPtr hdc; public RECT rc; public IntPtr dwItemSpec; public int uItemState; public IntPtr lItemlParam; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NMLVCUSTOMDRAW
        {
            public NMCUSTOMDRAW nmcd;
            public int clrText, clrTextBk, iSubItem, dwItemType, clrFace, iIconEffect, iIconPhase, iPartId, iStateId;
            public RECT rcText;
            public uint uAlign;
        }

        protected override bool HandleCustomDraw(ref Message m)
        {
            var Draw = (NMLVCUSTOMDRAW)Marshal.PtrToStructure(m.LParam, typeof(NMLVCUSTOMDRAW));

            if (Draw.dwItemType != LVCDI_GROUP || Draw.nmcd.dwDrawStage != CDDS_PREPAINT)
                return base.HandleCustomDraw(ref m);

            int Id = Draw.nmcd.dwItemSpec.ToInt32();
            OLVGroup Group = OLVGroups?.FirstOrDefault(G => G.GroupId == Id);

            if (Group == null) return base.HandleCustomDraw(ref m);

            RECT T = Draw.rcText; // the header row (rc is the whole group, rows included)

            using (Graphics G = Graphics.FromHdc(Draw.nmcd.hdc))
                DrawGroupHeader(G, Rectangle.FromLTRB(T.Left, T.Top, T.Right, T.Bottom), Group);

            m.Result = (IntPtr)CDRF_SKIPDEFAULT;
            return true;
        }

        private void DrawGroupHeader(Graphics G, Rectangle Row, OLVGroup Group)
        {
            Color Fore = ThemeEditor.GroupForeground.IsEmpty ? ThemeEditor.AccountForeground : ThemeEditor.GroupForeground;
            string Header = Group.Header ?? "";
            int Pad = (int)(6 * Program.Scale);

            using (var Back = new SolidBrush(BackColor))
                G.FillRectangle(Back, Row);

            using (var Bold = new Font(Font, FontStyle.Bold))
            {
                var Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
                int TextWidth = Math.Min(TextRenderer.MeasureText(G, Header, Bold, Size.Empty, Flags & ~TextFormatFlags.EndEllipsis).Width, Math.Max(0, Row.Width - Pad * 8));
                var Text = new Rectangle(Row.Left + Pad, Row.Top, TextWidth, Row.Height);

                TextRenderer.DrawText(G, Header, Bold, Text, Fore, Flags);

                int Mid = Row.Top + Row.Height / 2;
                int ArrowRight = Row.Right - Pad * 2; // where Windows puts the collapse button, which it still hit-tests
                int ArrowWidth = Group.Collapsible ? (int)(8 * Program.Scale) : 0;

                using (var Faint = new Pen(Color.FromArgb(80, Fore)))
                    G.DrawLine(Faint, Text.Right + Pad, Mid, ArrowRight - ArrowWidth - Pad, Mid);

                if (Group.Collapsible)
                    using (var Arrow = new Pen(Fore, Math.Max(1f, 1.5f * Program.Scale)))
                    {
                        var Old = G.SmoothingMode;
                        G.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        int H = ArrowWidth / 2, Left = ArrowRight - ArrowWidth;
                        // ^ while expanded (click to collapse), v while collapsed, as Windows draws it
                        if (Group.Collapsed) G.DrawLines(Arrow, new[] { new Point(Left, Mid - H / 2), new Point(Left + H, Mid + H / 2), new Point(ArrowRight, Mid - H / 2) });
                        else G.DrawLines(Arrow, new[] { new Point(Left, Mid + H / 2), new Point(Left + H, Mid - H / 2), new Point(ArrowRight, Mid + H / 2) });
                        G.SmoothingMode = Old;
                    }
            }
        }
    }
}
