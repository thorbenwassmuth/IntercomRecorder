using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace IntercomRecorder
{
    internal sealed class ActivitySnapshot
    {
        public int[] Hours = new int[24];
        public string[] HourLabels = new string[24];
        public int LastSevenDays;
        public double DailyAverage;
    }

    internal sealed class DayComparison
    {
        public int Today;
        public double Usual;
        public int ComparisonDays;
        public int WindowMinutes;
        public double CoverageToday;
        public string DayGroup;
    }

    internal sealed class ActivityAlert
    {
        public DateTime TimeLocal;
        public int CurrentCount;
        public double Baseline;
        public double IncreasePercent;
        public string DayGroup;
        public int ComparisonDays;
        public int WindowMinutes;
    }

    // One durable activity file per camera. Heartbeats identify complete historical
    // hours, so downtime is not mistaken for a quiet day in the alert baseline.
    internal sealed class ActivityLog
    {
        private const int HistoryDays = 28;
        private readonly object gate = new object();
        private readonly string filePath;
        private readonly Action<string> report;
        private readonly List<DateTime> movements = new List<DateTime>();
        private readonly HashSet<DateTime> onlineMinutes = new HashSet<DateTime>();
        private DateTime lastAlertUtc;
        private DateTime lastCompactUtc;
        private bool fileErrorReported;

        public ActivityLog(string cameraId, Action<string> report, string directory = null)
        {
            this.report = report;
            string root = directory ?? Path.Combine(AppPaths.DataRoot, "activity");
            string safeId = new string((cameraId ?? "").Where(c =>
                Char.IsLetterOrDigit(c) || c == '-').ToArray());
            if (safeId.Length == 0) throw new ArgumentException("Ungültige Kamera-ID.");
            filePath = Path.Combine(root, safeId + ".log");
            Load();
        }

        private static DateTime Minute(DateTime utc)
        { return new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, DateTimeKind.Utc); }

        private static DateTime Utc(DateTime time)
        { return time.Kind == DateTimeKind.Utc ? time : time.ToUniversalTime(); }

        private void Load()
        {
            if (!File.Exists(filePath)) return;
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-HistoryDays);
                foreach (string line in File.ReadLines(filePath, Encoding.UTF8))
                {
                    if (line.Length < 3 || line[1] != '\t') continue;
                    DateTime time;
                    if (!DateTime.TryParseExact(line.Substring(2), "o",
                        CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out time))
                        continue;
                    time = Utc(time);
                    if (time < cutoff || time > DateTime.UtcNow.AddHours(1)) continue;
                    if (line[0] == 'M') movements.Add(time);
                    else if (line[0] == 'H') onlineMinutes.Add(Minute(time));
                    else if (line[0] == 'A' && time > lastAlertUtc) lastAlertUtc = time;
                }
                movements.Sort();
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException) ReportFileError(ex);
                else throw;
            }
        }

        private void ReportFileError(Exception ex)
        {
            if (fileErrorReported) return;
            fileErrorReported = true;
            if (report != null) report("Aktivitätsprotokoll konnte nicht geschrieben werden: " + ex.Message);
        }

        private void Append(char type, DateTime utc)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath));
                File.AppendAllText(filePath, type + "\t" + utc.ToString("o", CultureInfo.InvariantCulture) +
                    Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException) ReportFileError(ex);
                else throw;
            }
        }

        public void RecordOnline(DateTime utcNow)
        {
            utcNow = Utc(utcNow);
            DateTime minute = Minute(utcNow);
            lock (gate)
            {
                if (onlineMinutes.Add(minute)) Append('H', minute);
                if (utcNow - lastCompactUtc >= TimeSpan.FromDays(1))
                    Compact(utcNow);
            }
        }

        public ActivityAlert RecordMovement(DateTime utcNow, bool emailEnabled,
            int thresholdPercent, int windowMinutes)
        {
            utcNow = Utc(utcNow);
            windowMinutes = Math.Max(15, Math.Min(240, windowMinutes));
            lock (gate)
            {
                movements.Add(utcNow);
                Append('M', utcNow);
                if (!emailEnabled || utcNow - lastAlertUtc < TimeSpan.FromMinutes(windowMinutes))
                    return null;
                ActivityAlert alert = Compare(utcNow, thresholdPercent, windowMinutes);
                if (alert != null)
                {
                    lastAlertUtc = utcNow;
                    Append('A', utcNow);
                }
                return alert;
            }
        }

        public ActivitySnapshot Snapshot(DateTime utcNow)
        {
            utcNow = Utc(utcNow);
            lock (gate)
            {
                ActivitySnapshot snapshot = new ActivitySnapshot();
                DateTime currentHour = new DateTime(utcNow.Year, utcNow.Month, utcNow.Day,
                    utcNow.Hour, 0, 0, DateTimeKind.Utc);
                DateTime firstHour = currentHour.AddHours(-23);
                for (int i = 0; i < 24; i++)
                    snapshot.HourLabels[i] = firstHour.AddHours(i).ToLocalTime().ToString("HH:mm");
                DateTime weekStart = utcNow.AddDays(-7);
                foreach (DateTime movement in movements)
                {
                    if (movement >= weekStart && movement <= utcNow)
                        snapshot.LastSevenDays++;
                    int index = (int)Math.Floor((movement - firstHour).TotalHours);
                    if (index >= 0 && index < 24 && movement <= utcNow)
                        snapshot.Hours[index]++;
                }
                snapshot.DailyAverage = snapshot.LastSevenDays / 7.0;
                return snapshot;
            }
        }

        public List<DateTime> RecentMovements(DateTime utcNow, int days)
        {
            utcNow = Utc(utcNow);
            DateTime start = utcNow.AddDays(-Math.Max(1, Math.Min(28, days)));
            lock (gate)
                return movements.Where(t => t >= start && t <= utcNow)
                    .OrderByDescending(t => t).Select(t => t.ToLocalTime()).ToList();
        }

        public List<DateTime> Movements(DateTime fromUtc, DateTime toUtc)
        {
            lock (gate) return movements.Where(t => t >= fromUtc && t <= toUtc).ToList();
        }

        public int OnlineMinutes(DateTime fromUtc, DateTime toUtc)
        {
            lock (gate) return OnlineCount(fromUtc, toUtc);
        }

        internal static DateTime LocalToUtc(DateTime local)
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            TimeZoneInfo zone = TimeZoneInfo.Local;
            // A time skipped by the change to summer time does not exist; use the hour after.
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            return TimeZoneInfo.ConvertTimeToUtc(local, zone);
        }

        // Movement phases since midnight against the same part of the day on the last
        // (up to four) comparable days: weekdays, Saturdays or Sundays. A comparison day
        // only counts when the camera delivered video for at least 80 % of that time.
        public DayComparison CompareToday(DateTime utcNow)
        {
            utcNow = Utc(utcNow);
            DateTime nowLocal = utcNow.ToLocalTime();
            DateTime today = nowLocal.Date;
            TimeSpan elapsed = nowLocal - today;
            int windowMinutes = (int)elapsed.TotalMinutes;
            lock (gate)
            {
                DateTime startUtc = LocalToUtc(today);
                DayComparison result = new DayComparison { WindowMinutes = windowMinutes,
                    Today = MovementCount(startUtc, utcNow.AddTicks(1)),
                    CoverageToday = windowMinutes == 0 ? 0 : Math.Min(1, OnlineCount(startUtc, utcNow) / (double)windowMinutes) };
                int group = DayGroup(nowLocal.DayOfWeek);
                List<int> counts = new List<int>();
                for (int ago = 1; ago <= HistoryDays && counts.Count < 4; ago++)
                {
                    DateTime day = today.AddDays(-ago);
                    if (DayGroup(day.DayOfWeek) != group) continue;
                    DateTime from = LocalToUtc(day), to = LocalToUtc(day + elapsed);
                    if (OnlineCount(from, to) < windowMinutes * 0.8) continue;
                    counts.Add(MovementCount(from, to));
                }
                result.ComparisonDays = counts.Count;
                result.Usual = counts.Count == 0 ? 0 : counts.Average();
                result.DayGroup = group == 1 ? "Samstage" : group == 2 ? "Sonntage" : "Werktage";
                return result;
            }
        }

        // Minutes with video per local day and hour; -1 marks hours outside the period
        // (before its start or still to come).
        public int[,] OnlineMinutesByHour(DateTime firstLocalDay, int days, DateTime fromUtc, DateTime toUtc)
        {
            DateTime first = firstLocalDay.Date;
            int[,] minutes = new int[days, 24];
            for (int d = 0; d < days; d++)
                for (int h = 0; h < 24; h++)
                {
                    DateTime start = LocalToUtc(first.AddDays(d).AddHours(h));
                    if (start.AddHours(1) <= fromUtc || start > toUtc) minutes[d, h] = -1;
                }
            lock (gate)
                foreach (DateTime minute in onlineMinutes)
                {
                    DateTime local = minute.ToLocalTime();
                    int d = (int)(local.Date - first).TotalDays;
                    if (d >= 0 && d < days && minutes[d, local.Hour] >= 0) minutes[d, local.Hour]++;
                }
            return minutes;
        }

        public void DeleteAll()
        {
            lock (gate)
            {
                movements.Clear();
                onlineMinutes.Clear();
                if (File.Exists(filePath)) File.Delete(filePath);
            }
        }

        public void Prune(DateTime utcNow)
        {
            utcNow = Utc(utcNow);
            lock (gate)
                if (utcNow - lastCompactUtc >= TimeSpan.FromDays(1))
                    Compact(utcNow);
        }

        private ActivityAlert Compare(DateTime utcNow, int thresholdPercent,
            int windowMinutes)
        {
            TimeZoneInfo zone = TimeZoneInfo.Local;
            DateTime nowLocal = TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone);
            TimeSpan window = TimeSpan.FromMinutes(windowMinutes);
            int requiredOnlineMinutes = (int)Math.Ceiling(windowMinutes * 50.0 / 60.0);
            int group = DayGroup(nowLocal.DayOfWeek);
            List<DateTime> days = new List<DateTime>();
            for (int ago = 1; ago <= HistoryDays && days.Count < 3; ago++)
            {
                DateTime day = nowLocal.Date.AddDays(-ago);
                if (DayGroup(day.DayOfWeek) == group) days.Add(day);
            }
            if (days.Count < 3 || OnlineCount(utcNow - window, utcNow) < requiredOnlineMinutes)
                return null;
            int total = 0;
            foreach (DateTime day in days)
            {
                DateTime localEnd = day.Add(nowLocal.TimeOfDay);
                DateTime localStart = localEnd - window;
                DateTime startUtc, endUtc;
                try
                {
                    startUtc = TimeZoneInfo.ConvertTimeToUtc(localStart, zone);
                    endUtc = TimeZoneInfo.ConvertTimeToUtc(localEnd, zone);
                }
                catch (ArgumentException) { return null; }
                if (OnlineCount(startUtc, endUtc) < requiredOnlineMinutes) return null;
                total += MovementCount(startUtc, endUtc);
            }
            int current = MovementCount(utcNow - window, utcNow.AddTicks(1));
            double average = total / 3.0;
            // A zero baseline has no meaningful percentage. Require at least two
            // movements in that case to avoid a one-off false alarm.
            double reference = Math.Max(1.0, average);
            if (current < 2 || current < reference * (1.0 +
                Math.Max(1, thresholdPercent) / 100.0)) return null;
            return new ActivityAlert {
                TimeLocal = nowLocal, CurrentCount = current, Baseline = average,
                IncreasePercent = (current / reference - 1.0) * 100.0,
                DayGroup = group == 1 ? "Samstage" : group == 2 ? "Sonntage" : "Werktage (Mo–Fr)",
                ComparisonDays = days.Count, WindowMinutes = windowMinutes };
        }

        private static int DayGroup(DayOfWeek day)
        { return day == DayOfWeek.Saturday ? 1 : day == DayOfWeek.Sunday ? 2 : 0; }

        private int MovementCount(DateTime startUtc, DateTime endUtc)
        { return movements.Count(t => t >= startUtc && t < endUtc); }

        private int OnlineCount(DateTime startUtc, DateTime endUtc)
        { return onlineMinutes.Count(t => t >= Minute(startUtc) && t < endUtc); }

        private void Compact(DateTime utcNow)
        {
            lastCompactUtc = utcNow;
            DateTime cutoff = utcNow.AddDays(-HistoryDays);
            movements.RemoveAll(t => t < cutoff);
            onlineMinutes.RemoveWhere(t => t < cutoff);
            if (lastAlertUtc < cutoff) lastAlertUtc = DateTime.MinValue;
            if (!File.Exists(filePath)) return;
            try
            {
                string temporary = filePath + ".new";
                using (StreamWriter writer = new StreamWriter(temporary, false, Encoding.UTF8))
                {
                    foreach (DateTime movement in movements)
                        writer.WriteLine("M\t" + movement.ToString("o", CultureInfo.InvariantCulture));
                    foreach (DateTime minute in onlineMinutes.OrderBy(t => t))
                        writer.WriteLine("H\t" + minute.ToString("o", CultureInfo.InvariantCulture));
                    if (lastAlertUtc != DateTime.MinValue)
                        writer.WriteLine("A\t" + lastAlertUtc.ToString("o", CultureInfo.InvariantCulture));
                }
                try { File.Replace(temporary, filePath, null); }
                catch (Exception replaceError)
                {
                    if (!(replaceError is IOException) &&
                        !(replaceError is UnauthorizedAccessException)) throw;
                    File.Copy(temporary, filePath, true);
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException) ReportFileError(ex);
                else throw;
            }
        }
    }
}
