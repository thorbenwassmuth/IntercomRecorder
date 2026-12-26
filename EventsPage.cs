using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // All events with picture, recognition, plate, duration, arrival/departure and hints.
    internal sealed class EventsPage : UserControl
    {
        private sealed class Row
        {
            public CameraData Camera;
            public EventRecord Record;
            public string Identity = "";
            public EventCategory Category;
            public string Plate = "";
            public List<string> Hints;
        }

        private const string Prefix = "ereignisse";
        private static readonly Size ThumbnailSize = new Size(176, 99);
        private readonly Workspace workspace;
        private readonly PeriodPicker period = new PeriodPicker(2) { Compact = true, Margin = new Padding(0, 0, 4, 0) };
        private readonly ComboBox camera = Theme.Combo(150),
            kind = Theme.Combo(105, "Alle Typen", EventKinds.Person, EventKinds.Vehicle, EventKinds.Motion, EventKinds.Doorbell),
            status = Theme.Combo(135, "Alle", "bekannt", "unbekannt", "nicht zuordenbar", "zu kurz im Bild", "mit Hinweisen");
        private readonly TextBox search = new TextBox { Width = 120, Font = Theme.Body, Margin = new Padding(0, 0, 12, 0) };
        private readonly ListView list = new ListView();
        private readonly PictureBox preview = new PictureBox();
        private readonly Label details = new Label();
        private readonly Label summary = Theme.Label("", Theme.Small, Theme.SecondaryText);
        private readonly LinkLabel identityNote = new LinkLabel { AutoSize = true, Font = Theme.Small, Visible = false,
            Margin = new Padding(14, 13, 0, 0) };
        private readonly Label notice = Theme.Label("", Theme.Small, ColorTranslator.FromHtml("#0B7A0B"));
        private readonly Button openClip = Theme.Button("Clip öffnen", true), fullClip = Theme.Button("Ganze Aufnahme"),
            openSequence = Theme.Button("Verlauf"), openFolder = Theme.Button("Ordner"), assign = Theme.Button("Zuordnen …");
        private readonly ThumbnailCache thumbnails = new ThumbnailCache(ThumbnailSize);
        private readonly Timer refreshTimer = new Timer { Interval = 3000 }, noticeTimer = new Timer { Interval = 12000 };
        private List<Row> rows = new List<Row>();
        // Loaded when the page is shown for the first time.
        private volatile bool dirty = true;
        private bool loading, cutting;
        // Only the events of this person or vehicle (from "Ereignisse anzeigen" in the analysis).
        private string identityFilter;

        public EventsPage(Workspace workspace)
        {
            this.workspace = workspace;
            BackColor = Theme.Page;
            Dock = DockStyle.Fill;
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                Padding = new Padding(24, 18, 12, 8), BackColor = Theme.Page };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);
            FlowLayoutPanel header = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            header.Controls.Add(Theme.Label("Ereignisse", Theme.Heading));
            summary.Margin = new Padding(14, 13, 0, 0);
            header.Controls.Add(summary);
            identityNote.LinkClicked += delegate { identityFilter = null; Reload(); };
            header.Controls.Add(identityNote);
            notice.Margin = new Padding(14, 13, 0, 0);
            header.Controls.Add(notice);
            noticeTimer.Tick += delegate { noticeTimer.Stop(); notice.Text = ""; };
            root.Controls.Add(header, 0, 0);

            Card filterCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(14, 14, 14, 10) };
            FlowLayoutPanel filters = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.Card };
            AddFilter(filters, "Kamera", camera);
            AddFilter(filters, "Zeitraum", period);
            AddFilter(filters, "Typ", kind);
            AddFilter(filters, "Status", status);
            AddFilter(filters, "Suche", search);
            Button export = Theme.Button("CSV exportieren …");
            export.Click += delegate { Export(); };
            filters.Controls.Add(export);
            filterCard.Controls.Add(filters);
            root.Controls.Add(filterCard, 0, 1);

            TableLayoutPanel body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 380));
            Card listCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(2, 8, 2, 2) };
            Theme.StyleList(list);
            list.Dock = DockStyle.Fill;
            list.MultiSelect = true;
            list.VirtualMode = true;
            list.OwnerDraw = true;
            list.SmallImageList = new ImageList { ImageSize = new Size(1, ThumbnailSize.Height + 8) };
            foreach (string column in new[] { "Bild|" + (ThumbnailSize.Width + 10), "Zeit|134", "Kamera|90", "Typ|74", "Erkannt als|120",
                "Status|104", "Hinweise|200", "Kennzeichen|90", "Dauer|60", "Ankunft / Abfahrt|140" })
                list.Columns.Add(column.Split('|')[0], Int32.Parse(column.Split('|')[1]));
            list.RetrieveVirtualItem += RetrieveItem;
            list.DrawColumnHeader += delegate(object s, DrawListViewColumnHeaderEventArgs e) { DrawHeader(e); };
            list.DrawItem += delegate(object s, DrawListViewItemEventArgs e) { e.DrawDefault = false; };
            list.DrawSubItem += DrawSubItem;
            list.SelectedIndexChanged += delegate { ShowSelection(); };
            // Selecting a range with Shift in virtual mode raises only this event.
            list.VirtualItemsSelectionRangeChanged += delegate { ShowSelection(); };
            list.DoubleClick += delegate { OpenClip(false); };
            list.ContextMenuStrip = Menu();
            listCard.Controls.Add(list);
            body.Controls.Add(listCard, 0, 0);

            Card side = new Card("Einzelheiten") { Dock = DockStyle.Fill };
            TableLayoutPanel sideLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Card };
            sideLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 210));
            sideLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sideLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            preview.Dock = DockStyle.Fill;
            preview.SizeMode = PictureBoxSizeMode.Zoom;
            preview.BackColor = Theme.VideoBack;
            sideLayout.Controls.Add(preview, 0, 0);
            details.Dock = DockStyle.Fill;
            details.Font = Theme.Body;
            details.ForeColor = Theme.Text;
            details.Padding = new Padding(0, 10, 0, 0);
            sideLayout.Controls.Add(details, 0, 1);
            FlowLayoutPanel buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, BackColor = Theme.Card };
            foreach (Button b in new[] { openClip, fullClip, openSequence, openFolder, assign }) b.Margin = new Padding(0, 0, 8, 8);
            openClip.Click += delegate { OpenClip(false); };
            fullClip.Click += delegate { OpenClip(true); };
            openSequence.Click += delegate { OpenSequence(); };
            openFolder.Click += delegate { OpenArchiveFolder(); };
            assign.Click += delegate { AssignSelected(); };
            buttons.Controls.AddRange(new Control[] { openClip, fullClip, openSequence, openFolder, assign });
            preview.Cursor = Cursors.Hand;
            preview.DoubleClick += delegate { OpenSequence(); };
            sideLayout.Controls.Add(buttons, 0, 2);
            side.Controls.Add(sideLayout);
            body.Controls.Add(side, 1, 0);
            root.Controls.Add(body, 0, 2);

            RestoreFilters();
            foreach (ComboBox box in new[] { camera, kind, status })
                box.SelectedIndexChanged += delegate { if (!loading) { RememberFilters(); Reload(); } };
            period.Changed += delegate { if (!loading) { RememberFilters(); Reload(); } };
            search.TextChanged += delegate { if (!loading) Reload(); };
            workspace.DataChanged += MarkDirty;
            workspace.Identities.Changed += MarkDirty;
            refreshTimer.Tick += delegate { if (dirty && Visible) Reload(); };
            refreshTimer.Start();
            VisibleChanged += delegate { if (Visible && dirty) Reload(); };
            ShowSelection();
        }

        private void MarkDirty() { dirty = true; }

        private static void AddFilter(FlowLayoutPanel panel, string label, Control control)
        {
            Label caption = Theme.Label(label, Theme.Small, Theme.SecondaryText);
            caption.Margin = new Padding(0, 9, 6, 0);
            panel.Controls.Add(caption);
            panel.Controls.Add(control);
        }

        private ContextMenuStrip Menu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Zuordnen …", null, delegate { AssignSelected(); });
            menu.Items.Add("Clip öffnen", null, delegate { OpenClip(false); });
            menu.Items.Add("Ganze Aufnahme öffnen", null, delegate { OpenClip(true); });
            menu.Items.Add("Verlauf", null, delegate { OpenSequence(); });
            menu.Items.Add("Archivordner öffnen", null, delegate { OpenArchiveFolder(); });
            ToolStripItem same = menu.Items.Add("Alle Ereignisse dieser Person / dieses Fahrzeugs", null, delegate
            {
                Row row = SelectedRow;
                string id = row == null ? null : workspace.Identities.Resolve(row.Record.IdentityId);
                if (id != null) ShowIdentity(id);
            });
            menu.Opening += delegate
            {
                Row row = SelectedRow;
                same.Enabled = row != null && workspace.Identities.Resolve(row.Record.IdentityId) != null;
            };
            return menu;
        }

        // ---- remembered filters ----------------------------------------------

        private void RestoreFilters()
        {
            loading = true;
            ViewSettings view = workspace.View;
            if (view != null)
            {
                view.Restore(period, Prefix, 2);
                kind.SelectedIndex = Clamp(view.GetInt(Prefix + ".typ", 0), kind);
                status.SelectedIndex = Clamp(view.GetInt(Prefix + ".status", 0), status);
            }
            loading = false;
            FillCameras();
        }

        private static int Clamp(int index, ComboBox box) { return Math.Max(0, Math.Min(box.Items.Count - 1, index)); }

        private void RememberFilters()
        {
            ViewSettings view = workspace.View;
            if (view == null) return;
            CameraConfig only = camera.SelectedItem as CameraConfig;
            view.Set(Prefix + ".kamera", only == null ? "" : only.Id);
            view.Remember(period, Prefix);
            view.Set(Prefix + ".typ", kind.SelectedIndex);
            view.Set(Prefix + ".status", status.SelectedIndex);
        }

        public void FillCameras()
        {
            loading = true;
            CameraConfig previous = camera.SelectedItem as CameraConfig;
            string wanted = previous != null ? previous.Id : camera.SelectedItem == null && workspace.View != null
                ? workspace.View.Get(Prefix + ".kamera", "") : "";
            camera.Items.Clear();
            camera.Items.Add("Alle Kameras");
            foreach (CameraData c in workspace.Cameras()) camera.Items.Add(c.Camera);
            camera.SelectedItem = camera.Items.Cast<object>().FirstOrDefault(i => i is CameraConfig && ((CameraConfig)i).Id == wanted)
                ?? "Alle Kameras";
            loading = false;
        }

        // ---- navigation from other pages ---------------------------------------

        // Shows one event, also when it is outside the current filters; without an event
        // id the events of the camera of the last seven days.
        public void Select(string cameraId, string eventId)
        {
            loading = true;
            object item = camera.Items.Cast<object>().FirstOrDefault(i => i is CameraConfig && ((CameraConfig)i).Id == cameraId);
            camera.SelectedItem = eventId == null && item != null ? item : "Alle Kameras";
            period.Preset = eventId == null ? 2 : 3;
            kind.SelectedIndex = 0;
            status.SelectedIndex = 0;
            search.Text = "";
            identityFilter = null;
            loading = false;
            Reload();
            if (eventId == null) return;
            int index = rows.FindIndex(r => r.Record.Id == eventId);
            if (index < 0) return;
            list.SelectedIndices.Clear();
            list.SelectedIndices.Add(index);
            list.EnsureVisible(index);
            ShowSelection();
        }

        // All stored events of one person or vehicle.
        public void ShowIdentity(string identityId)
        {
            loading = true;
            camera.SelectedItem = "Alle Kameras";
            period.Preset = 3;
            kind.SelectedIndex = 0;
            status.SelectedIndex = 0;
            search.Text = "";
            identityFilter = workspace.Identities.Resolve(identityId);
            loading = false;
            list.SelectedIndices.Clear();
            Reload();
        }

        // ---- list ---------------------------------------------------------------

        public void Reload()
        {
            dirty = false;
            HashSet<string> selectedIds = new HashSet<string>(SelectedRows.Select(r => r.Record.Id));
            string firstId = SelectedRow == null ? null : SelectedRow.Record.Id;
            DateTime now = DateTime.UtcNow;
            Period range = period.Current;
            CameraConfig only = camera.SelectedItem as CameraConfig;
            string text = search.Text.Trim();
            string plateText = VehicleRecognition.NormalizePlate(text);
            IdentityInfo filterInfo = workspace.Identities.Get(identityFilter);
            List<Row> result = new List<Row>();
            foreach (CameraData c in workspace.Cameras())
            {
                if (only != null && c.Camera.Id != only.Id) continue;
                foreach (EventRecord r in c.Analytics.Events.Query(range.FromUtc, range.ToUtc))
                {
                    if (kind.SelectedIndex > 0 && r.Kind != (string)kind.SelectedItem) continue;
                    if (identityFilter != null && workspace.Identities.Resolve(r.IdentityId) != identityFilter) continue;
                    Row row = new Row { Camera = c, Record = r, Category = Analysis.Category(r, workspace.Identities),
                        Plate = Analysis.Plate(r, workspace.Identities) };
                    IdentityInfo info = workspace.Identities.Get(r.IdentityId);
                    if (info != null) row.Identity = info.Name;
                    row.Hints = Insights.Hints(r, c, workspace.Identities, now).Where(h => h != "Klingel").ToList();
                    if (r.Manual) row.Hints.Insert(0, "von Hand zugeordnet");
                    if (status.SelectedIndex == 5 && row.Hints.Count(h => h != "von Hand zugeordnet") == 0) continue;
                    if (status.SelectedIndex > 0 && status.SelectedIndex < 5 &&
                        Analysis.CategoryText(row.Category) != (string)status.SelectedItem) continue;
                    if (text.Length > 0 && row.Identity.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                        (plateText.Length == 0 || !row.Plate.Contains(plateText)) &&
                        c.Camera.Name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                    result.Add(row);
                }
            }
            rows = result.OrderByDescending(r => r.Record.TimeUtc).ToList();
            list.VirtualListSize = rows.Count;
            list.Invalidate();
            // The marked events stay marked, also when new events arrive meanwhile.
            list.SelectedIndices.Clear();
            int first = firstId == null ? -1 : rows.FindIndex(r => r.Record.Id == firstId);
            if (first >= 0) list.SelectedIndices.Add(first);
            for (int i = 0; i < rows.Count; i++)
                if (i != first && selectedIds.Contains(rows[i].Record.Id)) list.SelectedIndices.Add(i);
            ShowSelection();
            identityNote.Visible = identityFilter != null;
            if (identityFilter != null)
            {
                identityNote.Text = "Nur „" + (filterInfo == null ? "?" : filterInfo.Name) + "“ – alle zeigen";
                identityNote.LinkArea = new LinkArea(identityNote.Text.Length - 11, 11);
            }
            summary.Text = rows.Count + " Ereignisse · " + rows.Count(r => r.Record.Kind == EventKinds.Person) + " Personen · " +
                rows.Count(r => r.Record.Kind == EventKinds.Vehicle) + " Fahrzeuge · " +
                rows.Count(r => r.Record.Kind == EventKinds.Doorbell) + "× Klingel · " +
                rows.Count(r => r.Hints.Any(h => h != "von Hand zugeordnet")) + " mit Hinweisen";
        }

        private Row SelectedRow
        {
            get
            {
                if (list.SelectedIndices.Count == 0) return null;
                int index = list.SelectedIndices[0];
                return index >= 0 && index < rows.Count ? rows[index] : null;
            }
        }

        private List<Row> SelectedRows
        {
            get { return list.SelectedIndices.Cast<int>().Where(i => i >= 0 && i < rows.Count).Select(i => rows[i]).ToList(); }
        }

        private static string Movement(EventRecord r)
        {
            List<string> parts = new List<string>();
            if (r.HasArrival) parts.Add("Ankunft " + r.ArrivalUtc.ToLocalTime().ToString("HH:mm"));
            if (r.HasDeparture) parts.Add("Abfahrt " + r.DepartureUtc.ToLocalTime().ToString("HH:mm"));
            return String.Join(" / ", parts);
        }

        private void RetrieveItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            if (e.ItemIndex < 0 || e.ItemIndex >= rows.Count)
            { e.Item = new ListViewItem(Enumerable.Repeat("", 10).ToArray()); return; }
            Row row = rows[e.ItemIndex];
            EventRecord r = row.Record;
            e.Item = new ListViewItem(new[] { "", Format.Local(r.TimeUtc), row.Camera.Camera.Name, r.Kind,
                row.Identity, Analysis.CategoryText(row.Category), String.Join("; ", row.Hints), row.Plate,
                r.Finished ? Format.Duration(r.DurationSeconds) : "läuft", Movement(r) });
        }

        private void DrawHeader(DrawListViewColumnHeaderEventArgs e)
        {
            using (Brush back = new SolidBrush(Theme.Card)) e.Graphics.FillRectangle(back, e.Bounds);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, Theme.Small, Rectangle.Inflate(e.Bounds, -6, 0), Theme.SecondaryText,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            using (Pen line = new Pen(Theme.Border)) e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        }

        private void DrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            // In virtual mode the reported item state is unreliable; ask the list itself.
            bool selected = list.SelectedIndices.Contains(e.ItemIndex);
            using (Brush brush = new SolidBrush(selected ? Theme.AccentLight : Theme.Card)) e.Graphics.FillRectangle(brush, e.Bounds);
            using (Pen line = new Pen(ColorTranslator.FromHtml("#EEF0F2")))
                e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            if (e.ItemIndex < 0 || e.ItemIndex >= rows.Count) return;
            Row row = rows[e.ItemIndex];
            if (e.ColumnIndex == 0)
            {
                Image image = thumbnails.Get(row.Record.ImagePath);
                if (image != null) ImageTools.DrawFitted(e.Graphics, image, Rectangle.Inflate(e.Bounds, -5, -4));
                return;
            }
            Color color = Theme.Text;
            Font font = Theme.Body;
            if (e.ColumnIndex == 5)
            {
                // Status with a colored dot; the text carries the meaning, the color only supports it.
                Color dot = row.Category == EventCategory.Known ? Theme.Good : row.Category == EventCategory.Unknown ?
                    ColorTranslator.FromHtml("#C2410C") : Theme.Neutral;
                if (e.SubItem.Text.Length > 0)
                    using (Brush b = new SolidBrush(dot)) e.Graphics.FillEllipse(b, e.Bounds.X + 6, e.Bounds.Y + e.Bounds.Height / 2 - 4, 8, 8);
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, font, new Rectangle(e.Bounds.X + 18, e.Bounds.Y, e.Bounds.Width - 20, e.Bounds.Height),
                    color, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                return;
            }
            if (e.ColumnIndex == 6) { color = ColorTranslator.FromHtml("#9A3412"); font = Theme.Small; }
            if (e.ColumnIndex == 1) font = Theme.Strong;
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, font, Rectangle.Inflate(e.Bounds, -6, 0), color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                (e.ColumnIndex == 6 ? TextFormatFlags.WordBreak : 0));
        }

        private void ShowSelection()
        {
            List<Row> selectedRows = SelectedRows;
            Row row = selectedRows.FirstOrDefault();
            Image old = preview.Image;
            preview.Image = null;
            string archived = row == null ? null : ArchiveFolder(row);
            if (row != null)
            {
                // The large detection picture of the archive; the small event picture otherwise.
                string large = archived == null ? null : Path.Combine(archived, "bild.jpg");
                preview.Image = ImageTools.LoadFile(large != null && File.Exists(large) ? large : row.Record.ImagePath);
            }
            if (old != null) old.Dispose();
            bool one = selectedRows.Count == 1;
            openClip.Enabled = one && !cutting;
            fullClip.Enabled = one && !cutting;
            openSequence.Enabled = one && archived != null && File.Exists(Path.Combine(archived, "verlauf.jpg"));
            openFolder.Enabled = one && archived != null;
            assign.Enabled = selectedRows.Count > 0 && (selectedRows.All(x => x.Record.Kind == EventKinds.Person) ||
                selectedRows.All(x => x.Record.Kind == EventKinds.Vehicle));
            if (row == null)
            {
                details.Text = "Ein Ereignis auswählen, um Bild und Einzelheiten zu sehen.\n\nMit Strg+Klick oder Umschalt+Klick " +
                    "lassen sich mehrere Ereignisse derselben Person bzw. desselben Fahrzeugs markieren und gemeinsam zuordnen.";
                return;
            }
            EventRecord r = row.Record;
            List<string> lines = new List<string>();
            if (!one) lines.Add(selectedRows.Count + " Ereignisse markiert – gezeigt wird das erste.\n");
            lines.Add(r.Kind + " · " + row.Camera.Camera.Name);
            lines.Add(Format.Local(r.TimeUtc));
            if (r.DurationSeconds > 0) lines.Add((r.Kind == EventKinds.Person ? "Verweildauer: " : "Dauer: ") + Format.Duration(r.DurationSeconds));
            if (row.Identity.Length > 0) lines.Add("Erkannt als: " + row.Identity + (r.Manual ? " (von Hand zugeordnet)" : ""));
            string category = Analysis.CategoryText(row.Category);
            if (category.Length > 0) lines.Add("Status: " + category);
            if (row.Plate.Length > 0) lines.Add("Kennzeichen: " + row.Plate);
            string movement = Movement(r);
            if (movement.Length > 0) lines.Add(movement);
            List<string> hints = row.Hints.Where(h => h != "von Hand zugeordnet").ToList();
            if (hints.Count > 0) lines.Add("\nHinweise:\n• " + String.Join("\n• ", hints));
            if (assign.Enabled && row.Category != EventCategory.Known)
                lines.Add("\n„Zuordnen …“ sagt der Erkennung, wer bzw. welches Fahrzeug das ist.");
            details.Text = String.Join("\n", lines);
        }

        private string ArchiveFolder(Row row)
        {
            if (workspace.Archive == null || !workspace.Archive.Enabled) return null;
            string folder = workspace.Archive.EventFolder(row.Camera, row.Record);
            return Directory.Exists(folder) ? folder : null;
        }

        private void ShowNotice(string text)
        {
            notice.Text = text;
            noticeTimer.Stop();
            noticeTimer.Start();
        }

        // ---- clips ---------------------------------------------------------------

        // Clip: the exact part of the recording with the event (five seconds before until
        // five seconds after). Whole recording: the recorded file the event is in.
        private void OpenClip(bool whole)
        {
            Row row = SelectedRow;
            if (row == null || cutting) return;
            string ffmpeg = AppPaths.ProgramFile("ffmpeg.exe");
            ClipMatch clip;
            Cursor = Cursors.WaitCursor;
            try { clip = ClipLocator.Find(row.Camera.Camera, row.Camera.Analytics.Events, row.Record.TimeUtc, ffmpeg); }
            finally { Cursor = Cursors.Default; }
            if (clip != null && clip.InProgress)
            {
                MessageBox.Show(this, "Die Aufnahme mit diesem Ereignis läuft noch. Der Clip lässt sich öffnen, sobald sie " +
                    "abgeschlossen ist (nach der eingestellten Nachlaufzeit).", "Clip öffnen");
                return;
            }
            string folder = ArchiveFolder(row);
            string archivedClip = folder == null ? null : Path.Combine(folder, "clip.mp4");
            if (clip == null)
            {
                if (archivedClip != null && File.Exists(archivedClip)) { ClipLocator.Open(this, archivedClip); return; }
                MessageBox.Show(this, "Zu diesem Ereignis wurde keine Aufnahme gefunden. Möglicherweise lief keine Aufnahme, " +
                    "oder der Clip ist bereits gelöscht.", "Clip öffnen");
                return;
            }
            string at = TimeSpan.FromSeconds(Math.Max(0, Math.Round(clip.Offset(row.Record.TimeUtc)))).ToString(@"m\:ss");
            if (whole)
            {
                ClipLocator.Open(this, clip.Path);
                ShowNotice(Path.GetFileName(clip.Path) + ": das Ereignis beginnt bei " + at + (clip.Estimated ? " (ungefähr)" : "") + ".");
                return;
            }
            cutting = true;
            ShowSelection();
            ShowNotice("Ausschnitt wird erstellt …");
            EventRecord record = row.Record;
            string target = Path.Combine(AppPaths.DataRoot, "ausschnitte");
            Task<string> work = Task.Run(() => ClipLocator.Excerpt(ffmpeg, clip, record, target));
            work.ContinueWith(t =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke((MethodInvoker)delegate
                {
                    cutting = false;
                    ShowSelection();
                    if (t.Exception == null && t.Result != null)
                    {
                        ShowNotice("");
                        ClipLocator.Open(this, t.Result);
                        return;
                    }
                    // Without a cut excerpt the whole recording opens, with the position of the event.
                    ClipLocator.Open(this, clip.Path);
                    ShowNotice("Ausschnitt nicht möglich – ganze Aufnahme geöffnet, das Ereignis beginnt bei " + at + ".");
                });
            }, TaskScheduler.Default);
        }

        private void OpenSequence()
        {
            Row row = SelectedRow;
            string folder = row == null ? null : ArchiveFolder(row);
            if (folder != null && File.Exists(Path.Combine(folder, "verlauf.jpg"))) ClipLocator.Open(this, Path.Combine(folder, "verlauf.jpg"));
        }

        private void OpenArchiveFolder()
        {
            Row row = SelectedRow;
            string folder = row == null ? null : ArchiveFolder(row);
            if (folder != null) ClipLocator.Open(this, folder);
        }

        // ---- assignment -------------------------------------------------------

        private void AssignSelected()
        {
            List<Row> selectedRows = SelectedRows;
            if (selectedRows.Count == 0) return;
            if (!selectedRows.All(r => r.Record.Kind == EventKinds.Person) && !selectedRows.All(r => r.Record.Kind == EventKinds.Vehicle))
            {
                MessageBox.Show(this, "Bitte nur Personen oder nur Fahrzeuge markieren.", "Zuordnen");
                return;
            }
            List<EventRef> refs = selectedRows.Select(r => new EventRef { Camera = r.Camera, Record = r.Record }).ToList();
            using (AssignDialog dialog = new AssignDialog(workspace, refs))
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                Cursor = Cursors.WaitCursor;
                try
                {
                    AssignResult result = Learning.Assign(workspace, refs, dialog.TargetId, dialog.NewName, dialog.WithOthers);
                    ShowNotice(result.TargetName == null
                        ? "Zuordnung entfernt (" + refs.Count + (refs.Count == 1 ? " Ereignis)." : " Ereignisse).")
                        : "„" + result.TargetName + "“: jetzt " + result.Assigned + " Ereignisse" +
                          (result.Rechecked > 0 ? ", davon " + result.Rechecked + " danach automatisch erkannt" : "") + ".");
                }
                catch (InvalidOperationException ex) { MessageBox.Show(this, ex.Message, "Zuordnen"); }
                catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, "Zuordnen"); }
                finally { Cursor = Cursors.Default; }
            }
            Reload();
        }

        private void Export()
        {
            Csv.Save(this, "Ereignisse_" + DateTime.Now.ToString("yyyy-MM-dd") + ".csv",
                new[] { "Zeit", "Kamera", "Typ", "Erkannt als", "Status", "Kennzeichen", "Dauer (s)", "Ankunft", "Abfahrt", "Hinweise" },
                rows.Select(r => new[] { Format.Local(r.Record.TimeUtc), r.Camera.Camera.Name, r.Record.Kind, r.Identity,
                    Analysis.CategoryText(r.Category), r.Plate, r.Record.DurationSeconds.ToString("0.0", ChartColors.German),
                    r.Record.HasArrival ? Format.Local(r.Record.ArrivalUtc) : "",
                    r.Record.HasDeparture ? Format.Local(r.Record.DepartureUtc) : "", String.Join("; ", r.Hints) }));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                refreshTimer.Dispose();
                noticeTimer.Dispose();
                workspace.DataChanged -= MarkDirty;
                workspace.Identities.Changed -= MarkDirty;
                thumbnails.Dispose();
                if (preview.Image != null) preview.Image.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
