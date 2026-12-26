using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // Colors, fonts and small building blocks of the user interface.
    internal static class Theme
    {
        public static readonly Color Page = ColorTranslator.FromHtml("#F4F5F7");
        public static readonly Color Card = Color.White;
        public static readonly Color Border = ColorTranslator.FromHtml("#E3E5E8");
        public static readonly Color Nav = ColorTranslator.FromHtml("#1E2228");
        public static readonly Color NavHover = ColorTranslator.FromHtml("#272C34");
        public static readonly Color NavSelected = ColorTranslator.FromHtml("#2E3540");
        public static readonly Color NavText = ColorTranslator.FromHtml("#C9CED6");
        public static readonly Color Text = ColorTranslator.FromHtml("#1B1D21");
        public static readonly Color SecondaryText = ColorTranslator.FromHtml("#5F6670");
        public static readonly Color MutedText = ColorTranslator.FromHtml("#8A9099");
        public static readonly Color Accent = ColorTranslator.FromHtml("#2A78D6");
        public static readonly Color AccentLight = ColorTranslator.FromHtml("#E8F1FC");
        public static readonly Color Good = ColorTranslator.FromHtml("#0CA30C");
        public static readonly Color Warning = ColorTranslator.FromHtml("#FAB219");
        public static readonly Color Critical = ColorTranslator.FromHtml("#D03B3B");
        public static readonly Color Neutral = ColorTranslator.FromHtml("#A0A6AE");
        public static readonly Color VideoBack = ColorTranslator.FromHtml("#16191D");

        public static readonly Font Body = new Font("Segoe UI", 9F);
        public static readonly Font Small = new Font("Segoe UI", 8.25F);
        public static readonly Font Strong = new Font("Segoe UI Semibold", 9F);
        public static readonly Font CardTitle = new Font("Segoe UI Semibold", 10F);
        public static readonly Font Value = new Font("Segoe UI Semibold", 17F);
        public static readonly Font Heading = new Font("Segoe UI Semibold", 17F);
        public static readonly string IconFont = FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" :
            FontFamily.Families.Any(f => f.Name == "Segoe MDL2 Assets") ? "Segoe MDL2 Assets" : null;

        // Icon code points of Segoe MDL2 Assets / Segoe Fluent Icons.
        public const string IconHome = "", IconHistory = "", IconChart = "", IconVideo = "",
            IconSettings = "", IconPlay = "", IconStop = "", IconFolder = "", IconAdd = "",
            IconEdit = "", IconDelete = "", IconRefresh = "", IconMail = "", IconExport = "";

        public static Color LevelColor(Level level)
        {
            switch (level)
            {
                case Level.Normal: return Good;
                case Level.Elevated: return Warning;
                case Level.High: return Critical;
                default: return Neutral;
            }
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = radius * 2;
            if (r.Width <= d || r.Height <= d) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static Button Button(string text, bool primary = false)
        {
            Button button = new Button { Text = text, AutoSize = true,
                FlatStyle = FlatStyle.Flat, Font = Body, Cursor = Cursors.Hand, Padding = new Padding(10, 3, 10, 3),
                Margin = new Padding(0, 0, 8, 0), MinimumSize = new Size(0, 32), UseVisualStyleBackColor = false,
                BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Text };
            button.FlatAppearance.BorderColor = primary ? Accent : Border;
            button.FlatAppearance.MouseOverBackColor = primary ? ColorTranslator.FromHtml("#256ABF") : ColorTranslator.FromHtml("#F0F2F5");
            button.FlatAppearance.MouseDownBackColor = primary ? ColorTranslator.FromHtml("#1C5CAB") : ColorTranslator.FromHtml("#E6E9ED");
            return button;
        }

        public static Label Label(string text, Font font = null, Color? color = null)
        {
            return new Label { Text = text, AutoSize = true, Font = font ?? Body, ForeColor = color ?? Text,
                BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 0) };
        }

        public static ComboBox Combo(int width, params object[] items)
        {
            ComboBox box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = width, Font = Body,
                FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 0, 12, 0) };
            box.Items.AddRange(items);
            if (box.Items.Count > 0) box.SelectedIndex = 0;
            return box;
        }

        public static void StyleList(ListView list)
        {
            list.BorderStyle = BorderStyle.None;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.GridLines = false;
            list.HideSelection = false;
            list.Font = Body;
            list.BackColor = Color.White;
            list.ForeColor = Text;
        }
    }

    // White card with rounded corners and a hairline border; children go inside the padding.
    internal class Card : Panel
    {
        public string Title;

        public Card(string title = null)
        {
            Title = title;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Card;
            Padding = new Padding(16, title == null ? 14 : 44, 16, 14);
            Margin = new Padding(0, 0, 12, 12);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? Theme.Page : Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = Theme.Rounded(r, 8))
            using (Brush fill = new SolidBrush(Theme.Card))
            using (Pen border = new Pen(Theme.Border))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }
            if (!String.IsNullOrEmpty(Title))
                TextRenderer.DrawText(e.Graphics, Title, Theme.CardTitle, new Point(16, 14), Theme.Text, Color.Transparent,
                    TextFormatFlags.NoPrefix);
        }
    }

    // Item of the navigation bar: icon, text, accent bar when selected.
    internal sealed class NavItem : Control
    {
        private bool hover;
        public bool Selected;
        public string Icon;

        public NavItem(string text, string icon)
        {
            Text = text;
            Icon = icon;
            Height = 44;
            Dock = DockStyle.Top;
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI", 10F);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Selected ? Theme.NavSelected : hover ? Theme.NavHover : Theme.Nav);
            if (Selected) using (Brush bar = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(bar, 0, 8, 4, Height - 16);
            Color color = Selected ? Color.White : Theme.NavText;
            int x = 20;
            if (Theme.IconFont != null && Icon != null)
                using (Font icon = new Font(Theme.IconFont, 12F))
                    TextRenderer.DrawText(e.Graphics, Icon, icon, new Rectangle(x, 0, 24, Height), color,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(x + 34, 0, Width - x - 34, Height), color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    // Status light: colored dot, title, value, short explanation; details as tooltip.
    internal sealed class StatusLightCard : Card
    {
        private LightResult result = new LightResult { Title = "", Level = Level.Unknown };
        private readonly ToolTip tip = new ToolTip { AutoPopDelay = 30000, InitialDelay = 200 };

        public StatusLightCard() : base(null)
        {
            Height = 96;
            Cursor = Cursors.Hand;
        }

        public LightResult Result { get { return result; } }

        public void SetResult(LightResult value)
        {
            result = value ?? new LightResult { Level = Level.Unknown };
            tip.SetToolTip(this, result.Title + ": " + Insights.LevelText(result.Level) +
                (result.Details.Count == 0 ? "" : "\n\n" + String.Join("\n", result.Details)));
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color color = Theme.LevelColor(result.Level);
            using (Brush halo = new SolidBrush(Color.FromArgb(40, color)))
            using (Brush dot = new SolidBrush(color))
            {
                g.FillEllipse(halo, 14, 14, 26, 26);
                g.FillEllipse(dot, 19, 19, 16, 16);
            }
            TextRenderer.DrawText(g, result.Title ?? "", Theme.Strong, new Point(48, 12), Theme.SecondaryText, Color.Transparent);
            TextRenderer.DrawText(g, Insights.LevelText(result.Level), Theme.Small, new Point(48, 30), color == Theme.Warning ?
                ColorTranslator.FromHtml("#9A6B00") : color, Color.Transparent);
            TextRenderer.DrawText(g, result.Value ?? "", Theme.Value, new Rectangle(14, 44, Width - 28, 30), Theme.Text,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, result.Note ?? "", Theme.Small, new Rectangle(16, 74, Width - 28, 18), Theme.MutedText,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tip.Dispose();
            base.Dispose(disposing);
        }
    }

    // Flat tab header (text with an accent underline); raises SelectedChanged.
    internal sealed class TabStrip : Control
    {
        private readonly string[] tabs;
        private int selected;
        private Rectangle[] bounds = new Rectangle[0];
        public event Action<int> SelectedChanged;

        public TabStrip(params string[] tabs)
        {
            this.tabs = tabs;
            Height = 40;
            Dock = DockStyle.Top;
            Font = new Font("Segoe UI Semibold", 10F);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
        }

        public int Selected
        {
            get { return selected; }
            set
            {
                if (value == selected) return;
                selected = value;
                Invalidate();
                Action<int> handler = SelectedChanged;
                if (handler != null) handler(value);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? Theme.Page : Parent.BackColor);
            bounds = new Rectangle[tabs.Length];
            int x = 0;
            for (int i = 0; i < tabs.Length; i++)
            {
                // NoPrefix: "&" is shown as text, not as a keyboard shortcut marker.
                Size size = TextRenderer.MeasureText(tabs[i], Font, Size.Empty, TextFormatFlags.NoPrefix);
                bounds[i] = new Rectangle(x, 0, size.Width + 20, Height);
                TextRenderer.DrawText(e.Graphics, tabs[i], Font, bounds[i], i == selected ? Theme.Accent : Theme.SecondaryText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                if (i == selected)
                    using (Brush line = new SolidBrush(Theme.Accent))
                        e.Graphics.FillRectangle(line, bounds[i].X + 10, Height - 3, bounds[i].Width - 20, 3);
                x += bounds[i].Width + 4;
            }
            using (Pen hairline = new Pen(Theme.Border)) e.Graphics.DrawLine(hairline, 0, Height - 1, Width, Height - 1);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            for (int i = 0; i < bounds.Length; i++)
                if (bounds[i].Contains(e.Location)) Selected = i;
        }
    }
}
