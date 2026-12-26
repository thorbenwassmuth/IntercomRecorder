using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;

namespace IntercomRecorder
{
    internal enum EventCategory { None, Pending, NotChecked, Unassigned, Unknown, Known }

    internal sealed class DwellSummary
    {
        public int WindowHours;
        public int CurrentCount;
        public double CurrentAverage;
        public int BaselineCount;
        public double BaselineAverage;
        public bool Comparable { get { return CurrentCount >= Analysis.MinCurrentStays &&
            BaselineCount >= Analysis.MinBaselineStays && BaselineAverage > 0; } }
        public double DeviationPercent
        { get { return BaselineAverage > 0 ? (CurrentAverage / BaselineAverage - 1) * 100 : 0; } }
    }

    internal sealed class HeatmapData
    {
        public DateTime[] Days;          // local dates, oldest first
        public int[,] Counts;            // [day, hour]
        public int[,] OnlineMinutes;     // [day, hour]; -1 for hours still to come
    }

    internal sealed class VisitRow
    {
        public string IdentityId;
        public string Name;
        public bool Known;
        public string Plate;
        public string Camera;
        public DateTime? ArrivalUtc;
        public DateTime? DepartureUtc;
        public EventRecord ArrivalEvent;
        public EventRecord DepartureEvent;
    }

    internal sealed class PlateRow
    {
        public string Plate;
        public string IdentityId;
        public string Name;
        public bool Known;
        public DateTime FirstUtc, LastUtc;
        public string Cameras;
        public List<CameraRecord> Sightings = new List<CameraRecord>();
    }

    // A time of day at which a vehicle is regularly seen.
    internal sealed class TypicalTime
    {
        public int Minute;          // local time of day in minutes
        public int Days;            // days with a sighting around this time
        public int Sightings;
        public int Arrivals, Departures;

        public string Label
        {
            get
            {
                if (Arrivals > Departures && Arrivals * 2 >= Sightings) return "Ankunft";
                if (Departures > Arrivals && Departures * 2 >= Sightings) return "Abfahrt";
                return "gesehen";
            }
        }

        public string Clock { get { return (Minute / 60).ToString("00") + ":" + (Minute % 60).ToString("00"); } }
    }

    // The up to four most frequent times of day of one vehicle on one kind of day.
    internal sealed class TypicalTimesRow
    {
        public string IdentityId, Name, Plate;
        public bool Known;
        public int Group;           // 0 Monday to Friday, 1 Saturday, 2 Sunday
        public int GroupDays;       // days of this kind in the period
        public int DaysSeen;
        public List<TypicalTime> Times = new List<TypicalTime>();   // by time of day
        public string GroupName { get { return Analysis.DayGroups[Group]; } }
    }

    // An event together with the name of its camera, for views across all cameras.
    internal sealed class CameraRecord
    {
        public string CameraName;
        public string CameraId;
        public EventRecord Record;
    }

    internal static class Analysis
    {
        public const int MinCurrentStays = 3, MinBaselineStays = 10;

        public static EventCategory Category(EventRecord r, IdentityStore identities)
        {
            if (r.Kind != EventKinds.Person && r.Kind != EventKinds.Vehicle) return EventCategory.None;
            if (!r.Checked && !r.Manual) return r.Finished ? EventCategory.NotChecked : EventCategory.Pending;
            IdentityInfo info = identities == null ? null : identities.Get(r.IdentityId);
            if (info == null) return EventCategory.Unassigned;
            return info.Known ? EventCategory.Known : EventCategory.Unknown;
        }

        public static string CategoryText(EventCategory category)
        {
            switch (category)
            {
                case EventCategory.Known: return "bekannt";
                case EventCategory.Unknown: return "unbekannt";
                case EventCategory.Unassigned: return "nicht zuordenbar";
                case EventCategory.NotChecked: return "zu kurz im Bild";
                case EventCategory.Pending: return "wird geprüft";
                default: return "";
            }
        }

        public static string Plate(EventRecord r, IdentityStore identities)
        {
            if (!String.IsNullOrEmpty(r.Plate)) return r.Plate;
            IdentityInfo info = identities == null ? null : identities.Get(r.IdentityId);
            return info != null && r.Kind == EventKinds.Vehicle ? info.Plate ?? "" : "";
        }

        public static DwellSummary Dwell(IEnumerable<EventRecord> events, DateTime utcNow, int windowHours)
        {
            windowHours = Math.Max(1, Math.Min(24 * 14, windowHours));
            return Dwell(events.Where(e => e.TimeUtc >= utcNow.AddDays(-EventStore.HistoryDays)), utcNow.AddHours(-windowHours), utcNow);
        }

        // Stays of persons in the period against all other stays passed in (the rest of the
        // stored 28 days).
        public static DwellSummary Dwell(IEnumerable<EventRecord> events, DateTime fromUtc, DateTime toUtc)
        {
            List<EventRecord> stays = events.Where(e => e.Kind == EventKinds.Person && e.Finished &&
                e.DurationSeconds > 0).ToList();
            List<double> current = stays.Where(e => e.TimeUtc >= fromUtc && e.TimeUtc <= toUtc)
                .Select(e => e.DurationSeconds).ToList();
            List<double> baseline = stays.Where(e => e.TimeUtc < fromUtc || e.TimeUtc > toUtc)
                .Select(e => e.DurationSeconds).ToList();
            return new DwellSummary { WindowHours = (int)Math.Round((toUtc - fromUtc).TotalHours),
                CurrentCount = current.Count, CurrentAverage = current.Count == 0 ? 0 : current.Average(),
                BaselineCount = baseline.Count, BaselineAverage = baseline.Count == 0 ? 0 : baseline.Average() };
        }

        public static HeatmapData Heatmap(IEnumerable<DateTime> utcTimes, int[,] onlineMinutes,
            DateTime firstLocalDay, int days)
        {
            HeatmapData data = new HeatmapData { Days = new DateTime[days], Counts = new int[days, 24],
                OnlineMinutes = onlineMinutes ?? new int[days, 24] };
            for (int d = 0; d < days; d++) data.Days[d] = firstLocalDay.Date.AddDays(d);
            foreach (DateTime utc in utcTimes)
            {
                DateTime local = utc.ToLocalTime();
                int d = (int)(local.Date - data.Days[0]).TotalDays;
                if (d >= 0 && d < days) data.Counts[d, local.Hour]++;
            }
            return data;
        }

        // Pairs arrivals and departures of each vehicle to visits, newest first.
        public static List<VisitRow> Visits(IEnumerable<CameraRecord> events, IdentityStore identities)
        {
            var points = new List<Tuple<DateTime, bool, CameraRecord, string>>();
            foreach (CameraRecord e in events)
            {
                if (e.Record.Kind != EventKinds.Vehicle) continue;
                string id = identities.Resolve(e.Record.IdentityId);
                if (id == null) continue;
                if (e.Record.HasArrival) points.Add(Tuple.Create(e.Record.ArrivalUtc, true, e, id));
                if (e.Record.HasDeparture) points.Add(Tuple.Create(e.Record.DepartureUtc, false, e, id));
            }
            List<VisitRow> rows = new List<VisitRow>();
            Dictionary<string, VisitRow> open = new Dictionary<string, VisitRow>();
            foreach (var point in points.OrderBy(p => p.Item1))
            {
                IdentityInfo info = identities.Get(point.Item4);
                VisitRow current;
                open.TryGetValue(point.Item4, out current);
                if (point.Item2)
                {
                    if (current != null) rows.Add(current); // arrival without seen departure
                    open[point.Item4] = NewVisit(info, point.Item3, point.Item1, true, identities);
                }
                else if (current != null)
                {
                    current.DepartureUtc = point.Item1;
                    current.DepartureEvent = point.Item3.Record;
                    rows.Add(current);
                    open.Remove(point.Item4);
                }
                else rows.Add(NewVisit(info, point.Item3, point.Item1, false, identities));
            }
            rows.AddRange(open.Values);
            return rows.OrderByDescending(r => r.ArrivalUtc ?? r.DepartureUtc).ToList();
        }

        private static VisitRow NewVisit(IdentityInfo info, CameraRecord e, DateTime time, bool arrival,
            IdentityStore identities)
        {
            VisitRow row = new VisitRow { IdentityId = info == null ? "" : info.Id,
                Name = info == null ? "?" : info.Name, Known = info != null && info.Known,
                Plate = Plate(e.Record, identities), Camera = e.CameraName };
            if (arrival) { row.ArrivalUtc = time; row.ArrivalEvent = e.Record; }
            else { row.DepartureUtc = time; row.DepartureEvent = e.Record; }
            return row;
        }

        public static readonly string[] DayGroups = { "Mo–Fr", "Samstag", "Sonntag" };

        public static int DayGroup(DateTime local)
        {
            return local.DayOfWeek == DayOfWeek.Saturday ? 1 : local.DayOfWeek == DayOfWeek.Sunday ? 2 : 0;
        }

        private sealed class Sighting
        {
            public DateTime Local;
            public int Arrivals, Departures, Count = 1;
            public int Minute { get { return (int)Local.TimeOfDay.TotalMinutes; } }
        }

        // The up to four most frequent times of day at which each vehicle was seen, separately
        // for Monday to Friday, Saturdays and Sundays of the period. A sighting is an arrival, a
        // departure or otherwise the time the vehicle appeared; sightings of the same vehicle
        // within ten minutes count once. Times are found where the sightings of many days lie
        // close together; a time counts by the number of days on which it occurred.
        public static List<TypicalTimesRow> TypicalTimes(IEnumerable<CameraRecord> events, IdentityStore identities,
            DateTime firstLocalDay, int days, bool knownOnly)
        {
            int[] groupDays = new int[3];
            for (int d = 0; d < days; d++) groupDays[DayGroup(firstLocalDay.Date.AddDays(d))]++;
            Dictionary<string, List<Sighting>> byVehicle = new Dictionary<string, List<Sighting>>();
            foreach (CameraRecord e in events)
            {
                if (e.Record.Kind != EventKinds.Vehicle) continue;
                string id = identities.Resolve(e.Record.IdentityId);
                if (id == null) continue;
                List<Sighting> list;
                if (!byVehicle.TryGetValue(id, out list)) byVehicle[id] = list = new List<Sighting>();
                if (e.Record.HasArrival) list.Add(new Sighting { Local = e.Record.ArrivalUtc.ToLocalTime(), Arrivals = 1 });
                if (e.Record.HasDeparture) list.Add(new Sighting { Local = e.Record.DepartureUtc.ToLocalTime(), Departures = 1 });
                if (!e.Record.HasArrival && !e.Record.HasDeparture) list.Add(new Sighting { Local = e.Record.TimeUtc.ToLocalTime() });
            }
            List<TypicalTimesRow> rows = new List<TypicalTimesRow>();
            foreach (KeyValuePair<string, List<Sighting>> vehicle in byVehicle)
            {
                IdentityInfo info = identities.Get(vehicle.Key);
                if (info == null || (knownOnly && !info.Known)) continue;
                // Several cameras or a car manoeuvring: one sighting within ten minutes.
                List<Sighting> merged = new List<Sighting>();
                foreach (Sighting s in vehicle.Value.OrderBy(s => s.Local))
                {
                    Sighting last = merged.Count == 0 ? null : merged[merged.Count - 1];
                    if (last != null && last.Local.Date == s.Local.Date && (s.Local - last.Local).TotalMinutes <= 10)
                    { last.Arrivals += s.Arrivals; last.Departures += s.Departures; last.Count++; }
                    else merged.Add(s);
                }
                for (int group = 0; group < 3; group++)
                {
                    List<Sighting> points = merged.Where(s => DayGroup(s.Local) == group).ToList();
                    if (points.Count == 0) continue;
                    TypicalTimesRow row = new TypicalTimesRow { IdentityId = info.Id, Name = info.Name, Known = info.Known,
                        Plate = info.Plate, Group = group, GroupDays = groupDays[group],
                        DaysSeen = points.Select(p => p.Local.Date).Distinct().Count() };
                    // A time seen only once is not typical when there were several such days.
                    int minimumDays = groupDays[group] >= 4 ? 2 : 1;
                    row.Times = Clusters(points).Where(t => t.Days >= minimumDays)
                        .OrderByDescending(t => t.Days).ThenByDescending(t => t.Sightings).Take(4)
                        .OrderBy(t => t.Minute).ToList();
                    rows.Add(row);
                }
            }
            return rows.OrderByDescending(r => r.Known).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(r => r.Group).ToList();
        }

        // Repeatedly takes the time of day where the remaining sightings lie closest together
        // (sum of a bell curve of 20 minutes around each sighting) and everything within 45
        // minutes of it; the time is the median of these sightings.
        private static List<TypicalTime> Clusters(List<Sighting> points)
        {
            List<TypicalTime> result = new List<TypicalTime>();
            List<Sighting> remaining = new List<Sighting>(points);
            const double sigma = 20, window = 45;
            while (remaining.Count > 0 && result.Count < 8)
            {
                Sighting peak = null;
                double best = -1;
                foreach (Sighting p in remaining)
                {
                    double density = remaining.Sum(q => Math.Exp(-Math.Pow(MinuteDistance(p.Minute, q.Minute), 2) / (2 * sigma * sigma)));
                    if (density > best + 1e-9) { best = density; peak = p; }
                }
                List<Sighting> members = remaining.Where(q => Math.Abs(MinuteDistance(peak.Minute, q.Minute)) <= window).ToList();
                List<int> offsets = members.Select(q => MinuteDistance(peak.Minute, q.Minute)).OrderBy(o => o).ToList();
                int median = offsets[offsets.Count / 2];
                if (offsets.Count % 2 == 0) median = (int)Math.Round((offsets[offsets.Count / 2 - 1] + offsets[offsets.Count / 2]) / 2.0);
                result.Add(new TypicalTime { Minute = ((peak.Minute + median) % 1440 + 1440) % 1440,
                    Days = members.Select(q => q.Local.Date).Distinct().Count(), Sightings = members.Count,
                    Arrivals = members.Count(q => q.Arrivals > q.Departures), Departures = members.Count(q => q.Departures > q.Arrivals) });
                remaining = remaining.Except(members).ToList();
            }
            return result;
        }

        // Signed distance from a to b in minutes around midnight (-720 .. 720).
        private static int MinuteDistance(int a, int b)
        {
            int d = ((b - a) % 1440 + 1440) % 1440;
            return d > 720 ? d - 1440 : d;
        }

        public static List<PlateRow> Plates(IEnumerable<CameraRecord> events, IdentityStore identities)
        {
            Dictionary<string, PlateRow> rows = new Dictionary<string, PlateRow>();
            foreach (CameraRecord e in events.OrderBy(x => x.Record.TimeUtc))
            {
                if (e.Record.Kind != EventKinds.Vehicle) continue;
                string plate = Plate(e.Record, identities);
                if (plate.Length == 0) continue;
                PlateRow row;
                if (!rows.TryGetValue(plate, out row))
                    rows[plate] = row = new PlateRow { Plate = plate, FirstUtc = e.Record.TimeUtc };
                row.LastUtc = e.Record.TimeUtc;
                row.Sightings.Add(e);
                IdentityInfo info = identities.Get(e.Record.IdentityId);
                if (info != null) { row.IdentityId = info.Id; row.Name = info.Name; row.Known = info.Known; }
            }
            foreach (PlateRow row in rows.Values)
                row.Cameras = String.Join(", ", row.Sightings.Select(s => s.CameraName).Distinct());
            return rows.Values.OrderByDescending(r => r.LastUtc).ToList();
        }
    }

    // Decides from the course of a vehicle track whether it arrived or left.
    internal static class VehicleMovement
    {
        private const float MinimumShift = 0.08f;

        public static void Classify(TrackMotion m, string setting, bool presentBefore,
            out DateTime arrival, out DateTime departure)
        {
            arrival = departure = DateTime.MinValue;
            if (m == null) return;
            if (m.ParkStartUtc.HasValue)
            {
                // Parked in view: the movement before parking is the arrival, the
                // movement after it the departure.
                if (Significant(m.FirstBox, m.ParkStartBox)) arrival = m.FirstUtc;
                if (m.ParkEndUtc.HasValue && !m.EndedBySessionStop &&
                    (Significant(m.ParkEndBox, m.LastBox) || m.EndedAtEdge))
                    departure = m.ParkEndUtc.Value;
                return;
            }
            if (m.EndedBySessionStop || (!Significant(m.FirstBox, m.LastBox) && !m.EndedAtEdge)) return;
            int direction = Direction(m.FirstBox, m.LastBox, setting);
            // Automatic mode: a sideways movement of a vehicle that is present counts as leaving.
            if (direction == 0 && setting == ArrivalDirections.Automatic && presentBefore) direction = -1;
            if (direction > 0) arrival = m.FirstUtc;
            else if (direction < 0) departure = m.FirstUtc;
        }

        private static bool Significant(RectangleF a, RectangleF b)
        {
            if (a.Width <= 0 || b.Width <= 0) return false;
            float ratio = Area(b) / Math.Max(1e-6f, Area(a));
            return Shift(a, b) >= MinimumShift || ratio >= 1.3f || ratio <= 1 / 1.3f;
        }

        // +1 arrival, -1 departure, 0 undecided.
        private static int Direction(RectangleF first, RectangleF last, string setting)
        {
            float ratio = Area(last) / Math.Max(1e-6f, Area(first));
            float dx = (last.X + last.Width / 2) - (first.X + first.Width / 2);
            float dy = (last.Y + last.Height / 2) - (first.Y + first.Height / 2);
            int sign;
            switch (setting)
            {
                case "Von der Kamera weg": sign = ratio <= 0.8f ? 1 : ratio >= 1.25f ? -1 : 0; break;
                case "Nach links": sign = dx <= -MinimumShift ? 1 : dx >= MinimumShift ? -1 : 0; break;
                case "Nach rechts": sign = dx >= MinimumShift ? 1 : dx <= -MinimumShift ? -1 : 0; break;
                case "Nach oben": sign = dy <= -MinimumShift ? 1 : dy >= MinimumShift ? -1 : 0; break;
                case "Nach unten": sign = dy >= MinimumShift ? 1 : dy <= -MinimumShift ? -1 : 0; break;
                default: sign = ratio >= 1.25f ? 1 : ratio <= 0.8f ? -1 : 0; break; // approaching = arriving
            }
            return sign;
        }

        private static float Area(RectangleF r) { return r.Width * r.Height; }

        private static float Shift(RectangleF a, RectangleF b)
        {
            float dx = (a.X + a.Width / 2) - (b.X + b.Width / 2), dy = (a.Y + a.Height / 2) - (b.Y + b.Height / 2);
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }
    }

    // Connects the events of one camera with the stores and the e-mail messages.
    internal sealed class CameraAnalytics
    {
        public readonly string CameraId;
        public readonly ActivityLog Activity;
        public readonly EventStore Events;
        private readonly IdentityStore identities;
        private readonly Func<CameraConfig> camera;
        private readonly Func<EmailNotifier> mailer;
        private readonly Action<string> status;

        public CameraAnalytics(string cameraId, ActivityLog activity, EventStore events, IdentityStore identities,
            Func<CameraConfig> camera, Func<EmailNotifier> mailer, Action<string> status)
        {
            CameraId = cameraId;
            Activity = activity;
            Events = events;
            this.identities = identities;
            this.camera = camera;
            this.mailer = mailer;
            this.status = status;
        }

        public event Action Changed;

        // Called for every finished event with its pictures (used by the event archive).
        public Action<EventRecord, EventPictures> Finished;

        private void ReportFinished(string eventId, EventPictures pictures)
        {
            Action<EventRecord, EventPictures> handler = Finished;
            if (handler == null || eventId == null) return;
            EventRecord record = Events.Get(eventId);
            if (record != null) handler(record, pictures);
        }

        private void RaiseChanged()
        {
            Action handler = Changed;
            if (handler != null) try { handler(); } catch (Exception) { }
        }

        // Errors in the analysis are reported but never interrupt the recording.
        private void Safely(string what, Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                if (status != null) status(what + " fehlgeschlagen: " + ex.Message);
            }
        }

        public string TrackStarted(TrackStart start)
        {
            string id = null;
            Safely("Ereignis speichern", delegate { id = Events.Begin(start.Utc, start.Kind, start.Thumbnail); });
            RaiseChanged();
            return id;
        }

        public void TrackReported(TrackReport report)
        {
            Safely("Ereignis auswerten", delegate { Evaluate(report); });
            RaiseChanged();
        }

        private void Evaluate(TrackReport report)
        {
            CameraConfig cam = camera();
            if (cam == null) return;
            EventRecord existing = Events.Get(report.EventId);
            DateTime arrival = existing == null ? DateTime.MinValue : existing.ArrivalUtc;
            DateTime departure = DateTime.MinValue;
            if (report.Kind == EventKinds.Vehicle && report.Motion != null && !String.IsNullOrEmpty(report.IdentityId))
            {
                DateTime a, d;
                VehicleMovement.Classify(report.Motion, cam.ArrivalDirection,
                    IsPresent(report.IdentityId, report.EventId), out a, out d);
                if (a != DateTime.MinValue) arrival = a;
                if (report.Final) departure = d;
            }
            Events.Update(new EventUpdate { Id = report.EventId, IdentityId = report.IdentityId ?? "",
                Plate = report.Plate ?? "", DurationSeconds = report.DurationSeconds, ArrivalUtc = arrival,
                DepartureUtc = departure, Finished = report.Final, Checked = report.Checked });
            if (report.Features != null) Events.SaveFeatures(report.EventId, report.Features);
            if (report.JustIdentified && report.Kind == EventKinds.Vehicle)
            {
                IdentityInfo info = identities.Get(report.IdentityId);
                bool known = info != null && info.Known;
                mailer().Notify(cam, new CameraEvent { CameraName = cam.Name, Kind = EventKinds.Vehicle,
                    Identified = true, Known = known, VehicleName = known ? info.Name : "",
                    Plate = Analysis.Plate(Events.Get(report.EventId) ?? new EventRecord(), identities),
                    Time = report.FirstUtc.ToLocalTime() });
            }
            if (report.Final && report.Kind == EventKinds.Person) CheckDwell(cam, report.LastUtc);
            if (report.Final) ReportFinished(report.EventId, report.Pictures);
        }

        private bool IsPresent(string identityId, string eventId)
        {
            string target = identities.Resolve(identityId);
            if (target == null) return false;
            EventRecord last = Events.LastMovementOf(id => identities.Resolve(id) == target, eventId);
            return last != null && last.HasArrival && (!last.HasDeparture || last.ArrivalUtc > last.DepartureUtc);
        }

        public string MotionStarted(DateTime utc, byte[] thumbnail)
        {
            string id = null;
            Safely("Ereignis speichern", delegate { id = Events.Begin(utc, EventKinds.Motion, thumbnail); });
            RaiseChanged();
            return id;
        }

        public void MotionEnded(string id, double seconds, EventPictures pictures)
        {
            Safely("Ereignis speichern", delegate {
                Events.Update(new EventUpdate { Id = id, DurationSeconds = seconds, Finished = true });
                ReportFinished(id, pictures);
            });
            RaiseChanged();
        }

        public void Doorbell(DateTime utc, byte[] jpeg)
        {
            Safely("Klingel-Ereignis", delegate
            {
                CameraConfig cam = camera();
                if (cam == null) return;
                byte[] thumbnail = null;
                EventPictures pictures = new EventPictures();
                using (Bitmap image = ImageTools.Load(jpeg))
                    if (image != null)
                    {
                        thumbnail = ImageTools.Thumbnail(image, null, Color.Empty, 480);
                        pictures.Detection = ImageTools.Thumbnail(image, null, Color.Empty, 1280);
                    }
                string id = Events.Begin(utc, EventKinds.Doorbell, thumbnail);
                Events.Update(new EventUpdate { Id = id, Finished = true });
                if (cam.EmailOnDoorbell) mailer().NotifyDoorbell(cam, utc.ToLocalTime(), jpeg);
                ReportFinished(id, pictures);
            });
            RaiseChanged();
        }

        private void CheckDwell(CameraConfig cam, DateTime utcNow)
        {
            if (!cam.EmailOnLongDwell) return;
            int hours = Math.Max(1, cam.DwellWindowHours);
            if (utcNow - Events.LastDwellAlertUtc < TimeSpan.FromHours(hours)) return;
            List<EventRecord> events = Events.Query(utcNow.AddDays(-EventStore.HistoryDays), utcNow);
            DwellSummary summary = Analysis.Dwell(events, utcNow, hours);
            if (!summary.Comparable || summary.DeviationPercent < cam.DwellThresholdPercent) return;
            Events.MarkDwellAlert(utcNow);
            List<ActivityImage> images = new List<ActivityImage>();
            foreach (EventRecord stay in events.Where(e => e.Kind == EventKinds.Person && e.Finished &&
                e.TimeUtc >= utcNow.AddHours(-hours)).OrderByDescending(e => e.DurationSeconds).Take(5))
                try
                {
                    if (File.Exists(stay.ImagePath))
                        images.Add(new ActivityImage { TimeUtc = stay.TimeUtc, Jpeg = File.ReadAllBytes(stay.ImagePath) });
                }
                catch (IOException) { }
            mailer().NotifyLongDwell(cam, summary, images);
        }
    }
}
