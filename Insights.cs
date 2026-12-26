using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace IntercomRecorder
{
    internal enum Level { Unknown, Normal, Elevated, High }

    // A camera together with its stored events and activity.
    internal sealed class CameraData
    {
        public CameraConfig Camera;
        public CameraAnalytics Analytics;
    }

    internal sealed class LightResult
    {
        public string Title;
        public Level Level;
        public string Value = "";
        public string Note = "";
        public List<string> Details = new List<string>();
        public string CameraId;
    }

    // Typical values of a camera over the last 28 days, used for comparisons.
    internal sealed class Baseline
    {
        public DateTime ComputedUtc;
        public int Days;                      // days with stored events
        public int[,] KindHours;              // [kind index, hour] events in 28 days
        public int Stays;                     // finished person stays
        public double StayAverage;
        public double StayP95;
        public HashSet<string> Plates = new HashSet<string>();
    }

    internal static class Insights
    {
        private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
        private static readonly string[] Kinds = { EventKinds.Person, EventKinds.Vehicle, EventKinds.Motion, EventKinds.Doorbell };
        private static readonly Dictionary<string, Baseline> cache = new Dictionary<string, Baseline>();

        public static string LevelText(Level level)
        {
            switch (level)
            {
                case Level.Normal: return "normal";
                case Level.Elevated: return "erhöht";
                case Level.High: return "stark erhöht";
                default: return "keine Vergleichswerte";
            }
        }

        private static Level Max(Level a, Level b) { return (int)a >= (int)b ? a : b; }

        // ---- status lights -------------------------------------------------

        public static LightResult Activity(List<CameraData> cameras, DateTime utcNow)
        {
            LightResult light = new LightResult { Title = "Aktivität heute", Level = Level.Unknown };
            double worst = Double.MinValue;
            Level worstLevel = Level.Unknown;
            foreach (CameraData c in cameras)
            {
                DayComparison d = c.Analytics.Activity.CompareToday(utcNow);
                double p = Math.Max(1, c.Camera.HighActivityThresholdPercent) / 100.0;
                Level level;
                if (d.WindowMinutes < 60 || d.ComparisonDays < 2) level = Level.Unknown;
                else if (d.Today >= d.Usual * (1 + 2 * p) && d.Today - d.Usual >= 10) level = Level.High;
                else if (d.Today >= d.Usual * (1 + p) && d.Today - d.Usual >= 5) level = Level.Elevated;
                else level = Level.Normal;
                double change = d.Usual > 0 ? (d.Today / d.Usual - 1) * 100 : 0;
                light.Details.Add(c.Camera.Name + ": " + d.Today + " Bewegungen seit 0 Uhr" +
                    (d.ComparisonDays >= 2 ? ", üblich " + d.Usual.ToString("0", German) + " (Ø " + d.ComparisonDays + " " +
                        d.DayGroup + ")" + (d.Usual > 0 ? ", " + Signed(change) + " %" : "") : ", noch zu wenig Vergleichstage") +
                    (d.CoverageToday < 0.8 && d.WindowMinutes >= 60 ? " · heute nur " + (d.CoverageToday * 100).ToString("0") + " % Videozeit" : "") +
                    " – " + LevelText(level));
                // The camera with the highest level (and, at equal level, the largest increase) is shown.
                if (level != Level.Unknown && ((int)level > (int)worstLevel || (level == worstLevel && change > worst)))
                {
                    worstLevel = level;
                    light.Level = level;
                    worst = change;
                    light.CameraId = c.Camera.Id;
                    light.Value = d.Usual > 0 ? Signed(change) + " %" : d.Today.ToString();
                    light.Note = c.Camera.Name + ": " + d.Today + " statt üblich " + d.Usual.ToString("0", German);
                }
            }
            if (light.Level == Level.Unknown) { light.Value = "–"; light.Note = "noch zu wenig Vergleichstage"; }
            return light;
        }

        public static LightResult Dwell(List<CameraData> cameras, IdentityStore identities, DateTime utcNow)
        {
            LightResult light = new LightResult { Title = "Verweildauer heute", Level = Level.Unknown };
            DateTime todayUtc = ActivityLog.LocalToUtc(utcNow.ToLocalTime().Date);
            foreach (CameraData c in cameras)
            {
                Baseline b = BaselineFor(c, utcNow);
                List<EventRecord> today = c.Analytics.Events.Query(todayUtc, utcNow)
                    .Where(e => e.Kind == EventKinds.Person && e.Finished && e.DurationSeconds > 0).ToList();
                if (b.Stays < 10)
                {
                    light.Details.Add(c.Camera.Name + ": " + today.Count + " Aufenthalte heute, noch zu wenig Vergleichswerte");
                    continue;
                }
                double q = Math.Max(1, c.Camera.DwellThresholdPercent) / 100.0;
                double average = today.Count == 0 ? 0 : today.Average(e => e.DurationSeconds);
                double longest = today.Count == 0 ? 0 : today.Max(e => e.DurationSeconds);
                Level level = Level.Normal;
                if (longest > Math.Max(120, b.StayP95 * 3) || (today.Count >= 3 && average >= b.StayAverage * (1 + 2 * q)))
                    level = Level.High;
                else if (longest > Math.Max(60, b.StayP95 * 1.5) || (today.Count >= 3 && average >= b.StayAverage * (1 + q)))
                    level = Level.Elevated;
                light.Details.Add(c.Camera.Name + ": " + today.Count + " Aufenthalte, Ø " + Format.Duration(average) +
                    ", längster " + Format.Duration(longest) + " – üblich Ø " + Format.Duration(b.StayAverage) +
                    ", 95 % kürzer als " + Format.Duration(b.StayP95) + " – " + LevelText(level));
                if ((int)level > (int)light.Level || light.Level == Level.Unknown)
                {
                    light.Level = level;
                    light.CameraId = c.Camera.Id;
                    bool longStay = longest > Math.Max(60, b.StayP95 * 1.5);
                    light.Value = longStay ? Format.Duration(longest) : today.Count == 0 ? "–" : "Ø " + Format.Duration(average);
                    light.Note = longStay ? c.Camera.Name + ": längster Aufenthalt, üblich bis " + Format.Duration(b.StayP95)
                        : c.Camera.Name + ": üblich Ø " + Format.Duration(b.StayAverage);
                }
            }
            if (light.Level == Level.Unknown) { light.Value = "–"; light.Note = "noch zu wenig Vergleichswerte"; }
            return light;
        }

        // Last night 22-6 h (or the current night so far) against the seven nights before.
        public static LightResult Night(List<CameraData> cameras, IdentityStore identities, DateTime utcNow)
        {
            LightResult light = new LightResult { Title = "Letzte Nacht", Level = Level.Unknown };
            DateTime nowLocal = utcNow.ToLocalTime();
            DateTime nightEndDay = nowLocal.Hour >= 22 ? nowLocal.Date.AddDays(1) : nowLocal.Date;
            int totalCount = 0, totalUnknown = 0;
            foreach (CameraData c in cameras)
            {
                Func<DateTime, int[]> count = delegate(DateTime endDay)
                {
                    DateTime from = ActivityLog.LocalToUtc(endDay.AddHours(-2));
                    DateTime to = ActivityLog.LocalToUtc(endDay.AddHours(6));
                    if (to > utcNow) to = utcNow;
                    List<EventRecord> e = c.Analytics.Events.Query(from, to)
                        .Where(r => r.Kind == EventKinds.Person || r.Kind == EventKinds.Vehicle).ToList();
                    int online = c.Analytics.Activity.OnlineMinutes(from, to);
                    int minutes = (int)Math.Max(1, (to - from).TotalMinutes);
                    return new[] { e.Count, e.Count(r => r.Kind == EventKinds.Person &&
                        Analysis.Category(r, identities) != EventCategory.Known), online * 100 / minutes };
                };
                int[] tonight = count(nightEndDay);
                List<int[]> previous = new List<int[]>();
                for (int ago = 1; ago <= 7; ago++)
                {
                    int[] night = count(nightEndDay.AddDays(-ago));
                    if (night[2] >= 50) previous.Add(night);
                }
                totalCount += tonight[0];
                totalUnknown += tonight[1];
                if (previous.Count < 3)
                {
                    light.Details.Add(c.Camera.Name + ": " + tonight[0] + " Personen/Fahrzeuge, noch zu wenig Vergleichsnächte");
                    continue;
                }
                double usual = previous.Average(n => n[0]), usualUnknown = previous.Average(n => n[1]);
                Level level = Level.Normal;
                if (tonight[0] >= usual * 3 + 5 || (tonight[1] >= 3 && usualUnknown < 0.5)) level = Level.High;
                else if (tonight[0] >= usual * 2 + 2 || (tonight[1] >= 1 && usualUnknown < 0.3)) level = Level.Elevated;
                light.Details.Add(c.Camera.Name + ": " + tonight[0] + " Personen/Fahrzeuge, davon " + tonight[1] +
                    " unbekannte Personen – üblich " + usual.ToString("0.0", German) + " bzw. " +
                    usualUnknown.ToString("0.0", German) + " – " + LevelText(level));
                if ((int)level > (int)light.Level || light.Level == Level.Unknown)
                {
                    light.Level = level;
                    light.CameraId = c.Camera.Id;
                    light.Note = c.Camera.Name + ": üblich " + usual.ToString("0.0", German) + " je Nacht";
                }
            }
            light.Value = light.Level == Level.Unknown ? "–" : totalCount + (totalUnknown > 0 ? " (" + totalUnknown + " unbek.)" : "");
            if (light.Level == Level.Unknown) light.Note = "noch zu wenig Vergleichsnächte";
            return light;
        }

        private static string Signed(double value)
        { return (value >= 0 ? "+" : "−") + Math.Abs(value).ToString("0", German); }

        // ---- typical values and hints per event ---------------------------

        public static Baseline BaselineFor(CameraData c, DateTime utcNow)
        {
            lock (cache)
            {
                Baseline cached;
                if (cache.TryGetValue(c.Camera.Id, out cached) && (utcNow - cached.ComputedUtc).TotalMinutes < 10)
                    return cached;
            }
            DateTime todayUtc = ActivityLog.LocalToUtc(utcNow.ToLocalTime().Date);
            List<EventRecord> history = c.Analytics.Events.Query(todayUtc.AddDays(-EventStore.HistoryDays), todayUtc);
            Baseline b = new Baseline { ComputedUtc = utcNow, KindHours = new int[Kinds.Length, 24] };
            b.Days = history.Select(e => e.TimeUtc.ToLocalTime().Date).Distinct().Count();
            foreach (EventRecord e in history)
            {
                int k = Array.IndexOf(Kinds, e.Kind);
                if (k >= 0) b.KindHours[k, e.TimeUtc.ToLocalTime().Hour]++;
                if (!String.IsNullOrEmpty(e.Plate)) b.Plates.Add(e.Plate);
            }
            List<double> stays = history.Where(e => e.Kind == EventKinds.Person && e.Finished && e.DurationSeconds > 0)
                .Select(e => e.DurationSeconds).OrderBy(s => s).ToList();
            b.Stays = stays.Count;
            if (stays.Count > 0)
            {
                b.StayAverage = stays.Average();
                b.StayP95 = stays[Math.Min(stays.Count - 1, (int)Math.Ceiling(stays.Count * 0.95) - 1)];
            }
            lock (cache) cache[c.Camera.Id] = b;
            return b;
        }

        public static List<string> Hints(EventRecord r, CameraData c, IdentityStore identities, DateTime utcNow)
        {
            List<string> hints = new List<string>();
            Baseline b = BaselineFor(c, utcNow);
            DateTime local = r.TimeUtc.ToLocalTime();
            if (local.Hour >= 22 || local.Hour < 6) hints.Add("nachts");
            int k = Array.IndexOf(Kinds, r.Kind);
            if (k >= 0 && b.Days >= 7)
            {
                int around = 0;
                for (int h = -1; h <= 1; h++) around += b.KindHours[k, (local.Hour + h + 24) % 24];
                if (around <= 1) hints.Add("ungewöhnliche Uhrzeit (sonst fast nie " + r.Kind + " um " + local.Hour + " Uhr)");
            }
            if (r.Kind == EventKinds.Person && b.Stays >= 10 && r.DurationSeconds > Math.Max(60, b.StayP95 * 1.5))
                hints.Add("länger als üblich (" + Format.Duration(r.DurationSeconds) + ", sonst meist unter " +
                    Format.Duration(b.StayP95) + ")");
            IdentityInfo info = identities == null ? null : identities.Get(r.IdentityId);
            if (info != null && !info.Known)
            {
                // The first sighting of an identity is the event it was created from.
                if (r.TimeUtc <= info.FirstSeenUtc.AddSeconds(1)) hints.Add("erstmals gesehen");
                else if (info.TotalCount >= 3 && (r.TimeUtc - info.FirstSeenUtc).TotalDays >= 1)
                    hints.Add("unbekannt, aber wiederkehrend (" + info.TotalCount + "× seit " +
                        info.FirstSeenUtc.ToLocalTime().ToString("dd.MM.") + ")");
            }
            string plate = Analysis.Plate(r, identities);
            if (plate.Length > 0 && !b.Plates.Contains(plate) && (info == null || !info.Known))
                hints.Add("Kennzeichen in den letzten 28 Tagen nicht gesehen");
            if (r.Kind == EventKinds.Doorbell) hints.Add("Klingel");
            return hints;
        }
    }
}
