using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // All evaluations on one page: activity (heatmap, persons and vehicles per day), dwell
    // time, learned persons and vehicles, arrivals and departures, plate log book.
    internal sealed class AnalysisPage : UserControl
    {
        private readonly Workspace workspace;
        private readonly ComboBox camera = Theme.Combo(180);
        private readonly PeriodPicker period = new PeriodPicker(3);
        private Period current;
        private readonly TabStrip tabs = new TabStrip("Aktivität", "Verweildauer", "Personen & Fahrzeuge", "Ankunft & Abfahrt", "Kennzeichen");
        private readonly Panel host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Page };
        private readonly Control[] pages = new Control[5];
        private List<CameraRecord> records = new List<CameraRecord>();
        private bool loading, dirty = true;

        // activity
        private readonly ComboBox heatKind = Theme.Combo(160, "Alle Bewegungen", "Personen", "Fahrzeuge", "Klingel"),
            heatMode = Theme.Combo(190, "Tage × Stunden", "Wochentage (Ø je Stunde)");
        private readonly HeatmapChart heatmap = new HeatmapChart { Dock = DockStyle.Fill };
        private readonly Card heatCard = new Card("Heatmap") { Dock = DockStyle.Fill };
        private readonly ColumnChart personsChart = new ColumnChart { Dock = DockStyle.Fill, Title = "Personen je Tag" };
        private readonly ColumnChart vehiclesChart = new ColumnChart { Dock = DockStyle.Fill, Title = "Fahrzeuge je Tag" };
        // dwell
        private readonly Label[] dwellValues = new Label[3], dwellNotes = new Label[3];
        private readonly ColumnChart dwellChart = new ColumnChart { Dock = DockStyle.Fill,
            Title = "Ø Verweildauer von Personen je Tag (gespeicherte " + EventStore.HistoryDays + " Tage)" };
        private readonly ListView longest = new ListView();
        // persons and vehicles
        private readonly BarListChart topPersons = new BarListChart { Dock = DockStyle.Fill, Title = "Häufigste Personen" };
        private readonly BarListChart topVehicles = new BarListChart { Dock = DockStyle.Fill, Title = "Häufigste Fahrzeuge" };
        private readonly ListView people = new ListView();
        private readonly ComboBox peopleKind = Theme.Combo(120, "Alle", "Personen", "Fahrzeuge"),
            peopleStatus = Theme.Combo(120, "Alle", "bekannt", "unbekannt");
        private readonly ThumbnailCache samples = new ThumbnailCache(new Size(56, 56));
        // arrivals
        private readonly ListView visits = new ListView();
        private readonly TypicalTimesChart typicalChart = new TypicalTimesChart { Dock = DockStyle.Top };
        private List<TypicalTimesRow> typicalRows = new List<TypicalTimesRow>();
        private readonly CheckBox knownOnly = new CheckBox { Text = "Nur bekannte Fahrzeuge", Checked = true, AutoSize = true,
            Font = Theme.Body, Margin = new Padding(0, 6, 16, 0) };
        private List<VisitRow> visitRows = new List<VisitRow>();
        // plates
        private readonly ListView plates = new ListView(), sightings = new ListView();
        private readonly TextBox plateSearch = new TextBox { Width = 160, Font = Theme.Body, Margin = new Padding(0, 2, 12, 0) };
        private List<PlateRow> plateRows = new List<PlateRow>();

        public AnalysisPage(Workspace workspace)
        {
            this.workspace = workspace;
            BackColor = Theme.Page;
            Dock = DockStyle.Fill;
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                Padding = new Padding(24, 18, 12, 8), BackColor = Theme.Page };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);
            FlowLayoutPanel header = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            header.Controls.Add(Theme.Label("Auswertung", Theme.Heading));
            Label c1 = Theme.Label("Kamera", Theme.Small, Theme.SecondaryText); c1.Margin = new Padding(24, 13, 6, 0);
            header.Controls.Add(c1);
            camera.Margin = new Padding(0, 9, 12, 0);
            header.Controls.Add(camera);
            Label c2 = Theme.Label("Zeitraum", Theme.Small, Theme.SecondaryText); c2.Margin = new Padding(0, 13, 6, 0);
            header.Controls.Add(c2);
            period.Margin = new Padding(0, 9, 12, 0);
            header.Controls.Add(period);
            root.Controls.Add(header, 0, 0);
            tabs.Dock = DockStyle.Fill;
            root.Controls.Add(tabs, 0, 1);
            root.Controls.Add(host, 0, 2);
            pages[0] = ActivityTab();
            pages[1] = DwellTab();
            pages[2] = PeopleTab();
            pages[3] = VisitsTab();
            pages[4] = PlatesTab();
            foreach (Control page in pages) { page.Dock = DockStyle.Fill; page.Visible = false; host.Controls.Add(page); }
            pages[0].Visible = true;
            tabs.SelectedChanged += index =>
            {
                for (int i = 0; i < pages.Length; i++) pages[i].Visible = i == index;
                if (!loading) Remember();
            };
            Restore();
            FillCameras();
            camera.SelectedIndexChanged += delegate { if (!loading) { Remember(); Reload(); } };
            period.Changed += delegate { if (!loading) { Remember(); Reload(); } };
            workspace.DataChanged += delegate { dirty = true; };
            VisibleChanged += delegate { if (Visible && dirty) Reload(); };
        }

        // ---- remembered filters ----------------------------------------------

        private const string Prefix = "auswertung";

        private void Restore()
        {
            ViewSettings view = workspace.View;
            if (view == null) return;
            loading = true;
            view.Restore(period, Prefix, 3);
            heatKind.SelectedIndex = Clamp(view.GetInt(Prefix + ".heatmap.art", 0), heatKind);
            heatMode.SelectedIndex = Clamp(view.GetInt(Prefix + ".heatmap.darstellung", 0), heatMode);
            peopleKind.SelectedIndex = Clamp(view.GetInt(Prefix + ".personen.art", 0), peopleKind);
            peopleStatus.SelectedIndex = Clamp(view.GetInt(Prefix + ".personen.status", 0), peopleStatus);
            knownOnly.Checked = view.GetBool(Prefix + ".nurbekannte", true);
            tabs.Selected = Math.Max(0, Math.Min(pages.Length - 1, view.GetInt(Prefix + ".reiter", 0)));
            loading = false;
        }

        private static int Clamp(int index, ComboBox box) { return Math.Max(0, Math.Min(box.Items.Count - 1, index)); }

        private void Remember()
        {
            ViewSettings view = workspace.View;
            if (view == null) return;
            CameraConfig only = camera.SelectedItem as CameraConfig;
            view.Set(Prefix + ".kamera", only == null ? "" : only.Id);
            view.Remember(period, Prefix);
            view.Set(Prefix + ".reiter", tabs.Selected);
            view.Set(Prefix + ".heatmap.art", heatKind.SelectedIndex);
            view.Set(Prefix + ".heatmap.darstellung", heatMode.SelectedIndex);
            view.Set(Prefix + ".personen.art", peopleKind.SelectedIndex);
            view.Set(Prefix + ".personen.status", peopleStatus.SelectedIndex);
            view.Set(Prefix + ".nurbekannte", knownOnly.Checked);
        }

        // Navigation from another page (e.g. a status light): shown, but not remembered.
        public void ShowTab(int index, string cameraId)
        {
            loading = true;
            if (cameraId != null)
            {
                object item = camera.Items.Cast<object>().FirstOrDefault(i => i is CameraConfig && ((CameraConfig)i).Id == cameraId);
                if (item != null) camera.SelectedItem = item;
            }
            tabs.Selected = index;
            loading = false;
            Reload();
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
            dirty = true;
        }

        private List<CameraData> Selected
        {
            get
            {
                CameraConfig only = camera.SelectedItem as CameraConfig;
                return workspace.Cameras().Where(c => only == null || c.Camera.Id == only.Id).ToList();
            }
        }

        // ---- layout helpers -----------------------------------------------

        private static TableLayoutPanel Grid(int columns, int rows)
        {
            TableLayoutPanel grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = columns, RowCount = rows,
                BackColor = Theme.Page, Padding = new Padding(0, 12, 0, 0) };
            return grid;
        }

        private static Card Wrap(string title, Control content, Padding? padding = null)
        {
            Card card = new Card(title) { Dock = DockStyle.Fill };
            if (padding.HasValue) card.Padding = padding.Value;
            content.Dock = DockStyle.Fill;
            card.Controls.Add(content);
            return card;
        }

        private static void Columns(ListView view, params string[] columns)
        {
            Theme.StyleList(view);
            view.Dock = DockStyle.Fill;
            view.MultiSelect = false;
            foreach (string column in columns) view.Columns.Add(column.Split('|')[0], Int32.Parse(column.Split('|')[1]));
        }

        private static FlowLayoutPanel Bar(params Control[] controls)
        {
            FlowLayoutPanel bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, WrapContents = false, BackColor = Theme.Card };
            foreach (Control c in controls) bar.Controls.Add(c);
            return bar;
        }

        private static Label Caption(string text)
        {
            Label label = Theme.Label(text, Theme.Small, Theme.SecondaryText);
            label.Margin = new Padding(0, 6, 6, 0);
            return label;
        }

        // ---- tabs ------------------------------------------------------------

        private Control ActivityTab()
        {
            TableLayoutPanel grid = Grid(2, 2);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
            Card heat = heatCard;
            Panel inner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
            inner.Controls.Add(heatmap);
            inner.Controls.Add(Bar(Caption("Ereignisse"), heatKind, Caption("Darstellung"), heatMode,
                Theme.Label("Schraffiert: keine Videobilder in dieser Stunde", Theme.Small, Theme.MutedText)));
            heat.Controls.Add(inner);
            heatKind.SelectedIndexChanged += delegate { if (!loading) Remember(); ShowHeatmap(); };
            heatMode.SelectedIndexChanged += delegate { if (!loading) Remember(); ShowHeatmap(); };
            grid.Controls.Add(heat, 0, 0);
            grid.SetColumnSpan(heat, 2);
            grid.Controls.Add(Wrap(null, personsChart, new Padding(6)), 0, 1);
            grid.Controls.Add(Wrap(null, vehiclesChart, new Padding(6)), 1, 1);
            return grid;
        }

        private Control DwellTab()
        {
            TableLayoutPanel grid = Grid(3, 3);
            for (int i = 0; i < 3; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 124));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            string[] titles = { "Ø im gewählten Zeitraum", "Ø übrige Tage (bis " + EventStore.HistoryDays + " Tage zurück)", "Abweichung" };
            for (int i = 0; i < 3; i++)
            {
                Card card = new Card { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 16, 10) };
                FlowLayoutPanel stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                    WrapContents = false, BackColor = Theme.Card };
                stack.Controls.Add(Caption(titles[i]));
                dwellValues[i] = Theme.Label("–", Theme.Value);
                dwellNotes[i] = Theme.Label("", Theme.Small, Theme.MutedText);
                stack.Controls.Add(dwellValues[i]);
                stack.Controls.Add(dwellNotes[i]);
                card.Controls.Add(stack);
                grid.Controls.Add(card, i, 0);
            }
            Card chart = Wrap(null, dwellChart, new Padding(6));
            grid.Controls.Add(chart, 0, 1);
            grid.SetColumnSpan(chart, 3);
            Columns(longest, "Längste Aufenthalte im gewählten Zeitraum|220","Kamera|120", "Dauer|90", "Person|160", "Status|120");
            Card list = Wrap(null, longest, new Padding(2, 8, 2, 2));
            grid.Controls.Add(list, 0, 2);
            grid.SetColumnSpan(list, 3);
            return grid;
        }

        private Control PeopleTab()
        {
            TableLayoutPanel grid = Grid(2, 2);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 230));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            grid.Controls.Add(Wrap(null, topPersons, new Padding(6)), 0, 0);
            grid.Controls.Add(Wrap(null, topVehicles, new Padding(6)), 1, 0);
            Card listCard = new Card("Angelernte Personen und Fahrzeuge") { Dock = DockStyle.Fill };
            Panel inner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
            Theme.StyleList(people);
            people.Dock = DockStyle.Fill;
            people.OwnerDraw = true;
            people.MultiSelect = true;
            people.SmallImageList = new ImageList { ImageSize = new Size(1, 62) };
            foreach (string column in new[] { "Bild|72", "Name|160", "Art|80", "Status|90", "Ereignisse im Zeitraum|140",
                "Gesamt|70", "Zuerst gesehen|130", "Zuletzt gesehen|130", "Kennzeichen|100" })
                people.Columns.Add(column.Split('|')[0], Int32.Parse(column.Split('|')[1]));
            people.DrawColumnHeader += delegate(object s, DrawListViewColumnHeaderEventArgs e) { e.DrawDefault = true; };
            people.DrawItem += delegate(object s, DrawListViewItemEventArgs e) { e.DrawDefault = false; };
            people.DrawSubItem += DrawIdentity;
            people.DoubleClick += delegate { RenameSelected(); };
            inner.Controls.Add(people);
            Button rename = Theme.Button("Benennen …", true), unknown = Theme.Button("Als unbekannt"),
                plate = Theme.Button("Kennzeichen …"), merge = Theme.Button("Zusammenführen"), delete = Theme.Button("Löschen"),
                show = Theme.Button("Ereignisse anzeigen");
            rename.Click += delegate { RenameSelected(); };
            show.Click += delegate
            {
                IdentityInfo info = SelectedIdentities.FirstOrDefault();
                if (info != null && workspace.ShowIdentityEvents != null) workspace.ShowIdentityEvents(info.Id);
            };
            unknown.Click += delegate { foreach (IdentityInfo i in SelectedIdentities) workspace.Identities.SetKnown(i.Id, false); Reload(); };
            plate.Click += delegate { SetPlate(); };
            merge.Click += delegate { Merge(); };
            delete.Click += delegate { DeleteSelected(); };
            peopleKind.SelectedIndexChanged += delegate { if (!loading) Remember(); ShowIdentities(); };
            peopleStatus.SelectedIndexChanged += delegate { if (!loading) Remember(); ShowIdentities(); };
            FlowLayoutPanel bar = Bar(Caption("Art"), peopleKind, Caption("Status"), peopleStatus, show, rename, unknown, plate, merge, delete);
            bar.Height = 40;
            inner.Controls.Add(bar);
            Label hint = Theme.Label("Fehler korrigieren: „Ereignisse anzeigen“, falsche Ereignisse markieren und „Zuordnen …“. " +
                "Ein Name, den es schon gibt, führt beide Einträge zusammen. Unbenannte werden nach 28 Tagen ohne Sichtung vergessen.",
                Theme.Small, Theme.MutedText);
            hint.Dock = DockStyle.Bottom;
            hint.AutoSize = false;
            hint.Height = 36;
            inner.Controls.Add(hint);
            listCard.Controls.Add(inner);
            grid.Controls.Add(listCard, 0, 1);
            grid.SetColumnSpan(listCard, 2);
            return grid;
        }

        private Control VisitsTab()
        {
            TableLayoutPanel grid = Grid(1, 2);
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            Card card = new Card("Besuche") { Dock = DockStyle.Fill };
            Panel inner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
            Columns(visits, "Fahrzeug|170", "Kennzeichen|110", "Kamera|130", "Ankunft|140", "Abfahrt|140", "Anwesend|120");
            inner.Controls.Add(visits);
            Button export = Theme.Button("CSV exportieren …");
            export.Click += delegate { ExportVisits(); };
            knownOnly.CheckedChanged += delegate { if (!loading) Remember(); ShowVisits(); };
            inner.Controls.Add(Bar(knownOnly, export));
            card.Controls.Add(inner);
            grid.Controls.Add(card, 0, 0);
            Card times = new Card("Typische Zeiten je Fahrzeug – die 4 häufigsten Tageszeiten im Zeitraum, getrennt nach Mo–Fr, Samstag und Sonntag")
                { Dock = DockStyle.Fill };
            Panel timesInner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
            Panel scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = ChartColors.Surface };
            scroll.Controls.Add(typicalChart);
            timesInner.Controls.Add(scroll);
            Button exportTimes = Theme.Button("CSV exportieren …");
            exportTimes.Click += delegate { ExportTypicalTimes(); };
            timesInner.Controls.Add(Bar(Caption("Sichtung = Ankunft, Abfahrt oder Erscheinen; Sichtungen eines Fahrzeugs innerhalb " +
                "von 10 Minuten zählen einmal. Ortszeit."), exportTimes));
            times.Controls.Add(timesInner);
            grid.Controls.Add(times, 0, 1);
            return grid;
        }

        private Control PlatesTab()
        {
            TableLayoutPanel grid = Grid(1, 2);
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            Card card = new Card("Kennzeichen-Logbuch") { Dock = DockStyle.Fill };
            Panel inner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
            Columns(plates, "Kennzeichen|120", "Fahrzeug|160", "Status|100", "Sichtungen|90", "Erste Sichtung|140",
                "Letzte Sichtung|140", "Kameras|200");
            plates.SelectedIndexChanged += delegate { ShowSightings(); };
            inner.Controls.Add(plates);
            Button export = Theme.Button("CSV exportieren …");
            export.Click += delegate { ExportPlates(); };
            plateSearch.TextChanged += delegate { ShowPlates(); };
            inner.Controls.Add(Bar(Caption("Suche"), plateSearch, export,
                Theme.Label("Die Texterkennung kann sich verlesen.", Theme.Small, Theme.MutedText)));
            card.Controls.Add(inner);
            grid.Controls.Add(card, 0, 0);
            Columns(sightings, "Zeit|150", "Kamera|140", "Ankunft / Abfahrt|220", "Dauer|90");
            sightings.DoubleClick += delegate { OpenSighting(); };
            grid.Controls.Add(Wrap("Sichtungen des gewählten Kennzeichens", sightings), 0, 1);
            return grid;
        }

        // ---- data ------------------------------------------------------------

        public void Reload()
        {
            dirty = false;
            period.UpdateRange();
            current = period.Current;
            records = new List<CameraRecord>();
            foreach (CameraData c in Selected)
                foreach (EventRecord r in c.Analytics.Events.Query(current.FromUtc, current.ToUtc))
                    records.Add(new CameraRecord { CameraName = c.Camera.Name, CameraId = c.Camera.Id, Record = r });
            ShowHeatmap();
            ShowDaily();
            ShowDwell();
            ShowIdentities();
            ShowVisits();
            ShowPlates();
        }

        private void ShowHeatmap()
        {
            if (current == null) return;
            Period p = current;
            int days = p.LocalDays;
            List<DateTime> times = new List<DateTime>();
            int[,] online = new int[days, 24];
            bool first = true;
            string unit = new[] { "Bewegungen", "Personen", "Fahrzeuge", "Klingeln" }[Math.Max(0, heatKind.SelectedIndex)];
            string kind = new[] { null, EventKinds.Person, EventKinds.Vehicle, EventKinds.Doorbell }[Math.Max(0, heatKind.SelectedIndex)];
            foreach (CameraData c in Selected)
            {
                if (kind == null) times.AddRange(c.Analytics.Activity.Movements(p.FromUtc, p.ToUtc));
                else times.AddRange(c.Analytics.Events.Query(p.FromUtc, p.ToUtc).Where(e => e.Kind == kind).Select(e => e.TimeUtc));
                int[,] minutes = c.Analytics.Activity.OnlineMinutesByHour(p.FirstLocalDay, days, p.FromUtc, p.ToUtc);
                // Several cameras: an hour counts as recorded when any camera delivered video.
                for (int d = 0; d < days; d++)
                    for (int h = 0; h < 24; h++)
                        online[d, h] = first ? minutes[d, h] : Math.Max(online[d, h], minutes[d, h]);
                first = false;
            }
            if (first)
                for (int d = 0; d < days; d++)
                    for (int h = 0; h < 24; h++) online[d, h] = -1;
            heatCard.Title = "Heatmap – " + p.Text;
            heatCard.Invalidate();
            heatmap.SetData(Analysis.Heatmap(times, online, p.FirstLocalDay, days), heatMode.SelectedIndex == 1, unit);
        }

        private void ShowDaily()
        {
            if (current == null) return;
            Period p = current;
            int count = p.BucketCount;
            string[] categories = new string[count], axis = new string[count];
            for (int i = 0; i < count; i++) { categories[i] = p.BucketLabel(i, true); axis[i] = p.BucketLabel(i, false); }
            personsChart.Title = p.Hourly ? "Personen je Stunde" : "Personen je Tag";
            vehiclesChart.Title = p.Hourly ? "Fahrzeuge je Stunde" : "Fahrzeuge je Tag";
            foreach (string kind in new[] { EventKinds.Person, EventKinds.Vehicle })
            {
                double[] known = new double[count], unknown = new double[count], other = new double[count];
                foreach (CameraRecord e in records.Where(x => x.Record.Kind == kind))
                {
                    int d = p.Bucket(e.Record.TimeUtc);
                    if (d < 0) continue;
                    EventCategory category = Analysis.Category(e.Record, workspace.Identities);
                    if (category == EventCategory.Known) known[d]++;
                    else if (category == EventCategory.Unknown) unknown[d]++;
                    else other[d]++;
                }
                ColumnChart chart = kind == EventKinds.Person ? personsChart : vehiclesChart;
                chart.AxisLabels = axis;
                chart.SetData(categories, new List<ChartSeries> {
                    new ChartSeries { Name = "bekannt", Color = ChartColors.Known, Values = known },
                    new ChartSeries { Name = "unbekannt", Color = ChartColors.Unknown, Values = unknown },
                    new ChartSeries { Name = "nicht zuordenbar / zu kurz", Color = ChartColors.Unassigned, Values = other } }, null);
            }
            foreach (bool persons in new[] { true, false })
            {
                List<Tuple<string, double, string>> top = records
                    .Where(e => e.Record.Kind == (persons ? EventKinds.Person : EventKinds.Vehicle))
                    .Select(e => workspace.Identities.Get(e.Record.IdentityId)).Where(i => i != null)
                    .GroupBy(i => i.Id).Select(g => new { Info = g.First(), Count = g.Count() })
                    .OrderByDescending(x => x.Count).Take(8)
                    .Select(x => Tuple.Create(x.Info.Name + (x.Info.Known ? "" : " (unbekannt)"), (double)x.Count,
                        x.Info.Name + "\n" + x.Count + " Ereignisse im Zeitraum\n" + (x.Info.Known ? "bekannt" : "unbekannt") +
                        (String.IsNullOrEmpty(x.Info.Plate) ? "" : "\nKennzeichen " + x.Info.Plate))).ToList();
                (persons ? topPersons : topVehicles).SetData(top);
            }
        }

        private void ShowDwell()
        {
            if (current == null) return;
            Period p = current;
            DateTime now = DateTime.UtcNow;
            // The period against all other stored stays.
            List<EventRecord> events = new List<EventRecord>();
            foreach (CameraData c in Selected) events.AddRange(c.Analytics.Events.Query(now.AddDays(-EventStore.HistoryDays), now));
            DwellSummary s = Analysis.Dwell(events, p.FromUtc, p.ToUtc);
            dwellValues[0].Text = s.CurrentCount == 0 ? "–" : Format.Duration(s.CurrentAverage);
            dwellNotes[0].Text = s.CurrentCount + " Aufenthalte · " + p.Text;
            dwellValues[1].Text = s.BaselineCount == 0 ? "–" : Format.Duration(s.BaselineAverage);
            dwellNotes[1].Text = s.BaselineCount > 0 ? s.BaselineCount + " Aufenthalte" :
                p.Days >= EventStore.HistoryDays - 1 ? "für einen Vergleich einen kürzeren Zeitraum wählen" : "0 Aufenthalte";
            dwellValues[2].Text = s.Comparable ? (s.DeviationPercent >= 0 ? "+" : "−") +
                Math.Abs(s.DeviationPercent).ToString("0", ChartColors.German) + " %" : "–";
            dwellNotes[2].Text = s.Comparable ? "gegenüber dem üblichen Ø" : "ab " + Analysis.MinCurrentStays + " Aufenthalten im Zeitraum und " +
                Analysis.MinBaselineStays + " an den übrigen Tagen";
            DateTime today = now.ToLocalTime().Date;
            DateTime firstInPeriod = p.FirstLocalDay, lastInPeriod = p.FirstLocalDay.AddDays(p.LocalDays - 1);
            int days = EventStore.HistoryDays;
            string[] categories = new string[days];
            double[] inside = new double[days], outside = new double[days];
            List<EventRecord> stays = events.Where(e => e.Kind == EventKinds.Person && e.Finished && e.DurationSeconds > 0).ToList();
            for (int d = 0; d < days; d++)
            {
                DateTime day = today.AddDays(d - days + 1);
                categories[d] = day.ToString("dd.MM.");
                List<double> dayStays = stays.Where(e => e.TimeUtc.ToLocalTime().Date == day).Select(e => e.DurationSeconds).ToList();
                double average = dayStays.Count == 0 ? 0 : dayStays.Average();
                if (day >= firstInPeriod && day <= lastInPeriod) inside[d] = average;
                else outside[d] = average;
            }
            dwellChart.SetData(categories, new List<ChartSeries> {
                new ChartSeries { Name = "im gewählten Zeitraum", Color = ChartColors.Known, Values = inside },
                new ChartSeries { Name = "übrige Tage", Color = ChartColors.Ramp[2], Values = outside } },
                v => v >= 60 ? (v / 60).ToString("0.#", ChartColors.German) + " min" : v.ToString("0", ChartColors.German) + " s",
                s.BaselineCount > 0 ? (double?)s.BaselineAverage : null,
                s.BaselineCount > 0 ? "Ø üblich " + Format.Duration(s.BaselineAverage) : null);
            longest.BeginUpdate();
            longest.Items.Clear();
            foreach (CameraRecord stay in records.Where(e => e.Record.Kind == EventKinds.Person && e.Record.Finished &&
                e.Record.DurationSeconds > 0).OrderByDescending(e => e.Record.DurationSeconds).Take(30))
            {
                IdentityInfo info = workspace.Identities.Get(stay.Record.IdentityId);
                ListViewItem item = new ListViewItem(new[] { Format.Local(stay.Record.TimeUtc), stay.CameraName,
                    Format.Duration(stay.Record.DurationSeconds), info == null ? "–" : info.Name,
                    Analysis.CategoryText(Analysis.Category(stay.Record, workspace.Identities)) }) { Tag = stay };
                longest.Items.Add(item);
            }
            longest.EndUpdate();
        }

        private void ShowIdentities()
        {
            Dictionary<string, int> counts = records.Select(e => workspace.Identities.Resolve(e.Record.IdentityId))
                .Where(id => id != null).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
            List<Tuple<IdentityInfo, int>> rows = workspace.Identities.List()
                .Where(i => peopleKind.SelectedIndex == 0 || i.IsPerson == (peopleKind.SelectedIndex == 1))
                .Where(i => peopleStatus.SelectedIndex == 0 || i.Known == (peopleStatus.SelectedIndex == 1))
                .Select(i => { int c; counts.TryGetValue(i.Id, out c); return Tuple.Create(i, c); })
                .OrderByDescending(t => t.Item1.Known).ThenByDescending(t => t.Item2).ThenByDescending(t => t.Item1.LastSeenUtc).ToList();
            people.BeginUpdate();
            people.Items.Clear();
            // Assignments may have chosen a new picture.
            samples.Clear();
            foreach (Tuple<IdentityInfo, int> row in rows)
            {
                IdentityInfo i = row.Item1;
                people.Items.Add(new ListViewItem(new[] { "", i.Name, i.Kind, i.Known ? "bekannt" : "unbekannt",
                    row.Item2.ToString(), i.TotalCount.ToString(), Format.Local(i.FirstSeenUtc), Format.Local(i.LastSeenUtc),
                    i.Plate ?? "" }) { Tag = i });
            }
            people.EndUpdate();
        }

        private void DrawIdentity(object sender, DrawListViewSubItemEventArgs e)
        {
            using (Brush back = new SolidBrush(e.Item.Selected ? Theme.AccentLight : Theme.Card)) e.Graphics.FillRectangle(back, e.Bounds);
            using (Pen line = new Pen(ColorTranslator.FromHtml("#EEF0F2")))
                e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            IdentityInfo info = e.Item.Tag as IdentityInfo;
            if (e.ColumnIndex == 0)
            {
                if (info == null) return;
                Image image = samples.Get("identity:" + info.Id, () => workspace.Identities.Sample(info.Id));
                if (image != null) ImageTools.DrawFitted(e.Graphics, image, Rectangle.Inflate(e.Bounds, -4, -3));
                return;
            }
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.ColumnIndex == 1 ? Theme.Strong : Theme.Body,
                Rectangle.Inflate(e.Bounds, -6, 0), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private List<IdentityInfo> SelectedIdentities
        {
            get { return people.SelectedItems.Cast<ListViewItem>().Select(i => (IdentityInfo)i.Tag).ToList(); }
        }

        private void RenameSelected()
        {
            IdentityInfo info = SelectedIdentities.FirstOrDefault();
            if (info == null) return;
            string name = InputDialog.Show(this, "Benennen", "Name (macht den Eintrag „bekannt“):", info.Known ? info.Name : "");
            if (name == null) return;
            // The same name twice would split one person or vehicle into two entries.
            string existing = workspace.Identities.FindByName(info.Kind, name);
            if (existing != null && existing != info.Id)
            {
                IdentityInfo other = workspace.Identities.Get(existing);
                if (MessageBox.Show(this, "„" + other.Name + "“ gibt es bereits. Beide Einträge zusammenführen? Die Ereignisse zählen danach " +
                    "für „" + other.Name + "“, und die Erkennung lernt beide Ansichten.", "Benennen", MessageBoxButtons.OKCancel) != DialogResult.OK)
                    return;
                workspace.Identities.Merge(existing, info.Id);
                samples.Forget("identity:" + existing);
            }
            else workspace.Identities.Rename(info.Id, name);
            Cursor = Cursors.WaitCursor;
            try { Learning.Recheck(workspace, info.Kind); }
            finally { Cursor = Cursors.Default; }
            Reload();
        }

        private void SetPlate()
        {
            IdentityInfo info = SelectedIdentities.FirstOrDefault();
            if (info == null || info.IsPerson) return;
            string plate = InputDialog.Show(this, "Kennzeichen", "Kennzeichen dieses Fahrzeugs:", info.Plate);
            if (plate == null) return;
            workspace.Identities.SetPlate(info.Id, plate);
            Reload();
        }

        private void Merge()
        {
            List<IdentityInfo> selected = SelectedIdentities;
            if (selected.Count != 2 || selected[0].Kind != selected[1].Kind)
            {
                MessageBox.Show(this, "Bitte genau zwei Personen oder zwei Fahrzeuge markieren (Strg+Klick).", "Zusammenführen");
                return;
            }
            IdentityInfo target = selected.OrderByDescending(i => i.Known).ThenBy(i => i.FirstSeenUtc).First();
            IdentityInfo source = selected.First(i => i != target);
            if (MessageBox.Show(this, "„" + source.Name + "“ in „" + target.Name + "“ übernehmen? Die Ereignisse zählen danach für „" +
                target.Name + "“, und die Erkennung lernt beide Ansichten.", "Zusammenführen", MessageBoxButtons.OKCancel) != DialogResult.OK)
                return;
            workspace.Identities.Merge(target.Id, source.Id);
            Learning.Recheck(workspace, target.Kind);
            Reload();
        }

        private void DeleteSelected()
        {
            List<IdentityInfo> selected = SelectedIdentities;
            if (selected.Count == 0) return;
            if (MessageBox.Show(this, selected.Count == 1 ? "„" + selected[0].Name + "“ löschen? Die Ereignisse bleiben, gelten aber als nicht zugeordnet."
                : selected.Count + " Einträge löschen?", "Löschen", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            foreach (IdentityInfo info in selected) workspace.Identities.Delete(info.Id);
            Reload();
        }

        private void ShowVisits()
        {
            visitRows = Analysis.Visits(records, workspace.Identities).Where(v => !knownOnly.Checked || v.Known).ToList();
            visits.BeginUpdate();
            visits.Items.Clear();
            foreach (VisitRow v in visitRows)
            {
                string present = v.ArrivalUtc.HasValue && v.DepartureUtc.HasValue ? Format.Span(v.DepartureUtc.Value - v.ArrivalUtc.Value)
                    : v.ArrivalUtc.HasValue ? "noch da / offen" : "";
                visits.Items.Add(new ListViewItem(new[] { v.Name + (v.Known ? "" : " (unbekannt)"), v.Plate, v.Camera,
                    v.ArrivalUtc.HasValue ? Format.Local(v.ArrivalUtc.Value) : "–",
                    v.DepartureUtc.HasValue ? Format.Local(v.DepartureUtc.Value) : "–", present }));
            }
            visits.EndUpdate();
            if (current == null) return;
            typicalRows = Analysis.TypicalTimes(records, workspace.Identities, current.FirstLocalDay, current.LocalDays, knownOnly.Checked);
            typicalChart.SetData(typicalRows);
        }

        private void ExportTypicalTimes()
        {
            Csv.Save(this, "Typische_Zeiten_" + DateTime.Now.ToString("yyyy-MM-dd") + ".csv",
                new[] { "Fahrzeug", "Status", "Kennzeichen", "Tage", "Gesehen an Tagen", "Tage dieser Art im Zeitraum", "Uhrzeit",
                    "Meist", "An Tagen", "Sichtungen" },
                typicalRows.SelectMany(r => (r.Times.Count == 0 ? new List<TypicalTime> { null } : r.Times).Select(t => new[] {
                    r.Name, r.Known ? "bekannt" : "unbekannt", r.Plate ?? "", r.GroupName, r.DaysSeen.ToString(), r.GroupDays.ToString(),
                    t == null ? "" : t.Clock, t == null ? "" : t.Label, t == null ? "" : t.Days.ToString(), t == null ? "" : t.Sightings.ToString() })));
        }

        private void ExportVisits()
        {
            Csv.Save(this, "Ankunft_Abfahrt_" + DateTime.Now.ToString("yyyy-MM-dd") + ".csv",
                new[] { "Fahrzeug", "Status", "Kennzeichen", "Kamera", "Ankunft", "Abfahrt", "Anwesend (min)" },
                visitRows.Select(v => new[] { v.Name, v.Known ? "bekannt" : "unbekannt", v.Plate, v.Camera,
                    v.ArrivalUtc.HasValue ? Format.Local(v.ArrivalUtc.Value) : "", v.DepartureUtc.HasValue ? Format.Local(v.DepartureUtc.Value) : "",
                    v.ArrivalUtc.HasValue && v.DepartureUtc.HasValue ? Math.Round((v.DepartureUtc.Value - v.ArrivalUtc.Value).TotalMinutes).ToString() : "" }));
        }

        private void ShowPlates()
        {
            string search = VehicleRecognition.NormalizePlate(plateSearch.Text);
            plateRows = Analysis.Plates(records, workspace.Identities).Where(p => search.Length == 0 || p.Plate.Contains(search)).ToList();
            plates.BeginUpdate();
            plates.Items.Clear();
            foreach (PlateRow p in plateRows)
                plates.Items.Add(new ListViewItem(new[] { p.Plate, p.Name ?? "–", p.IdentityId == null ? "–" : p.Known ? "bekannt" : "unbekannt",
                    p.Sightings.Count.ToString(), Format.Local(p.FirstUtc), Format.Local(p.LastUtc), p.Cameras }) { Tag = p });
            plates.EndUpdate();
            ShowSightings();
        }

        private void ShowSightings()
        {
            sightings.BeginUpdate();
            sightings.Items.Clear();
            PlateRow row = plates.SelectedItems.Count == 0 ? null : plates.SelectedItems[0].Tag as PlateRow;
            if (row != null)
                foreach (CameraRecord s in row.Sightings.OrderByDescending(x => x.Record.TimeUtc))
                {
                    List<string> movement = new List<string>();
                    if (s.Record.HasArrival) movement.Add("Ankunft " + s.Record.ArrivalUtc.ToLocalTime().ToString("HH:mm"));
                    if (s.Record.HasDeparture) movement.Add("Abfahrt " + s.Record.DepartureUtc.ToLocalTime().ToString("HH:mm"));
                    sightings.Items.Add(new ListViewItem(new[] { Format.Local(s.Record.TimeUtc), s.CameraName,
                        String.Join(" / ", movement), Format.Duration(s.Record.DurationSeconds) }) { Tag = s });
                }
            sightings.EndUpdate();
        }

        private void OpenSighting()
        {
            CameraRecord s = sightings.SelectedItems.Count == 0 ? null : sightings.SelectedItems[0].Tag as CameraRecord;
            if (s != null && workspace.ShowEvent != null) workspace.ShowEvent(s.CameraId, s.Record.Id);
        }

        private void ExportPlates()
        {
            Csv.Save(this, "Kennzeichen_" + DateTime.Now.ToString("yyyy-MM-dd") + ".csv",
                new[] { "Kennzeichen", "Fahrzeug", "Status", "Zeit", "Kamera", "Ankunft", "Abfahrt" },
                plateRows.SelectMany(p => p.Sightings.Select(s => new[] { p.Plate, p.Name ?? "",
                    p.IdentityId == null ? "" : p.Known ? "bekannt" : "unbekannt", Format.Local(s.Record.TimeUtc), s.CameraName,
                    s.Record.HasArrival ? Format.Local(s.Record.ArrivalUtc) : "", s.Record.HasDeparture ? Format.Local(s.Record.DepartureUtc) : "" })));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) samples.Dispose();
            base.Dispose(disposing);
        }
    }
}
