using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // Start page: status lights, today's numbers, live camera tiles and the latest events.
    internal sealed class OverviewPage : UserControl
    {
        private sealed class Tile
        {
            public Panel Border;
            public PictureBox Preview;
            public ActivityChart Chart;
            public Label Status;
        }

        private readonly Workspace workspace;
        private readonly Label date = Theme.Label("", Theme.Body, Theme.SecondaryText);
        private readonly StatusLightCard[] lights = new StatusLightCard[4];
        private readonly Label[] kpiValues = new Label[4], kpiNotes = new Label[4];
        private readonly TableLayoutPanel monitors = new TableLayoutPanel();
        private readonly Dictionary<string, Tile> tiles = new Dictionary<string, Tile>();
        private readonly RecentEvents recent;
        private string selectedId;

        public event Action<string> CameraSelected;
        public event Action<string> CameraOpened;
        public event Action<int> LightOpened;

        public OverviewPage(Workspace workspace)
        {
            this.workspace = workspace;
            BackColor = Theme.Page;
            Dock = DockStyle.Fill;
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                Padding = new Padding(24, 18, 12, 12), BackColor = Theme.Page };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 108));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);

            FlowLayoutPanel header = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            header.Controls.Add(Theme.Label("Übersicht", Theme.Heading));
            date.Margin = new Padding(14, 12, 0, 0);
            header.Controls.Add(date);
            root.Controls.Add(header, 0, 0);

            TableLayoutPanel lightRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
            for (int i = 0; i < 4; i++)
            {
                lightRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
                lights[i] = new StatusLightCard { Dock = DockStyle.Fill };
                int index = i;
                lights[i].Click += delegate { Action<int> handler = LightOpened; if (handler != null) handler(index); };
                lightRow.Controls.Add(lights[i], i, 0);
            }
            root.Controls.Add(lightRow, 0, 1);

            Card today = new Card { Dock = DockStyle.Fill, Padding = new Padding(16, 10, 16, 10), Margin = new Padding(0, 0, 12, 12) };
            TableLayoutPanel kpis = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 3, BackColor = Theme.Card };
            kpis.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
            kpis.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            kpis.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
            string[] titles = { "Ereignisse heute", "Personen", "Fahrzeuge", "Klingel" };
            for (int i = 0; i < 4; i++)
            {
                kpis.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
                kpis.Controls.Add(Theme.Label(titles[i], Theme.Small, Theme.SecondaryText), i, 0);
                kpiValues[i] = Theme.Label("–", Theme.Value);
                kpis.Controls.Add(kpiValues[i], i, 1);
                kpiNotes[i] = Theme.Label("", Theme.Small, Theme.MutedText);
                kpis.Controls.Add(kpiNotes[i], i, 2);
            }
            today.Controls.Add(kpis);
            root.Controls.Add(today, 0, 2);

            TableLayoutPanel main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
            monitors.Dock = DockStyle.Fill;
            monitors.AutoScroll = true;
            monitors.ColumnCount = 2;
            monitors.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            monitors.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            monitors.SizeChanged += delegate { ResizeRows(); };
            main.Controls.Add(monitors, 0, 0);
            Card recentCard = new Card("Letzte Ereignisse") { Dock = DockStyle.Fill, Margin = new Padding(6, 0, 12, 12),
                Padding = new Padding(8, 44, 8, 8) };
            recent = new RecentEvents(workspace) { Dock = DockStyle.Fill };
            recentCard.Controls.Add(recent);
            main.Controls.Add(recentCard, 1, 0);
            root.Controls.Add(main, 0, 3);
        }

        public string SelectedCameraId { get { return selectedId; } }

        // ---- camera tiles ----------------------------------------------------

        public void SetCameras(List<CameraConfig> cameras, Func<CameraConfig, string> status, Func<string, ActivitySnapshot> snapshot)
        {
            foreach (Tile tile in tiles.Values)
            {
                Image old = tile.Preview.Image;
                tile.Preview.Image = null;
                if (old != null) old.Dispose();
                tile.Border.Dispose();
            }
            tiles.Clear();
            monitors.Controls.Clear();
            monitors.RowStyles.Clear();
            monitors.RowCount = Math.Max(1, (cameras.Count + 1) / 2);
            for (int row = 0; row < monitors.RowCount; row++) monitors.RowStyles.Add(new RowStyle(SizeType.Absolute, 240));
            for (int i = 0; i < cameras.Count; i++)
            {
                Tile tile = CreateTile(cameras[i], status(cameras[i]), snapshot(cameras[i].Id));
                tiles[cameras[i].Id] = tile;
                monitors.Controls.Add(tile.Border, i % 2, i / 2);
            }
            if (cameras.Count == 0)
            {
                Label empty = Theme.Label("Noch keine Kamera eingerichtet. Unter „Kameras“ eine Kamera hinzufügen.", Theme.Body, Theme.SecondaryText);
                empty.Margin = new Padding(4, 8, 0, 0);
                monitors.Controls.Add(empty, 0, 0);
            }
            if (selectedId == null || !tiles.ContainsKey(selectedId)) selectedId = cameras.Count > 0 ? cameras[0].Id : null;
            UpdateSelection();
            ResizeRows();
        }

        private Tile CreateTile(CameraConfig camera, string status, ActivitySnapshot snapshot)
        {
            Tile tile = new Tile();
            tile.Border = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 12), Padding = new Padding(2),
                BackColor = ColorTranslator.FromHtml("#2A2F36") };
            TableLayoutPanel content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                BackColor = Theme.VideoBack };
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 86));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            Label title = new Label { Text = camera.Name, Dock = DockStyle.Fill, ForeColor = Color.White, Font = Theme.Strong,
                Padding = new Padding(10, 7, 4, 0), AutoEllipsis = true };
            tile.Preview = new PictureBox { Dock = DockStyle.Fill, BackColor = Color.Black, SizeMode = PictureBoxSizeMode.Zoom };
            tile.Chart = new ActivityChart { Dock = DockStyle.Fill };
            tile.Chart.SetSnapshot(snapshot);
            tile.Status = new Label { Text = status, Dock = DockStyle.Fill, ForeColor = ColorTranslator.FromHtml("#C9CED6"),
                Padding = new Padding(10, 5, 4, 2), AutoEllipsis = true, Font = Theme.Small };
            content.Controls.Add(title, 0, 0);
            content.Controls.Add(tile.Preview, 0, 1);
            content.Controls.Add(tile.Chart, 0, 2);
            content.Controls.Add(tile.Status, 0, 3);
            tile.Border.Controls.Add(content);
            EventHandler select = delegate { Select(camera.Id); };
            EventHandler open = delegate { Action<string> handler = CameraOpened; if (handler != null) handler(camera.Id); };
            foreach (Control c in new Control[] { tile.Border, content, title, tile.Preview, tile.Chart, tile.Status })
            {
                c.Click += select;
                c.DoubleClick += open;
                c.Cursor = Cursors.Hand;
            }
            return tile;
        }

        public void Select(string id)
        {
            selectedId = id;
            UpdateSelection();
            Action<string> handler = CameraSelected;
            if (handler != null) handler(id);
        }

        private void UpdateSelection()
        {
            foreach (KeyValuePair<string, Tile> item in tiles)
                item.Value.Border.BackColor = item.Key == selectedId ? Theme.Accent : ColorTranslator.FromHtml("#2A2F36");
        }

        private void ResizeRows()
        {
            if (monitors.RowStyles.Count == 0) return;
            int visibleRows = Math.Min(2, monitors.RowStyles.Count);
            int height = Math.Max(220, (monitors.ClientSize.Height - 4) / visibleRows);
            foreach (RowStyle row in monitors.RowStyles) row.Height = height;
        }

        // Returns false when the frame was not used (the caller disposes it then).
        public bool ShowFrame(string id, Bitmap frame)
        {
            Tile tile;
            if (!Visible || !tiles.TryGetValue(id, out tile) || tile.Preview.IsDisposed) return false;
            Image old = tile.Preview.Image;
            tile.Preview.Image = frame;
            if (old != null) old.Dispose();
            return true;
        }

        public Bitmap Snapshot(string id)
        {
            Tile tile;
            return tiles.TryGetValue(id, out tile) && tile.Preview.Image != null ? new Bitmap(tile.Preview.Image) : null;
        }

        public void SetStatus(string id, string text)
        {
            Tile tile;
            if (tiles.TryGetValue(id, out tile) && !tile.Status.IsDisposed) tile.Status.Text = text;
        }

        public void SetChart(string id, ActivitySnapshot snapshot)
        {
            Tile tile;
            if (tiles.TryGetValue(id, out tile) && !tile.Chart.IsDisposed) tile.Chart.SetSnapshot(snapshot);
        }

        // ---- lights and numbers ----------------------------------------------

        public void SetLights(IList<LightResult> results)
        {
            for (int i = 0; i < lights.Length && i < results.Count; i++) lights[i].SetResult(results[i]);
        }

        public void RefreshToday()
        {
            date.Text = DateTime.Now.ToString("dddd, d. MMMM yyyy", ChartColors.German);
            DateTime now = DateTime.UtcNow;
            List<CameraRecord> today = workspace.Events(ActivityLog.LocalToUtc(DateTime.Now.Date), now);
            Func<string, List<EventCategory>> categories = kind => today.Where(e => e.Record.Kind == kind)
                .Select(e => Analysis.Category(e.Record, workspace.Identities)).ToList();
            List<EventCategory> persons = categories(EventKinds.Person), vehicles = categories(EventKinds.Vehicle);
            kpiValues[0].Text = today.Count.ToString();
            kpiNotes[0].Text = today.Count(e => e.Record.Kind == EventKinds.Motion) + " reine Bewegungen";
            kpiValues[1].Text = persons.Count.ToString();
            kpiNotes[1].Text = persons.Count(c => c == EventCategory.Known) + " bekannt · " +
                persons.Count(c => c == EventCategory.Unknown) + " unbekannt · " +
                persons.Count(c => c != EventCategory.Known && c != EventCategory.Unknown) + " ohne Zuordnung";
            kpiValues[2].Text = vehicles.Count.ToString();
            kpiNotes[2].Text = vehicles.Count(c => c == EventCategory.Known) + " bekannt · " +
                vehicles.Count(c => c == EventCategory.Unknown) + " unbekannt · " +
                vehicles.Count(c => c != EventCategory.Known && c != EventCategory.Unknown) + " ohne Zuordnung";
            int rings = today.Count(e => e.Record.Kind == EventKinds.Doorbell);
            kpiValues[3].Text = rings.ToString();
            CameraRecord lastRing = today.FirstOrDefault(e => e.Record.Kind == EventKinds.Doorbell);
            kpiNotes[3].Text = lastRing == null ? "heute noch nicht" : "zuletzt " + lastRing.Record.TimeUtc.ToLocalTime().ToString("HH:mm") + " Uhr";
            recent.SetEvents(workspace.Events(now.AddDays(-2), now).Where(e => e.Record.Kind != EventKinds.Motion).Take(30).ToList());
        }
    }

    // Owner-drawn list of the latest events with picture; a click opens the event.
    internal sealed class RecentEvents : Control
    {
        private readonly Workspace workspace;
        private readonly ThumbnailCache thumbnails = new ThumbnailCache(new Size(96, 54), 60);
        private List<CameraRecord> items = new List<CameraRecord>();
        private readonly VScrollBar scroll = new VScrollBar { Dock = DockStyle.Right, Width = 12 };
        private const int Row = 66;
        private int hover = -1;

        public RecentEvents(Workspace workspace)
        {
            this.workspace = workspace;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Card;
            Controls.Add(scroll);
            scroll.ValueChanged += delegate { Invalidate(); };
            Cursor = Cursors.Hand;
        }

        public void SetEvents(List<CameraRecord> events)
        {
            items = events;
            UpdateScroll();
            Invalidate();
        }

        private void UpdateScroll()
        {
            int visible = Math.Max(1, Height / Row);
            scroll.Maximum = Math.Max(0, items.Count - 1);
            scroll.LargeChange = visible;
            scroll.Visible = items.Count > visible;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); UpdateScroll(); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!scroll.Visible) return;
            scroll.Value = Math.Max(0, Math.Min(scroll.Maximum - scroll.LargeChange + 1, scroll.Value - Math.Sign(e.Delta) * 2));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = Index(e.Location);
            if (index != hover) { hover = index; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = -1; Invalidate(); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int index = Index(e.Location);
            if (index >= 0 && workspace.ShowEvent != null) workspace.ShowEvent(items[index].CameraId, items[index].Record.Id);
        }

        private int Index(Point p)
        {
            int index = (scroll.Visible ? scroll.Value : 0) + p.Y / Row;
            return p.X < Width - (scroll.Visible ? scroll.Width : 0) && index >= 0 && index < items.Count ? index : -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (items.Count == 0)
            {
                TextRenderer.DrawText(g, "Noch keine Ereignisse.", Theme.Body, new Point(6, 6), Theme.MutedText);
                return;
            }
            int first = scroll.Visible ? scroll.Value : 0;
            int width = Width - (scroll.Visible ? scroll.Width : 0);
            for (int i = first; i < items.Count && (i - first) * Row < Height; i++)
            {
                int y = (i - first) * Row;
                CameraRecord item = items[i];
                if (i == hover) using (Brush back = new SolidBrush(ColorTranslator.FromHtml("#F0F4FA")))
                    g.FillRectangle(back, 0, y, width, Row - 2);
                Image image = thumbnails.Get(item.Record.ImagePath);
                if (image != null) ImageTools.DrawFitted(g, image, new Rectangle(4, y + 5, 96, 54));
                IdentityInfo info = workspace.Identities.Get(item.Record.IdentityId);
                EventCategory category = Analysis.Category(item.Record, workspace.Identities);
                string who = item.Record.Kind + (info == null ? "" : " · " + info.Name);
                TextRenderer.DrawText(g, item.Record.TimeUtc.ToLocalTime().ToString("HH:mm") + "  " + item.CameraName, Theme.Small,
                    new Rectangle(108, y + 6, width - 112, 16), Theme.SecondaryText, TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, who, Theme.Strong, new Rectangle(108, y + 22, width - 112, 18), Theme.Text, TextFormatFlags.EndEllipsis);
                string state = Analysis.CategoryText(category);
                if (state.Length > 0)
                {
                    Color color = category == EventCategory.Known ? Theme.Good : category == EventCategory.Unknown ?
                        ColorTranslator.FromHtml("#C2410C") : Theme.MutedText;
                    using (Brush dot = new SolidBrush(color)) g.FillEllipse(dot, 109, y + 46, 7, 7);
                    TextRenderer.DrawText(g, state, Theme.Small, new Point(119, y + 41), Theme.SecondaryText);
                }
                using (Pen line = new Pen(Theme.Border)) g.DrawLine(line, 4, y + Row - 1, width - 4, y + Row - 1);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) thumbnails.Dispose();
            base.Dispose(disposing);
        }
    }
}
