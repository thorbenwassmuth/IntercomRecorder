using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IntercomRecorder
{
    // Small JSON writer with a fixed field order and readable indentation.
    internal sealed class Json
    {
        private readonly List<KeyValuePair<string, object>> fields = new List<KeyValuePair<string, object>>();

        public Json Add(string key, object value)
        {
            fields.Add(new KeyValuePair<string, object>(key, value));
            return this;
        }

        public override string ToString()
        {
            StringBuilder text = new StringBuilder();
            Write(text, this, 0);
            return text.ToString();
        }

        public static string Array(IEnumerable<Json> items)
        {
            StringBuilder text = new StringBuilder();
            Write(text, items.ToList(), 0);
            return text.ToString();
        }

        private static void Write(StringBuilder text, object value, int indent)
        {
            if (value == null) text.Append("null");
            else if (value is string) Quote(text, (string)value);
            else if (value is bool) text.Append((bool)value ? "true" : "false");
            else if (value is DateTime) Quote(text, Time((DateTime)value));
            else if (value is double || value is float)
                text.Append(Convert.ToDouble(value).ToString("0.###", CultureInfo.InvariantCulture));
            else if (value is int || value is long) text.Append(Convert.ToInt64(value).ToString(CultureInfo.InvariantCulture));
            else if (value is Json)
            {
                Json json = (Json)value;
                text.Append("{");
                for (int i = 0; i < json.fields.Count; i++)
                {
                    text.Append(i == 0 ? "\n" : ",\n").Append(' ', indent + 2);
                    Quote(text, json.fields[i].Key);
                    text.Append(": ");
                    Write(text, json.fields[i].Value, indent + 2);
                }
                text.Append(json.fields.Count == 0 ? "}" : "\n" + new string(' ', indent) + "}");
            }
            else if (value is IEnumerable)
            {
                List<object> items = ((IEnumerable)value).Cast<object>().ToList();
                bool simple = items.All(i => !(i is Json));
                text.Append("[");
                for (int i = 0; i < items.Count; i++)
                {
                    if (simple) text.Append(i == 0 ? "" : ", ");
                    else text.Append(i == 0 ? "\n" : ",\n").Append(' ', indent + 2);
                    Write(text, items[i], indent + 2);
                }
                text.Append(simple || items.Count == 0 ? "]" : "\n" + new string(' ', indent) + "]");
            }
            else Quote(text, value.ToString());
        }

        public static string Time(DateTime utc)
        { return utc.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture); }

        private static void Quote(StringBuilder text, string value)
        {
            text.Append('"');
            foreach (char c in value)
            {
                if (c == '"' || c == '\\') text.Append('\\').Append(c);
                else if (c == '\n') text.Append("\\n");
                else if (c == '\r') text.Append("\\r");
                else if (c == '\t') text.Append("\\t");
                else if (c < 32) text.Append("\\u").Append(((int)c).ToString("x4"));
                else text.Append(c);
            }
            text.Append('"');
        }
    }

    // Archive of all events for later review, also by Claude: one folder per event with
    // pictures, a short video and a description; per day a summary in Markdown, a table
    // and overview pictures; in the root folder a description of the archive, the
    // learned persons and vehicles and typical values for comparisons.
    internal sealed class EventArchive
    {
        public const string ReadmeName = "LIESMICH.md";
        private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
        private static readonly Regex ClipName = new Regex(
            @"^Kamera_(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})(_\d+)?\.(mp4|avi|mkv)$", RegexOptions.IgnoreCase);
        private readonly Func<AppConfig> config;
        private readonly IdentityStore identities;
        private readonly Func<List<CameraData>> cameras;
        private readonly Action<string> status;
        private readonly string ffmpeg;
        private readonly object gate = new object();
        private readonly HashSet<DateTime> dirtyDays = new HashSet<DateTime>();
        private readonly Timer dayTimer;
        private Task queue = Task.FromResult(0);
        private bool errorReported;
        internal static int DayDelayMilliseconds = 20000;

        public EventArchive(Func<AppConfig> config, IdentityStore identities, Func<List<CameraData>> cameras,
            string ffmpeg, Action<string> status)
        {
            this.config = config;
            this.identities = identities;
            this.cameras = cameras;
            this.ffmpeg = ffmpeg;
            this.status = status;
            dayTimer = new Timer(delegate { WriteDirtyDays(); }, null, Timeout.Infinite, Timeout.Infinite);
        }

        public bool Enabled
        {
            get { AppConfig c = config(); return c.ArchiveEnabled && !String.IsNullOrWhiteSpace(c.ArchiveFolder); }
        }

        public string Root { get { return config().ArchiveFolder; } }

        // ---- entry points (all work runs one after another in the background) ----

        public void EventFinished(CameraData camera, EventRecord record, EventPictures pictures)
        {
            if (!Enabled || camera == null || record == null) return;
            Enqueue("Ereignis archivieren", delegate
            {
                WriteEvent(camera, record, pictures);
                MarkDay(record.TimeUtc);
            });
        }

        public void ClipSaved(CameraData camera, string clipPath)
        {
            if (!Enabled || !config().ArchiveClips || camera == null) return;
            Enqueue("Videoausschnitt archivieren", delegate { AttachClip(camera, clipPath); });
        }

        // Writes the day summaries again, e.g. after a change of names.
        public void RefreshDays(int days)
        {
            if (!Enabled) return;
            DateTime today = DateTime.Now.Date;
            Enqueue("Archiv aktualisieren", delegate
            {
                for (int d = 0; d < days; d++) WriteDay(today.AddDays(-d));
                WriteRootFiles();
            });
        }

        public void Prune()
        {
            int days = config().ArchiveDays;
            if (!Enabled || days <= 0) return;
            Enqueue("Altes Archiv löschen", delegate
            {
                if (!Directory.Exists(Root)) return;
                DateTime cutoff = DateTime.Now.Date.AddDays(-days);
                foreach (string folder in Directory.GetDirectories(Root))
                {
                    DateTime day;
                    if (DateTime.TryParseExact(Path.GetFileName(folder), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out day) && day < cutoff)
                        Directory.Delete(folder, true);
                }
            });
        }

        public void WaitForPending(int milliseconds)
        {
            WriteDirtyDays();
            Task current;
            lock (gate) current = queue;
            try { current.Wait(milliseconds); }
            catch (AggregateException) { }
        }

        private void Enqueue(string what, Action action)
        {
            lock (gate)
                queue = queue.ContinueWith(delegate
                {
                    try { action(); }
                    catch (Exception ex)
                    {
                        if (ex is OutOfMemoryException) throw;
                        if (!errorReported && status != null) status(what + " fehlgeschlagen: " + ex.Message);
                        errorReported = true;
                    }
                }, TaskScheduler.Default);
        }

        private void MarkDay(DateTime utc)
        {
            lock (dirtyDays) dirtyDays.Add(utc.ToLocalTime().Date);
            dayTimer.Change(DayDelayMilliseconds, Timeout.Infinite);
        }

        private void WriteDirtyDays()
        {
            List<DateTime> days;
            lock (dirtyDays) { days = dirtyDays.ToList(); dirtyDays.Clear(); }
            if (days.Count == 0) return;
            Enqueue("Tagesübersicht schreiben", delegate
            {
                foreach (DateTime day in days) WriteDay(day);
                WriteRootFiles();
            });
        }

        // ---- one event ---------------------------------------------------

        public string EventFolder(CameraData camera, EventRecord r)
        {
            DateTime local = r.TimeUtc.ToLocalTime();
            return Path.Combine(Root, local.ToString("yyyy-MM-dd"), local.ToString("HH-mm-ss") + "_" + Safe(r.Kind) +
                "_" + Safe(camera.Camera.Name) + "_" + r.Id.Substring(Math.Max(0, r.Id.Length - 6)));
        }

        private void WriteEvent(CameraData camera, EventRecord record, EventPictures pictures)
        {
            string folder = EventFolder(camera, record);
            Directory.CreateDirectory(folder);
            if (pictures != null)
            {
                Save(folder, "bild.jpg", pictures.Detection);
                Save(folder, "objekt.jpg", pictures.Crop);
                Save(folder, "gesicht.jpg", pictures.Face);
                if (pictures.Frames.Count > 1) Save(folder, "verlauf.jpg", ContactSheet(pictures.Frames));
            }
            if (!File.Exists(Path.Combine(folder, "bild.jpg")) && File.Exists(record.ImagePath))
                File.Copy(record.ImagePath, Path.Combine(folder, "bild.jpg"), true);
            ClipMatch clip = ClipLocator.Find(camera.Camera, camera.Analytics.Events, record.TimeUtc, ffmpeg);
            WriteEventJson(camera, record, folder, clip == null ? null : clip.Path);
        }

        private void WriteEventJson(CameraData camera, EventRecord record, string folder, string originalClip)
        {
            File.WriteAllText(Path.Combine(folder, "ereignis.json"),
                EventJson(camera, record, folder, originalClip).ToString(), new UTF8Encoding(false));
        }

        private Json EventJson(CameraData camera, EventRecord r, string folder, string originalClip)
        {
            DateTime local = r.TimeUtc.ToLocalTime();
            IdentityInfo info = identities.Get(r.IdentityId);
            string plate = Analysis.Plate(r, identities);
            Json files = new Json();
            foreach (string name in new[] { "bild.jpg", "objekt.jpg", "gesicht.jpg", "verlauf.jpg", "clip.mp4" })
                files.Add(Path.GetFileNameWithoutExtension(name), folder != null && File.Exists(Path.Combine(folder, name)) ? name : null);
            return new Json()
                .Add("id", r.Id)
                .Add("kamera", camera.Camera.Name)
                .Add("typ", r.Kind)
                .Add("beginn", r.TimeUtc)
                .Add("ende", r.DurationSeconds > 0 ? (object)r.TimeUtc.AddSeconds(r.DurationSeconds) : null)
                .Add("dauer_sekunden", Math.Round(r.DurationSeconds, 1))
                .Add("wochentag", local.ToString("dddd", German))
                .Add("tageszeit", DayTime(local))
                .Add("status", Analysis.CategoryText(Analysis.Category(r, identities)))
                .Add("erkannt_als", info == null ? null : new Json()
                    .Add("id", info.Id)
                    .Add("name", info.Name)
                    .Add("art", info.Kind)
                    .Add("bekannt", info.Known)
                    .Add("kennzeichen", String.IsNullOrEmpty(info.Plate) ? null : info.Plate)
                    .Add("erstmals_gesehen", info.FirstSeenUtc)
                    .Add("zuletzt_gesehen", info.LastSeenUtc)
                    .Add("sichtungen_gesamt", info.TotalCount))
                .Add("kennzeichen", plate.Length == 0 ? null : plate)
                .Add("ankunft", r.HasArrival ? (object)r.ArrivalUtc : null)
                .Add("abfahrt", r.HasDeparture ? (object)r.DepartureUtc : null)
                .Add("hinweise", Insights.Hints(r, camera, identities, DateTime.UtcNow))
                .Add("dateien", files)
                .Add("originalclip", originalClip)
                .Add("ordner", folder == null ? null : Path.GetDirectoryName(folder) == null ? null :
                    Path.GetFileName(Path.GetDirectoryName(folder)) + "/" + Path.GetFileName(folder));
        }

        private static string DayTime(DateTime local)
        {
            int h = local.Hour;
            return h < 6 || h >= 22 ? "Nacht" : h < 10 ? "Morgen" : h < 12 ? "Vormittag" : h < 14 ? "Mittag" :
                h < 18 ? "Nachmittag" : "Abend";
        }

        // ---- short video for an event ----------------------------------------

        private void AttachClip(CameraData camera, string clipPath)
        {
            Match match = ClipName.Match(Path.GetFileName(clipPath) ?? "");
            DateTime startLocal;
            if (!match.Success || !File.Exists(clipPath) || !DateTime.TryParseExact(match.Groups[1].Value,
                "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out startLocal)) return;
            // The time of the first picture as noted while recording; otherwise from the name.
            string baseName = Path.GetFileNameWithoutExtension(clipPath);
            ClipSpan span = camera.Analytics.Events.Clips().LastOrDefault(c =>
                String.Equals(c.Name, baseName, StringComparison.OrdinalIgnoreCase));
            DateTime startUtc, endUtc;
            if (span != null) { startUtc = span.StartUtc; endUtc = span.EndUtc; }
            else
            {
                double length = ClipCutter.Probe(ffmpeg, clipPath);
                if (length <= 0) length = Math.Max(1, camera.Camera.SegmentMinutes) * 60;
                startUtc = ActivityLog.LocalToUtc(startLocal);
                endUtc = startUtc.AddSeconds(length);
            }
            foreach (EventRecord r in camera.Analytics.Events.Query(startUtc.AddMinutes(-10), endUtc))
            {
                if (!r.Finished || r.Kind == EventKinds.Motion) continue;
                DateTime eventEnd = r.TimeUtc.AddSeconds(Math.Max(1, r.DurationSeconds));
                if (eventEnd < startUtc || r.TimeUtc > endUtc) continue;
                string folder = EventFolder(camera, r);
                string target = Path.Combine(folder, "clip.mp4");
                if (!Directory.Exists(folder) || File.Exists(target)) continue;
                double offset = Math.Max(0, (r.TimeUtc - startUtc).TotalSeconds - 5);
                ClipCutter.Cut(ffmpeg, clipPath, offset, ClipLocator.ExcerptSeconds(r), target);
                WriteEventJson(camera, r, folder, clipPath);
                MarkDay(r.TimeUtc);
            }
        }

        // ---- one day -------------------------------------------------------

        private sealed class DayEvent
        {
            public CameraData Camera;
            public EventRecord Record;
            public string Folder;
            public EventCategory Category;
            public IdentityInfo Identity;
            public string Plate;
            public List<string> Hints;
        }

        private void WriteDay(DateTime day)
        {
            DateTime fromUtc = ActivityLog.LocalToUtc(day), toUtc = ActivityLog.LocalToUtc(day.AddDays(1));
            List<CameraData> all = cameras();
            List<DayEvent> events = new List<DayEvent>();
            foreach (CameraData c in all)
                foreach (EventRecord r in c.Analytics.Events.Query(fromUtc, toUtc.AddTicks(-1)))
                {
                    string folder = EventFolder(c, r);
                    events.Add(new DayEvent { Camera = c, Record = r, Folder = Directory.Exists(folder) ? folder : null,
                        Category = Analysis.Category(r, identities), Identity = identities.Get(r.IdentityId),
                        Plate = Analysis.Plate(r, identities), Hints = Insights.Hints(r, c, identities, DateTime.UtcNow) });
                }
            events = events.OrderBy(e => e.Record.TimeUtc).ToList();
            string dayFolder = Path.Combine(Root, day.ToString("yyyy-MM-dd"));
            if (events.Count == 0 && !Directory.Exists(dayFolder)) return;
            Directory.CreateDirectory(dayFolder);
            File.WriteAllText(Path.Combine(dayFolder, "ereignisse.json"),
                Json.Array(events.Select(e => EventJson(e.Camera, e.Record, e.Folder, null))), new UTF8Encoding(false));
            WriteCsv(Path.Combine(dayFolder, "ereignisse.csv"), events);
            List<string> sheets = WriteOverviewSheets(dayFolder, events);
            File.WriteAllText(Path.Combine(dayFolder, "tag.md"), DayMarkdown(day, all, events, sheets), new UTF8Encoding(false));
        }

        private void WriteCsv(string path, List<DayEvent> events)
        {
            StringBuilder csv = new StringBuilder();
            csv.AppendLine("Zeit;Kamera;Typ;Erkannt als;Status;Kennzeichen;Dauer (s);Ankunft;Abfahrt;Hinweise;Ordner");
            foreach (DayEvent e in events)
                csv.AppendLine(String.Join(";", new[] {
                    e.Record.TimeUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"), e.Camera.Camera.Name, e.Record.Kind,
                    e.Identity == null ? "" : e.Identity.Name, Analysis.CategoryText(e.Category), e.Plate,
                    e.Record.DurationSeconds.ToString("0.0", German),
                    e.Record.HasArrival ? e.Record.ArrivalUtc.ToLocalTime().ToString("HH:mm:ss") : "",
                    e.Record.HasDeparture ? e.Record.DepartureUtc.ToLocalTime().ToString("HH:mm:ss") : "",
                    String.Join(" | ", e.Hints), e.Folder == null ? "" : Path.GetFileName(e.Folder) }
                    .Select(v => v.IndexOfAny(new[] { ';', '"' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v)));
            File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
        }

        private string DayMarkdown(DateTime day, List<CameraData> all, List<DayEvent> events, List<string> sheets)
        {
            StringBuilder md = new StringBuilder();
            md.AppendLine("# Ereignisse vom " + day.ToString("dddd, dd.MM.yyyy", German));
            md.AppendLine();
            md.AppendLine("Stand: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm") + " · " + events.Count + " Ereignisse · " +
                "Format und Felder: siehe ../" + ReadmeName + ", typische Werte: ../vergleichswerte.md");
            md.AppendLine();
            md.AppendLine("## Zusammenfassung");
            md.AppendLine();
            md.AppendLine("| Kamera | Ereignisse | Personen bekannt / unbekannt / ohne Zuordnung | Fahrzeuge bekannt / unbekannt / ohne Zuordnung | Klingel | Bewegung | Ø Verweildauer | Videozeit |");
            md.AppendLine("|---|---|---|---|---|---|---|---|");
            DateTime fromUtc = ActivityLog.LocalToUtc(day), toUtc = ActivityLog.LocalToUtc(day.AddDays(1));
            DateTime until = toUtc > DateTime.UtcNow ? DateTime.UtcNow : toUtc;
            foreach (CameraData c in all)
            {
                List<DayEvent> mine = events.Where(e => e.Camera == c).ToList();
                Func<string, string> split = delegate(string kind)
                {
                    List<DayEvent> k = mine.Where(e => e.Record.Kind == kind).ToList();
                    return k.Count(e => e.Category == EventCategory.Known) + " / " + k.Count(e => e.Category == EventCategory.Unknown) +
                        " / " + k.Count(e => e.Category != EventCategory.Known && e.Category != EventCategory.Unknown);
                };
                List<double> stays = mine.Where(e => e.Record.Kind == EventKinds.Person && e.Record.DurationSeconds > 0)
                    .Select(e => e.Record.DurationSeconds).ToList();
                int online = c.Analytics.Activity.OnlineMinutes(fromUtc, until);
                int span = (int)Math.Max(1, (until - fromUtc).TotalMinutes);
                md.AppendLine("| " + c.Camera.Name + " | " + mine.Count + " | " + split(EventKinds.Person) + " | " + split(EventKinds.Vehicle) +
                    " | " + mine.Count(e => e.Record.Kind == EventKinds.Doorbell) + " | " + mine.Count(e => e.Record.Kind == EventKinds.Motion) +
                    " | " + (stays.Count == 0 ? "–" : Format.Duration(stays.Average())) + " | " +
                    (online * 100 / span) + " % |");
            }
            md.AppendLine();
            md.AppendLine("## Auffälligkeiten");
            md.AppendLine();
            if (day == DateTime.Now.Date)
            {
                DateTime now = DateTime.UtcNow;
                foreach (LightResult light in new[] { Insights.Activity(all, now), Insights.Dwell(all, identities, now),
                    Insights.Night(all, identities, now) })
                {
                    md.AppendLine("- **" + light.Title + ": " + Insights.LevelText(light.Level) + "** – " + light.Note);
                    foreach (string detail in light.Details) md.AppendLine("  - " + detail);
                }
            }
            List<DayEvent> remarkable = events.Where(e => e.Hints.Any(h => h != "Klingel")).ToList();
            if (remarkable.Count == 0) md.AppendLine("- Keine einzelnen Ereignisse mit Hinweisen.");
            foreach (DayEvent e in remarkable)
                md.AppendLine("- " + e.Record.TimeUtc.ToLocalTime().ToString("HH:mm:ss") + " " + e.Camera.Camera.Name + ", " + Who(e) +
                    ": " + String.Join("; ", e.Hints) + (e.Folder == null ? "" : " → `" + Path.GetFileName(e.Folder) + "`"));
            md.AppendLine();
            md.AppendLine("## Zeitleiste");
            md.AppendLine();
            md.AppendLine("| Zeit | Kamera | Typ | Erkannt als | Status | Kennzeichen | Dauer | Ankunft / Abfahrt | Hinweise | Ordner |");
            md.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            foreach (DayEvent e in events)
            {
                List<string> movement = new List<string>();
                if (e.Record.HasArrival) movement.Add("Ankunft " + e.Record.ArrivalUtc.ToLocalTime().ToString("HH:mm"));
                if (e.Record.HasDeparture) movement.Add("Abfahrt " + e.Record.DepartureUtc.ToLocalTime().ToString("HH:mm"));
                md.AppendLine("| " + e.Record.TimeUtc.ToLocalTime().ToString("HH:mm:ss") + " | " + Cell(e.Camera.Camera.Name) + " | " +
                    e.Record.Kind + " | " + Cell(e.Identity == null ? "–" : e.Identity.Name) + " | " + Analysis.CategoryText(e.Category) +
                    " | " + e.Plate + " | " + Format.Duration(e.Record.DurationSeconds) + " | " + String.Join(", ", movement) +
                    " | " + Cell(String.Join("; ", e.Hints)) + " | " + (e.Folder == null ? "–" : "`" + Path.GetFileName(e.Folder) + "`") + " |");
            }
            md.AppendLine();
            List<IGrouping<string, DayEvent>> people = events.Where(e => e.Identity != null).GroupBy(e => e.Identity.Id).ToList();
            if (people.Count > 0)
            {
                md.AppendLine("## Personen und Fahrzeuge an diesem Tag");
                md.AppendLine();
                md.AppendLine("| Name | Art | Status | Ereignisse | Erste – letzte Sichtung | Kennzeichen |");
                md.AppendLine("|---|---|---|---|---|---|");
                foreach (IGrouping<string, DayEvent> g in people.OrderByDescending(g => g.Count()))
                {
                    IdentityInfo i = g.First().Identity;
                    md.AppendLine("| " + Cell(i.Name) + " | " + i.Kind + " | " + (i.Known ? "bekannt" : "unbekannt") + " | " + g.Count() + " | " +
                        g.Min(e => e.Record.TimeUtc).ToLocalTime().ToString("HH:mm") + " – " +
                        g.Max(e => e.Record.TimeUtc).ToLocalTime().ToString("HH:mm") + " | " + (i.Plate ?? "") + " |");
                }
                md.AppendLine();
            }
            if (sheets.Count > 0)
            {
                md.AppendLine("## Übersichtsbilder");
                md.AppendLine();
                md.AppendLine("Je Ereignis ein Vorschaubild mit Uhrzeit, Kamera und Erkennung, Personen, Fahrzeuge und Klingel zuerst:");
                foreach (string sheet in sheets) md.AppendLine("- `" + sheet + "`");
                md.AppendLine();
            }
            return md.ToString();
        }

        private static string Who(DayEvent e)
        {
            return e.Record.Kind + (e.Identity == null ? "" : " „" + e.Identity.Name + "“") + (e.Plate.Length == 0 ? "" : " (" + e.Plate + ")");
        }

        private static string Cell(string text) { return (text ?? "").Replace("|", "/"); }

        // Overview pictures with one tile per event; persons, vehicles and doorbell first.
        private List<string> WriteOverviewSheets(string dayFolder, List<DayEvent> events)
        {
            foreach (string old in Directory.GetFiles(dayFolder, "uebersicht-*.jpg")) File.Delete(old);
            List<DayEvent> ordered = events.Where(e => e.Record.Kind != EventKinds.Motion)
                .Concat(events.Where(e => e.Record.Kind == EventKinds.Motion)).Take(300).ToList();
            List<string> names = new List<string>();
            const int columns = 5, rows = 6, tileW = 320, tileH = 180, caption = 34;
            for (int sheet = 0; sheet * columns * rows < ordered.Count; sheet++)
            {
                List<DayEvent> part = ordered.Skip(sheet * columns * rows).Take(columns * rows).ToList();
                int usedRows = (part.Count + columns - 1) / columns;
                using (Bitmap bitmap = new Bitmap(columns * tileW, usedRows * (tileH + caption), PixelFormat.Format24bppRgb))
                using (Graphics g = Graphics.FromImage(bitmap))
                using (Font font = new Font("Segoe UI", 9f))
                using (Font bold = new Font("Segoe UI", 9f, FontStyle.Bold))
                {
                    g.Clear(Color.White);
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    for (int i = 0; i < part.Count; i++)
                    {
                        DayEvent e = part[i];
                        int x = (i % columns) * tileW, y = (i / columns) * (tileH + caption);
                        using (Bitmap image = ImageTools.LoadFile(e.Record.ImagePath))
                            if (image != null) ImageTools.DrawFitted(g, image, new Rectangle(x + 2, y + 2, tileW - 4, tileH - 4));
                        g.DrawString(e.Record.TimeUtc.ToLocalTime().ToString("HH:mm:ss") + "  " + e.Camera.Camera.Name, bold,
                            Brushes.Black, x + 4, y + tileH);
                        g.DrawString(Who(e) + " · " + Analysis.CategoryText(e.Category), font, Brushes.DimGray, x + 4, y + tileH + 16);
                    }
                    string name = "uebersicht-" + (sheet + 1) + ".jpg";
                    File.WriteAllBytes(Path.Combine(dayFolder, name), ImageTools.Jpeg(bitmap, 80));
                    names.Add(name);
                }
            }
            return names;
        }

        // ---- root files ----------------------------------------------------

        private void WriteRootFiles()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, ReadmeName), Readme(), new UTF8Encoding(false));
            WriteIdentities();
            File.WriteAllText(Path.Combine(Root, "vergleichswerte.md"), Comparison(), new UTF8Encoding(false));
        }

        private void WriteIdentities()
        {
            string folder = Path.Combine(Root, "personen-und-fahrzeuge");
            Directory.CreateDirectory(folder);
            List<IdentityInfo> list = identities.List().OrderByDescending(i => i.Known).ThenBy(i => i.Kind).ThenBy(i => i.Name).ToList();
            StringBuilder md = new StringBuilder();
            md.AppendLine("# Angelernte Personen und Fahrzeuge");
            md.AppendLine();
            md.AppendLine("Stand: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm") + ". Bekannt = vom Nutzer benannt oder als bekanntes Fahrzeug eingetragen. " +
                "Unbekannte Einträge entstehen automatisch und werden nach 28 Tagen ohne Sichtung vergessen. Bilder im Ordner `personen-und-fahrzeuge`.");
            md.AppendLine();
            md.AppendLine("| Name | Art | Status | Kennzeichen | Sichtungen | Erstmals | Zuletzt | Bild |");
            md.AppendLine("|---|---|---|---|---|---|---|---|");
            List<Json> json = new List<Json>();
            foreach (IdentityInfo i in list)
            {
                byte[] sample = identities.Sample(i.Id);
                string image = null;
                if (sample != null)
                {
                    image = "personen-und-fahrzeuge/" + AppPaths.SafeId(i.Id) + ".jpg";
                    File.WriteAllBytes(Path.Combine(Root, image), sample);
                }
                md.AppendLine("| " + Cell(i.Name) + " | " + i.Kind + " | " + (i.Known ? "bekannt" : "unbekannt") + " | " + (i.Plate ?? "") +
                    " | " + i.TotalCount + " | " + i.FirstSeenUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + " | " +
                    i.LastSeenUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + " | " + (image == null ? "–" : "`" + image + "`") + " |");
                json.Add(new Json().Add("id", i.Id).Add("name", i.Name).Add("art", i.Kind).Add("bekannt", i.Known)
                    .Add("kennzeichen", String.IsNullOrEmpty(i.Plate) ? null : i.Plate).Add("sichtungen_gesamt", i.TotalCount)
                    .Add("erstmals_gesehen", i.FirstSeenUtc).Add("zuletzt_gesehen", i.LastSeenUtc).Add("bild", image));
            }
            File.WriteAllText(Path.Combine(Root, "personen-und-fahrzeuge.md"), md.ToString(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(Root, "personen-und-fahrzeuge.json"), Json.Array(json), new UTF8Encoding(false));
        }

        // Typical values of the last 28 days, so unusual days and events can be judged.
        private string Comparison()
        {
            DateTime now = DateTime.UtcNow;
            StringBuilder md = new StringBuilder();
            md.AppendLine("# Typische Werte der letzten 28 Tage");
            md.AppendLine();
            md.AppendLine("Stand: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm") + ". Werte je Kamera; Stunden in Ortszeit. " +
                "Nur Zeiten mit Videobildern zählen für die Durchschnitte der Bewegungen.");
            List<CameraData> all = cameras();
            List<CameraRecord> records = new List<CameraRecord>();
            foreach (CameraData c in all)
            {
                Baseline b = Insights.BaselineFor(c, now);
                List<EventRecord> history = c.Analytics.Events.Query(now.AddDays(-EventStore.HistoryDays), now);
                records.AddRange(history.Select(r => new CameraRecord { CameraName = c.Camera.Name, Record = r }));
                md.AppendLine();
                md.AppendLine("## " + c.Camera.Name);
                md.AppendLine();
                md.AppendLine("- Tage mit Ereignissen: " + b.Days + " · Ereignisse: " + history.Count + " (Personen " +
                    history.Count(r => r.Kind == EventKinds.Person) + ", Fahrzeuge " + history.Count(r => r.Kind == EventKinds.Vehicle) +
                    ", Klingel " + history.Count(r => r.Kind == EventKinds.Doorbell) + ", Bewegung " + history.Count(r => r.Kind == EventKinds.Motion) + ")");
                if (b.Stays > 0)
                    md.AppendLine("- Verweildauer von Personen: Ø " + Format.Duration(b.StayAverage) + ", 95 % kürzer als " +
                        Format.Duration(b.StayP95) + " (" + b.Stays + " Aufenthalte)");
                md.AppendLine();
                md.AppendLine("Durchschnittliche Ereignisse je Stunde und Tag (Personen + Fahrzeuge / Bewegungsphasen):");
                md.AppendLine();
                md.AppendLine("| Stunde | Mo–Fr | Sa | So |");
                md.AppendLine("|---|---|---|---|");
                List<DateTime> movements = c.Analytics.Activity.Movements(now.AddDays(-EventStore.HistoryDays), now);
                int[] dayCount = new int[3];
                for (int d = 1; d <= EventStore.HistoryDays; d++)
                {
                    DayOfWeek w = DateTime.Now.Date.AddDays(-d).DayOfWeek;
                    dayCount[w == DayOfWeek.Saturday ? 1 : w == DayOfWeek.Sunday ? 2 : 0]++;
                }
                for (int h = 0; h < 24; h++)
                {
                    List<string> cells = new List<string>();
                    for (int group = 0; group < 3; group++)
                    {
                        Func<DateTime, bool> inGroup = delegate(DateTime utc)
                        {
                            DateTime l = utc.ToLocalTime();
                            int gr = l.DayOfWeek == DayOfWeek.Saturday ? 1 : l.DayOfWeek == DayOfWeek.Sunday ? 2 : 0;
                            return gr == group && l.Hour == h;
                        };
                        double objects = history.Count(r => (r.Kind == EventKinds.Person || r.Kind == EventKinds.Vehicle) && inGroup(r.TimeUtc))
                            / (double)Math.Max(1, dayCount[group]);
                        double moves = movements.Count(inGroup) / (double)Math.Max(1, dayCount[group]);
                        cells.Add(objects.ToString("0.0", German) + " / " + moves.ToString("0.0", German));
                    }
                    md.AppendLine("| " + h.ToString("00") + " Uhr | " + String.Join(" | ", cells) + " |");
                }
            }
            DateTime firstDay = DateTime.Now.Date.AddDays(1 - EventStore.HistoryDays);
            List<TypicalTimesRow> typical = Analysis.TypicalTimes(records, identities, firstDay, EventStore.HistoryDays, true);
            if (typical.Count > 0)
            {
                md.AppendLine();
                md.AppendLine("## Bekannte Fahrzeuge: typische Zeiten");
                md.AppendLine();
                md.AppendLine("Die bis zu vier häufigsten Tageszeiten, zu denen jedes Fahrzeug gesehen wurde (Ankunft, Abfahrt oder Erscheinen), " +
                    "getrennt nach Mo–Fr, Samstag und Sonntag; „an x/y Tagen“ = an wie vielen dieser Tage um diese Zeit.");
                md.AppendLine();
                md.AppendLine("| Fahrzeug | Tage | Gesehen an | Typische Zeiten |");
                md.AppendLine("|---|---|---|---|");
                foreach (TypicalTimesRow row in typical)
                    md.AppendLine("| " + Cell(row.Name) + " | " + row.GroupName + " | " + row.DaysSeen + " von " + row.GroupDays + " Tagen | " +
                        (row.Times.Count == 0 ? "–" : String.Join(", ", row.Times.Select(t => t.Clock + " Uhr" +
                        (t.Label == "gesehen" ? "" : " (" + t.Label + ")") + " an " + t.Days + "/" + row.GroupDays + " Tagen"))) + " |");
            }
            return md.ToString();
        }

        private static string Readme()
        {
            return "# Ereignisarchiv der Kamera-Aufzeichnung\n\n" +
                "Dieses Archiv entsteht automatisch. Es soll Menschen und KI-Assistenten (z. B. Claude) ermöglichen, die " +
                "Ereignisse später nach ungewöhnlichen Merkmalen zu untersuchen. Alle Zeiten sind Ortszeit mit Zeitzonenangabe.\n\n" +
                "## Aufbau\n\n" +
                "- `vergleichswerte.md` – typische Werte der letzten 28 Tage je Kamera: Ereignisse je Stunde (Mo–Fr, Sa, So), " +
                "übliche Verweildauer, die bis zu vier häufigsten Tageszeiten bekannter Fahrzeuge (Mo–Fr, Sa, So).\n" +
                "- `personen-und-fahrzeuge.md` / `.json` – angelernte Personen (Gesicht) und Fahrzeuge (Kennzeichen, Aussehen) mit Bild.\n" +
                "- `JJJJ-MM-TT/tag.md` – Tageszusammenfassung: Zahlen je Kamera, Auffälligkeiten, Zeitleiste aller Ereignisse.\n" +
                "- `JJJJ-MM-TT/ereignisse.json` und `ereignisse.csv` – alle Ereignisse des Tages als Daten.\n" +
                "- `JJJJ-MM-TT/uebersicht-N.jpg` – Übersichtsbilder mit je einem Bild pro Ereignis.\n" +
                "- `JJJJ-MM-TT/HH-MM-SS_Typ_Kamera_Kennung/` – ein Ordner je Ereignis:\n" +
                "  - `ereignis.json` – Beschreibung (Felder siehe unten)\n" +
                "  - `bild.jpg` – Kamerabild beim Erkennen, das Objekt ist farbig umrandet (gelb Person, blau Fahrzeug)\n" +
                "  - `objekt.jpg` – Ausschnitt der Person bzw. des Fahrzeugs; `gesicht.jpg` – Gesicht, falls erkannt\n" +
                "  - `verlauf.jpg` – bis zu 8 Bilder über die gesamte Dauer des Ereignisses mit Uhrzeit (zeigt Bewegung und Verhalten)\n" +
                "  - `clip.mp4` – Videoausschnitt (Personen, Fahrzeuge, Klingel), sofern eine Aufnahme lief\n\n" +
                "## Felder in `ereignis.json`\n\n" +
                "- `typ`: Person, Fahrzeug, Bewegung (Bildänderung ohne KI-Erkennung) oder Klingel (DoorBird).\n" +
                "- `beginn`, `ende`, `dauer_sekunden`: sichtbare Zeit des Objekts; bei Personen die Verweildauer.\n" +
                "- `status`: bekannt, unbekannt (angelernt, aber nicht benannt), nicht zuordenbar (z. B. Gesicht nicht sichtbar) " +
                "oder zu kurz im Bild (kürzer als die eingestellte Prüfzeit).\n" +
                "- `erkannt_als`: angelernte Person bzw. angelerntes Fahrzeug mit Name, erstmaliger Sichtung und Anzahl aller Sichtungen.\n" +
                "- `kennzeichen`: gelesenes Kennzeichen (Texterkennung, kann sich verlesen).\n" +
                "- `ankunft`, `abfahrt`: erkannte Ankunft bzw. Abfahrt eines Fahrzeugs.\n" +
                "- `hinweise`: automatische Auffälligkeiten, z. B. nachts, ungewöhnliche Uhrzeit, länger als üblich, erstmals gesehen, " +
                "unbekannt aber wiederkehrend, Kennzeichen neu.\n" +
                "- `originalclip`: Pfad der vollständigen Aufnahme (wird nach der eingestellten Frist gelöscht).\n\n" +
                "## Vorschlag für eine Untersuchung\n\n" +
                "1. `vergleichswerte.md` lesen, um das Übliche zu kennen.\n" +
                "2. Für einen Tag `tag.md` lesen: Zusammenfassung, Abschnitt „Auffälligkeiten“ und Zeitleiste mit den Vergleichswerten abgleichen.\n" +
                "3. `uebersicht-*.jpg` ansehen, um alle Ereignisse des Tages im Bild zu erfassen.\n" +
                "4. Für auffällige Ereignisse `verlauf.jpg`, `bild.jpg`, `objekt.jpg` und `ereignis.json` im Ereignisordner prüfen; " +
                "`clip.mp4` bei Bedarf in Einzelbilder zerlegen (z. B. mit ffmpeg).\n" +
                "5. Auf Muster achten: wiederkehrende Unbekannte, ungewöhnliche Uhrzeiten, langes Verweilen, Fahrzeuge ohne Ankunft/Abfahrt, " +
                "Häufungen an bestimmten Tagen.\n\n" +
                "Hinweis: Gesichtsmerkmale und Kennzeichen sind personenbezogene Daten. Das Archiv nur für das eigene Grundstück verwenden " +
                "und nicht weitergeben.\n";
        }

        // ---- helpers -------------------------------------------------------

        private static void Save(string folder, string name, byte[] data)
        {
            if (data == null || data.Length == 0) return;
            File.WriteAllBytes(Path.Combine(folder, name), data);
        }

        private static string Safe(string text)
        {
            StringBuilder safe = new StringBuilder();
            foreach (char c in text ?? "")
                safe.Append(Char.IsLetterOrDigit(c) ? c : '-');
            string result = Regex.Replace(safe.ToString(), "-{2,}", "-").Trim('-');
            return result.Length == 0 ? "Kamera" : result.Length > 30 ? result.Substring(0, 30) : result;
        }

        // Up to eight frames spread over the event, four per row, each with its time.
        internal static byte[] ContactSheet(List<TimedFrame> frames)
        {
            List<TimedFrame> chosen = new List<TimedFrame>();
            int count = Math.Min(8, frames.Count);
            for (int i = 0; i < count; i++)
                chosen.Add(frames[count == 1 ? 0 : (int)Math.Round(i * (frames.Count - 1) / (double)(count - 1))]);
            List<Bitmap> images = chosen.Select(f => ImageTools.Load(f.Jpeg)).ToList();
            try
            {
                Bitmap first = images.FirstOrDefault(i => i != null);
                if (first == null) return null;
                const int tileW = 400, caption = 22;
                int tileH = (int)Math.Round(tileW * first.Height / (double)first.Width);
                int columns = Math.Min(4, chosen.Count), rows = (chosen.Count + columns - 1) / columns;
                using (Bitmap sheet = new Bitmap(columns * tileW, rows * (tileH + caption), PixelFormat.Format24bppRgb))
                using (Graphics g = Graphics.FromImage(sheet))
                using (Font font = new Font("Segoe UI", 10f, FontStyle.Bold))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    for (int i = 0; i < chosen.Count; i++)
                    {
                        int x = (i % columns) * tileW, y = (i / columns) * (tileH + caption);
                        if (images[i] != null) g.DrawImage(images[i], x, y + caption, tileW, tileH);
                        g.DrawString((i + 1) + ") " + chosen[i].Utc.ToLocalTime().ToString("HH:mm:ss"), font, Brushes.Black, x + 4, y + 2);
                    }
                    return ImageTools.Jpeg(sheet, 82);
                }
            }
            finally { foreach (Bitmap b in images) if (b != null) b.Dispose(); }
        }
    }
}
