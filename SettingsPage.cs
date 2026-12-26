using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // Program-wide settings: start and guard, e-mail, event archive, log.
    internal sealed class SettingsPage : UserControl
    {
        private readonly Workspace workspace;
        private readonly CheckBox startup = new CheckBox { Text = "Mit Windows starten (im Hintergrund)", AutoSize = true, Font = Theme.Body };
        private readonly Label mailState = Theme.Label("", Theme.Body, Theme.SecondaryText);
        private readonly CheckBox archive = new CheckBox { Text = "Ereignisse mit Bildern, Videoausschnitt und Beschreibung archivieren",
            AutoSize = true, Font = Theme.Body };
        private readonly CheckBox clips = new CheckBox { Text = "Videoausschnitte für Personen, Fahrzeuge und Klingel speichern",
            AutoSize = true, Font = Theme.Body };
        private readonly TextBox folder = new TextBox { Width = 420, Font = Theme.Body };
        private readonly NumericUpDown days = new NumericUpDown { Minimum = 0, Maximum = 3650, Width = 80, Font = Theme.Body };
        private bool loading;
        public Action Save, EditEmail;

        public SettingsPage(Workspace workspace)
        {
            this.workspace = workspace;
            BackColor = Theme.Page;
            Dock = DockStyle.Fill;
            AutoScroll = true;
            FlowLayoutPanel stack = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(24, 18, 12, 12), BackColor = Theme.Page };
            Controls.Add(stack);
            Label heading = Theme.Label("Einstellungen", Theme.Heading);
            heading.Margin = new Padding(0, 0, 0, 14);
            stack.Controls.Add(heading);

            stack.Controls.Add(Section("Start und Überwachung", 150,
                startup,
                Note("Die Überwachung startet automatisch mit dem Programm."),
                Note("Stürzt das Programm ab oder reagiert es 3 Minuten nicht mehr, startet ein Wächter es automatisch neu – " +
                    "nach 5 s, 15 s, 30 s, 1, 2 und 5 Minuten, danach alle 10 Minuten. Der Grund steht im Protokoll; auf Wunsch kommt eine E-Mail.")));
            startup.CheckedChanged += delegate { if (loading) return; workspace.Config().StartWithWindows = startup.Checked; Changed(); };

            Button mail = Theme.Button("E-Mail einstellen …", true);
            mail.Click += delegate { if (EditEmail != null) EditEmail(); Reload(); };
            stack.Controls.Add(Section("E-Mail-Benachrichtigung", 132, mailState, Row(mail)));

            Button choose = Theme.Button("Wählen …"), open = Theme.Button("Archiv öffnen"), refresh = Theme.Button("Jetzt aktualisieren");
            choose.Click += delegate
            {
                using (FolderBrowserDialog dialog = new FolderBrowserDialog { SelectedPath = folder.Text })
                    if (dialog.ShowDialog(this) == DialogResult.OK) { folder.Text = dialog.SelectedPath; ApplyArchive(); }
            };
            open.Click += delegate
            {
                try { Directory.CreateDirectory(folder.Text); ClipLocator.Open(this, folder.Text); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message); }
            };
            refresh.Click += delegate
            {
                if (workspace.Archive != null) workspace.Archive.RefreshDays(EventStore.HistoryDays);
                MessageBox.Show(this, "Die Tagesübersichten der letzten 28 Tage werden im Hintergrund neu geschrieben.", "Ereignisarchiv");
            };
            folder.Leave += delegate { ApplyArchive(); };
            archive.CheckedChanged += delegate { ApplyArchive(); };
            clips.CheckedChanged += delegate { ApplyArchive(); };
            days.ValueChanged += delegate { ApplyArchive(); };
            FlowLayoutPanel folderRow = Row(folder, choose);
            FlowLayoutPanel daysRow = Row(Note("Aufbewahren (Tage, 0 = unbegrenzt)"), days);
            stack.Controls.Add(Section("Ereignisarchiv für die spätere Auswertung", 300, archive, folderRow, daysRow, clips,
                Note("Je Ereignis ein Ordner mit Bild, Objekt- und Gesichtsausschnitt, Verlaufsbild über die ganze Dauer, Videoausschnitt " +
                    "und ereignis.json. Je Tag tag.md mit Zusammenfassung, Auffälligkeiten und Zeitleiste, ereignisse.csv/.json und " +
                    "Übersichtsbilder. LIESMICH.md beschreibt den Aufbau, vergleichswerte.md das Übliche – so kann z. B. Claude die " +
                    "Ereignisse nach ungewöhnlichen Merkmalen untersuchen."),
                Row(open, refresh)));

            Button log = Theme.Button("Protokoll öffnen"), data = Theme.Button("Datenordner öffnen");
            log.Click += delegate { if (File.Exists(AppLog.PathName)) ClipLocator.Open(this, AppLog.PathName); };
            data.Click += delegate { Directory.CreateDirectory(AppPaths.DataRoot); ClipLocator.Open(this, AppPaths.DataRoot); };
            stack.Controls.Add(Section("Protokoll und Daten", 132, Note("Verbindungsabbrüche, Fehler und Neustarts stehen in app.log."), Row(log, data)));
            Reload();
        }

        private static Card Section(string title, int height, params Control[] controls)
        {
            Card card = new Card(title) { Width = 820, Height = height };
            FlowLayoutPanel inner = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, BackColor = Theme.Card };
            foreach (Control c in controls) { c.Margin = new Padding(0, 0, 0, 8); inner.Controls.Add(c); }
            card.Controls.Add(inner);
            return card;
        }

        private static Label Note(string text)
        {
            Label label = Theme.Label(text, Theme.Small, Theme.SecondaryText);
            label.MaximumSize = new Size(770, 0);
            return label;
        }

        private static FlowLayoutPanel Row(params Control[] controls)
        {
            FlowLayoutPanel row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Card };
            foreach (Control c in controls) { c.Margin = new Padding(0, 0, 8, 0); row.Controls.Add(c); }
            return row;
        }

        public void Reload()
        {
            loading = true;
            AppConfig config = workspace.Config();
            startup.Checked = config.StartWithWindows;
            mailState.Text = config.Email.Enabled
                ? "Eingeschaltet · " + (config.Email.Provider == "Google" ? "Gmail" : config.Email.Host) + " → " + config.Email.Recipient +
                  (config.Email.OfflineAlertMinutes > 0 ? " · Kamera-Ausfall nach " + config.Email.OfflineAlertMinutes + " min" : "")
                : "Ausgeschaltet";
            archive.Checked = config.ArchiveEnabled;
            clips.Checked = config.ArchiveClips;
            folder.Text = config.ArchiveFolder;
            days.Value = Math.Max(0, Math.Min(3650, config.ArchiveDays));
            loading = false;
        }

        private void ApplyArchive()
        {
            if (loading) return;
            AppConfig config = workspace.Config();
            string path = folder.Text.Trim();
            try { if (path.Length > 0) path = Path.GetFullPath(path); }
            catch (Exception) { MessageBox.Show(this, "Der Archivordner ist ungültig."); return; }
            config.ArchiveEnabled = archive.Checked;
            config.ArchiveClips = clips.Checked;
            config.ArchiveFolder = path.Length == 0 ? AppConfig.DefaultArchiveFolder : path;
            config.ArchiveDays = (int)days.Value;
            Changed();
        }

        private void Changed() { if (Save != null) Save(); }
    }
}
