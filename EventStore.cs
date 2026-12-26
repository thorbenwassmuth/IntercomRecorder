using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace IntercomRecorder
{
    internal static class EventKinds
    {
        public const string Person = "Person";
        public const string Vehicle = "Fahrzeug";
        public const string Motion = "Bewegung";
        public const string Doorbell = "Klingel";
    }

    internal sealed class EventRecord
    {
        public string Id;
        public string CameraId;
        public DateTime TimeUtc;
        public string Kind;
        public string IdentityId = "";
        public string Plate = "";
        public double DurationSeconds;
        public DateTime ArrivalUtc;
        public DateTime DepartureUtc;
        public bool Finished;
        // Known/unknown was checked (the object was visible long enough).
        public bool Checked;
        // The person or vehicle was assigned by the user; the recognition does not change it.
        public bool Manual;
        public string ImagePath;

        public bool HasArrival { get { return ArrivalUtc != DateTime.MinValue; } }
        public bool HasDeparture { get { return DepartureUtc != DateTime.MinValue; } }

        public EventRecord Copy() { return (EventRecord)MemberwiseClone(); }
    }

    internal sealed class EventUpdate
    {
        public string Id;
        public string IdentityId;
        public string Plate;
        public double DurationSeconds;
        public DateTime ArrivalUtc;
        public DateTime DepartureUtc;
        public bool Finished;
        public bool Checked;
        public bool Manual;
    }

    // What the recognition saw of one event: face features or vehicle appearance, the
    // picture of the face or vehicle and the plate. Kept so that the user can assign the
    // event later and the recognition learns from it.
    internal sealed class EventFeatures
    {
        public float[] Face;
        public VehicleLook Look;
        public string Plate = "";
        public byte[] Crop;
        public float Quality;

        public bool HasFeatures { get { return Face != null || Look != null || !String.IsNullOrEmpty(Plate); } }
    }

    // Time span of one recorded clip; Name is the file name without extension.
    internal sealed class ClipSpan
    {
        public string Name;
        public DateTime StartUtc, EndUtc;
    }

    // Detected events of one camera for the last 28 days with a small picture each.
    // Text lines are appended; the file is compacted once a day.
    internal sealed class EventStore
    {
        public const int HistoryDays = 28;
        private readonly object gate = new object();
        private readonly string cameraId;
        private readonly string filePath;
        private readonly string imageRoot;
        private readonly Action<string> report;
        private readonly Dictionary<string, EventRecord> records = new Dictionary<string, EventRecord>();
        private readonly Dictionary<string, ClipSpan> clips = new Dictionary<string, ClipSpan>(StringComparer.OrdinalIgnoreCase);
        private DateTime lastDwellAlertUtc;
        private DateTime lastCompactUtc;
        private bool errorReported;

        public EventStore(string cameraId, Action<string> report, string root = null)
        {
            this.cameraId = cameraId;
            this.report = report;
            string safe = AppPaths.SafeId(cameraId);
            string folder = Path.Combine(root ?? AppPaths.DataRoot, "events");
            filePath = Path.Combine(folder, safe + ".log");
            imageRoot = Path.Combine(folder, safe);
            Load();
        }

        public string CameraId { get { return cameraId; } }

        public DateTime LastDwellAlertUtc { get { lock (gate) return lastDwellAlertUtc; } }

        public string Begin(DateTime utc, string kind, byte[] image)
        {
            string id = utc.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) +
                Guid.NewGuid().ToString("N").Substring(0, 6);
            EventRecord record = new EventRecord { Id = id, CameraId = cameraId, TimeUtc = utc, Kind = kind,
                ImagePath = ImagePath(id, utc) };
            if (image != null && image.Length > 0)
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(record.ImagePath));
                    File.WriteAllBytes(record.ImagePath, image);
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                    ReportError(ex);
                }
            lock (gate)
            {
                records[id] = record;
                Append("E\t" + id + "\t" + utc.Ticks + "\t" + kind);
            }
            return id;
        }

        public void Update(EventUpdate update)
        {
            if (update == null || update.Id == null) return;
            lock (gate)
            {
                EventRecord record;
                if (!records.TryGetValue(update.Id, out record)) return;
                // An assignment by the user stays, even while the object is still followed.
                if (record.Manual)
                {
                    update.IdentityId = record.IdentityId;
                    update.Manual = true;
                    update.Checked = true;
                }
                Apply(record, update);
                Append(UpdateLine(record));
            }
        }

        // Assignment of an event to a person or vehicle (empty = none).
        public void SetIdentity(string eventId, string identityId, bool manual)
        {
            lock (gate)
            {
                EventRecord record;
                if (!records.TryGetValue(eventId ?? "", out record)) return;
                record.IdentityId = identityId ?? "";
                record.Manual = manual;
                record.Checked = true;
                Append(UpdateLine(record));
            }
        }

        private static void Apply(EventRecord record, EventUpdate update)
        {
            record.IdentityId = update.IdentityId ?? "";
            record.Plate = update.Plate ?? "";
            record.DurationSeconds = Math.Max(0, update.DurationSeconds);
            record.ArrivalUtc = update.ArrivalUtc;
            record.DepartureUtc = update.DepartureUtc;
            record.Finished = update.Finished;
            record.Checked = update.Checked;
            record.Manual = update.Manual;
        }

        private static string UpdateLine(EventRecord r)
        {
            return "U\t" + r.Id + "\t" + Clean(r.IdentityId) + "\t" + Clean(r.Plate) + "\t" +
                r.DurationSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "\t" +
                r.ArrivalUtc.Ticks + "\t" + r.DepartureUtc.Ticks + "\t" + (r.Finished ? "1" : "0") + "\t" +
                (r.Checked ? "1" : "0") + "\t" + (r.Manual ? "1" : "0");
        }

        // ---- clips ---------------------------------------------------------

        public void AddClip(string name, DateTime startUtc, DateTime endUtc)
        {
            if (String.IsNullOrEmpty(name) || endUtc < startUtc) return;
            lock (gate)
            {
                clips[name] = new ClipSpan { Name = name, StartUtc = startUtc, EndUtc = endUtc };
                Append(ClipLine(clips[name]));
            }
        }

        public List<ClipSpan> Clips()
        {
            lock (gate) return clips.Values.OrderBy(c => c.StartUtc).ToList();
        }

        private static string ClipLine(ClipSpan c)
        {
            return "K\t" + Clean(c.Name) + "\t" + c.StartUtc.Ticks + "\t" + c.EndUtc.Ticks;
        }

        // ---- features ------------------------------------------------------

        private string FeaturePath(EventRecord r) { return Path.ChangeExtension(r.ImagePath, ".merkmale"); }
        private string CropPath(EventRecord r) { return Path.ChangeExtension(r.ImagePath, null) + "-objekt.jpg"; }

        public void SaveFeatures(string eventId, EventFeatures features)
        {
            if (features == null) return;
            EventRecord r = Get(eventId);
            if (r == null || String.IsNullOrEmpty(r.ImagePath)) return;
            StringBuilder text = new StringBuilder("V\t1\n");
            if (features.Face != null) text.Append("F\t").Append(Vectors.ToBase64(features.Face)).Append('\n');
            if (features.Look != null) text.Append("L\t").Append(features.Look.Serialize()).Append('\n');
            if (!String.IsNullOrEmpty(features.Plate)) text.Append("P\t").Append(Clean(features.Plate)).Append('\n');
            text.Append("Q\t").Append(features.Quality.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(r.ImagePath));
                File.WriteAllText(FeaturePath(r), text.ToString(), new UTF8Encoding(false));
                if (features.Crop != null && features.Crop.Length > 0) File.WriteAllBytes(CropPath(r), features.Crop);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                ReportError(ex);
            }
        }

        // Null when nothing was stored (older events or nothing recognisable).
        public EventFeatures LoadFeatures(string eventId)
        {
            EventRecord r = Get(eventId);
            if (r == null || String.IsNullOrEmpty(r.ImagePath)) return null;
            EventFeatures features = new EventFeatures();
            try
            {
                string path = FeaturePath(r);
                if (File.Exists(path))
                    foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        string[] p = line.Split('\t');
                        if (p.Length < 2) continue;
                        if (p[0] == "F") { float[] face = Vectors.FromBase64(p[1]); if (face.Length == 128) features.Face = face; }
                        else if (p[0] == "L") features.Look = VehicleLook.Parse(p[1]);
                        else if (p[0] == "P") features.Plate = p[1];
                        else if (p[0] == "Q") Single.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out features.Quality);
                    }
                if (File.Exists(CropPath(r))) features.Crop = File.ReadAllBytes(CropPath(r));
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException) && !(ex is FormatException)) throw;
                return null;
            }
            return features.HasFeatures || features.Crop != null ? features : null;
        }

        public List<EventRecord> Query(DateTime fromUtc, DateTime toUtc)
        {
            lock (gate)
                return records.Values.Where(r => r.TimeUtc >= fromUtc && r.TimeUtc <= toUtc)
                    .OrderBy(r => r.TimeUtc).Select(r => r.Copy()).ToList();
        }

        public EventRecord Get(string id)
        {
            lock (gate)
            {
                EventRecord record;
                return records.TryGetValue(id ?? "", out record) ? record.Copy() : null;
            }
        }

        // Latest arrival or departure of one identity, used to decide whether the vehicle is present.
        public EventRecord LastMovementOf(Func<string, bool> sameIdentity, string excludeEventId)
        {
            lock (gate)
                return records.Values.Where(r => r.Id != excludeEventId && (r.HasArrival || r.HasDeparture) &&
                    !String.IsNullOrEmpty(r.IdentityId) && sameIdentity(r.IdentityId))
                    .OrderByDescending(r => r.HasDeparture && r.DepartureUtc > r.ArrivalUtc ? r.DepartureUtc : r.ArrivalUtc)
                    .Select(r => r.Copy()).FirstOrDefault();
        }

        public void MarkDwellAlert(DateTime utc)
        {
            lock (gate)
            {
                lastDwellAlertUtc = utc;
                Append("W\t" + utc.Ticks);
            }
        }

        public void Prune(DateTime utcNow)
        {
            lock (gate)
            {
                if (utcNow - lastCompactUtc < TimeSpan.FromDays(1)) return;
                lastCompactUtc = utcNow;
                DateTime cutoff = utcNow.AddDays(-HistoryDays);
                foreach (string id in records.Values.Where(r => r.TimeUtc < cutoff).Select(r => r.Id).ToList())
                    records.Remove(id);
                foreach (string name in clips.Values.Where(c => c.EndUtc < cutoff).Select(c => c.Name).ToList())
                    clips.Remove(name);
                try
                {
                    if (File.Exists(filePath))
                    {
                        StringBuilder text = new StringBuilder();
                        foreach (EventRecord r in records.Values.OrderBy(r => r.TimeUtc))
                        {
                            text.Append("E\t").Append(r.Id).Append('\t').Append(r.TimeUtc.Ticks)
                                .Append('\t').Append(r.Kind).Append('\n');
                            text.Append(UpdateLine(r)).Append('\n');
                        }
                        foreach (ClipSpan c in clips.Values.OrderBy(c => c.StartUtc)) text.Append(ClipLine(c)).Append('\n');
                        if (lastDwellAlertUtc >= cutoff) text.Append("W\t").Append(lastDwellAlertUtc.Ticks).Append('\n');
                        string temporary = filePath + ".new";
                        File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(false));
                        File.Replace(temporary, filePath, null);
                    }
                    if (Directory.Exists(imageRoot))
                        foreach (string day in Directory.GetDirectories(imageRoot))
                        {
                            DateTime date;
                            if (DateTime.TryParseExact(Path.GetFileName(day), "yyyyMMdd", CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date) &&
                                date < cutoff.Date.AddDays(-1))
                                Directory.Delete(day, true);
                        }
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                    ReportError(ex);
                }
            }
        }

        public void DeleteAll()
        {
            lock (gate)
            {
                records.Clear();
                clips.Clear();
                if (File.Exists(filePath)) File.Delete(filePath);
                if (Directory.Exists(imageRoot)) Directory.Delete(imageRoot, true);
            }
        }

        private string ImagePath(string id, DateTime utc)
        {
            return Path.Combine(imageRoot, utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture), id + ".jpg");
        }

        private static string Clean(string value)
        { return (value ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }

        private void Append(string line)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath));
                File.AppendAllText(filePath, line + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                ReportError(ex);
            }
        }

        private void ReportError(Exception ex)
        {
            if (errorReported) return;
            errorReported = true;
            if (report != null) report("Ereignisprotokoll konnte nicht geschrieben werden: " + ex.Message);
        }

        private void Load()
        {
            if (!File.Exists(filePath)) return;
            DateTime cutoff = DateTime.UtcNow.AddDays(-HistoryDays);
            try
            {
                foreach (string line in File.ReadLines(filePath, Encoding.UTF8))
                {
                    string[] p = line.Split('\t');
                    long ticks;
                    EventRecord record;
                    if (p[0] == "E" && p.Length >= 4 && Int64.TryParse(p[2], out ticks))
                    {
                        DateTime utc = new DateTime(ticks, DateTimeKind.Utc);
                        if (utc < cutoff) continue;
                        records[p[1]] = new EventRecord { Id = p[1], CameraId = cameraId, TimeUtc = utc,
                            Kind = p[3], ImagePath = ImagePath(p[1], utc) };
                    }
                    else if (p[0] == "U" && p.Length >= 8 && records.TryGetValue(p[1], out record))
                    {
                        double duration;
                        long arrival, departure;
                        Double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
                        Int64.TryParse(p[5], out arrival);
                        Int64.TryParse(p[6], out departure);
                        Apply(record, new EventUpdate { Id = p[1], IdentityId = p[2], Plate = p[3],
                            DurationSeconds = duration,
                            ArrivalUtc = new DateTime(Math.Max(0, arrival), DateTimeKind.Utc),
                            DepartureUtc = new DateTime(Math.Max(0, departure), DateTimeKind.Utc),
                            Finished = p[7] == "1", Checked = p.Length >= 9 && p[8] == "1",
                            Manual = p.Length >= 10 && p[9] == "1" });
                    }
                    else if (p[0] == "K" && p.Length >= 4)
                    {
                        long start, end;
                        if (Int64.TryParse(p[2], out start) && Int64.TryParse(p[3], out end) &&
                            new DateTime(end, DateTimeKind.Utc) >= cutoff)
                            clips[p[1]] = new ClipSpan { Name = p[1], StartUtc = new DateTime(start, DateTimeKind.Utc),
                                EndUtc = new DateTime(end, DateTimeKind.Utc) };
                    }
                    else if (p[0] == "W" && p.Length >= 2 && Int64.TryParse(p[1], out ticks))
                        lastDwellAlertUtc = new DateTime(ticks, DateTimeKind.Utc);
                }
                // Events still open when the program ended count as finished.
                foreach (EventRecord r in records.Values) r.Finished = true;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                ReportError(ex);
            }
        }
    }
}
