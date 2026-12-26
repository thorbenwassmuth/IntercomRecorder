using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace IntercomRecorder
{
    internal static class InputDialog
    {
        public static string Show(IWin32Window owner, string title, string label, string value)
        {
            using (Form dialog = new Form { Text = title, ClientSize = new Size(420, 130), Font = new Font("Segoe UI", 9F),
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false })
            {
                Label caption = new Label { Text = label, Left = 12, Top = 14, Width = 396, Height = 20 };
                TextBox input = new TextBox { Left = 12, Top = 38, Width = 396, Text = value ?? "" };
                Button ok = new Button { Text = "OK", Left = 222, Top = 84, Width = 90, DialogResult = DialogResult.OK };
                Button cancel = new Button { Text = "Abbrechen", Left = 318, Top = 84, Width = 90, DialogResult = DialogResult.Cancel };
                dialog.Controls.AddRange(new Control[] { caption, input, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                return dialog.ShowDialog(owner) == DialogResult.OK && input.Text.Trim().Length > 0 ? input.Text.Trim() : null;
            }
        }
    }

    // Small scaled copies of event pictures for lists; the oldest entries are dropped first.
    internal sealed class ThumbnailCache : IDisposable
    {
        private readonly Dictionary<string, Image> images = new Dictionary<string, Image>();
        private readonly LinkedList<string> order = new LinkedList<string>();
        private readonly Size size;
        private readonly int limit;

        public ThumbnailCache(Size size, int limit = 400) { this.size = size; this.limit = limit; }

        public Image Get(string path, Func<byte[]> loader = null)
        {
            if (String.IsNullOrEmpty(path)) return null;
            Image image;
            if (images.TryGetValue(path, out image)) return image;
            Bitmap source = null;
            try
            {
                if (loader != null) source = ImageTools.Load(loader());
                else source = ImageTools.LoadFile(path);
                if (source != null)
                {
                    float scale = Math.Min(size.Width / (float)source.Width, size.Height / (float)source.Height);
                    Bitmap small = new Bitmap(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(source, 0, 0, small.Width, small.Height);
                    }
                    image = small;
                }
            }
            finally { if (source != null) source.Dispose(); }
            images[path] = image;
            order.AddLast(path);
            while (order.Count > limit)
            {
                Image old;
                if (images.TryGetValue(order.First.Value, out old) && old != null) old.Dispose();
                images.Remove(order.First.Value);
                order.RemoveFirst();
            }
            return image;
        }

        public void Forget(string path)
        {
            Image old;
            if (path != null && images.TryGetValue(path, out old))
            {
                if (old != null) old.Dispose();
                images.Remove(path);
                order.Remove(path);
            }
        }

        // Pictures are loaded again on the next request (e.g. after a picture changed).
        public void Clear() { Dispose(); }

        public void Dispose()
        {
            foreach (Image image in images.Values) if (image != null) image.Dispose();
            images.Clear();
            order.Clear();
        }
    }

    internal sealed class Period
    {
        public DateTime FromUtc;
        public DateTime ToUtc;
        public string Text;
        public double Days { get { return (ToUtc - FromUtc).TotalDays; } }
        // Up to three days the charts show hours, otherwise days.
        public bool Hourly { get { return Days <= 3.01; } }
        public DateTime FirstLocalDay { get { return FromUtc.ToLocalTime().Date; } }
        // An end at midnight does not open another day.
        public int LocalDays { get { return Math.Max(1, (int)(ToUtc.AddTicks(-1).ToLocalTime().Date - FirstLocalDay).TotalDays + 1); } }

        // Chart columns: hours up to three days, otherwise local days.
        public DateTime BucketStart
        {
            get
            {
                DateTime local = FromUtc.ToLocalTime();
                return Hourly ? new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0) : local.Date;
            }
        }

        public int BucketCount
        {
            get { return Hourly ? Math.Max(1, (int)Math.Ceiling((ToUtc.ToLocalTime() - BucketStart).TotalHours)) : LocalDays; }
        }

        public DateTime BucketTime(int index) { return Hourly ? BucketStart.AddHours(index) : BucketStart.AddDays(index); }

        // Column of a point in time, -1 outside the period.
        public int Bucket(DateTime utc)
        {
            if (utc < FromUtc || utc > ToUtc) return -1;
            DateTime local = utc.ToLocalTime();
            int index = (int)Math.Floor(Hourly ? (local - BucketStart).TotalHours : (local.Date - BucketStart).TotalDays);
            return Math.Max(0, Math.Min(BucketCount - 1, index));
        }

        // Axis label and tooltip title of a column.
        public string BucketLabel(int index, bool tooltip)
        {
            DateTime t = BucketTime(index);
            string day = Format.Weekday(t) + " " + t.ToString("dd.MM.");
            if (!Hourly) return tooltip ? day : t.ToString("dd.MM.");
            if (tooltip) return day + ", " + t.ToString("HH:00") + "–" + t.ToString("HH:59");
            return Days > 1.5 ? Format.Weekday(t) + " " + t.ToString("HH") + " h" : t.ToString("HH:00");
        }
    }

    // Period choice with the usual presets and an own range (within the stored 28 days).
    internal sealed class PeriodPicker : FlowLayoutPanel
    {
        private static readonly string[] Presets = { "Letzter Tag", "Letzte 3 Tage", "Letzte Woche", "Letzte 28 Tage", "Eigener Zeitraum …" };
        private static readonly double[] PresetDays = { 1, 3, 7, EventStore.HistoryDays };
        private readonly ComboBox box = Theme.Combo(150, Presets);
        private readonly Label range = Theme.Label("", Theme.Small, Theme.MutedText);
        private DateTime customFrom = DateTime.Today.AddDays(-6), customTo = DateTime.Today;
        private int lastIndex;
        private bool quiet;
        public event Action Changed;

        public PeriodPicker(int preset)
        {
            AutoSize = true;
            WrapContents = false;
            BackColor = Color.Transparent;
            Margin = new Padding(0);
            box.Margin = new Padding(0, 0, 8, 0);
            range.Margin = new Padding(0, 5, 12, 0);
            Controls.Add(box);
            Controls.Add(range);
            quiet = true;
            box.SelectedIndex = lastIndex = preset;
            quiet = false;
            UpdateRange();
            box.SelectedIndexChanged += delegate { Choose(); };
            edit.Margin = new Padding(0, 5, 12, 0);
            edit.LinkClicked += delegate
            {
                if (!AskRange()) return;
                UpdateRange();
                Action handler = Changed;
                if (handler != null) handler();
            };
            Controls.Add(edit);
            UpdateRange();
        }

        private readonly LinkLabel edit = new LinkLabel { Text = "ändern", AutoSize = true, Font = Theme.Small, Visible = false };

        // In narrow filter bars the dates appear only for an own range.
        public bool Compact { get { return compact; } set { compact = value; UpdateRange(); } }
        private bool compact;

        public int Preset
        {
            get { return box.SelectedIndex; }
            set { quiet = true; box.SelectedIndex = lastIndex = value; quiet = false; UpdateRange(); }
        }

        public DateTime CustomFrom { get { return customFrom; } }
        public DateTime CustomTo { get { return customTo; } }

        // A remembered choice; an own range is moved into the stored 28 days.
        public void Restore(int preset, DateTime? from, DateTime? to)
        {
            DateTime first = DateTime.Today.AddDays(1 - EventStore.HistoryDays);
            if (from.HasValue && to.HasValue && from.Value <= to.Value)
            {
                customFrom = from.Value < first ? first : from.Value > DateTime.Today ? DateTime.Today : from.Value;
                customTo = to.Value < customFrom ? customFrom : to.Value > DateTime.Today ? DateTime.Today : to.Value;
            }
            // An own range that lies completely before the stored days falls back to 28 days.
            if (preset == Presets.Length - 1 && to.HasValue && to.Value < first) preset = PresetDays.Length - 1;
            Preset = preset >= 0 && preset < Presets.Length ? preset : PresetDays.Length - 1;
        }

        public Period Current
        {
            get
            {
                DateTime now = DateTime.UtcNow;
                if (box.SelectedIndex < PresetDays.Length)
                {
                    double days = PresetDays[box.SelectedIndex];
                    // Up to three days whole hours including the current one, from a week on whole
                    // days including today.
                    DateTime hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
                    DateTime from = days <= 3 ? hour.AddHours(1 - days * 24) : ActivityLog.LocalToUtc(DateTime.Today.AddDays(1 - days));
                    return new Period { FromUtc = from, ToUtc = now, Text = Presets[box.SelectedIndex] };
                }
                DateTime to = ActivityLog.LocalToUtc(customTo.AddDays(1));
                return new Period { FromUtc = ActivityLog.LocalToUtc(customFrom), ToUtc = to > now ? now : to,
                    Text = customFrom.ToString("dd.MM.") + " – " + customTo.ToString("dd.MM.yyyy") };
            }
        }

        private void Choose()
        {
            if (quiet) return;
            if (box.SelectedIndex == Presets.Length - 1 && !AskRange())
            {
                quiet = true;
                box.SelectedIndex = lastIndex;
                quiet = false;
                return;
            }
            lastIndex = box.SelectedIndex;
            UpdateRange();
            Action handler = Changed;
            if (handler != null) handler();
        }

        // Also called before each evaluation, so that "since" stays current.
        public void UpdateRange()
        {
            Period p = Current;
            if (box.SelectedIndex >= PresetDays.Length) range.Text = p.Text;
            else if (p.Hourly) range.Text = p.FromUtc.ToLocalTime().ToString("dd.MM. HH:mm") + " – jetzt";
            else range.Text = p.FromUtc.ToLocalTime().ToString("dd.MM.") + " – heute";
            edit.Visible = box.SelectedIndex == Presets.Length - 1;
            range.Visible = !compact || edit.Visible;
        }

        private bool AskRange()
        {
            using (Form dialog = new Form { Text = "Eigener Zeitraum", ClientSize = new Size(360, 150), Font = Theme.Body,
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false })
            {
                DateTime first = DateTime.Today.AddDays(1 - EventStore.HistoryDays);
                DateTimePicker from = new DateTimePicker { Format = DateTimePickerFormat.Short, Left = 90, Top = 16, Width = 140,
                    MinDate = first, MaxDate = DateTime.Today, Value = customFrom < first ? first : customFrom > DateTime.Today ? DateTime.Today : customFrom };
                DateTimePicker to = new DateTimePicker { Format = DateTimePickerFormat.Short, Left = 90, Top = 52, Width = 140,
                    MinDate = first, MaxDate = DateTime.Today, Value = customTo < first ? first : customTo > DateTime.Today ? DateTime.Today : customTo };
                Label note = new Label { Text = "Gespeichert sind die letzten " + EventStore.HistoryDays + " Tage.", Left = 14, Top = 86,
                    Width = 330, ForeColor = Theme.SecondaryText };
                Button ok = new Button { Text = "OK", Left = 168, Top = 112, Width = 84, DialogResult = DialogResult.OK };
                Button cancel = new Button { Text = "Abbrechen", Left = 260, Top = 112, Width = 84, DialogResult = DialogResult.Cancel };
                dialog.Controls.AddRange(new Control[] { new Label { Text = "Von", Left = 14, Top = 20, Width = 70 }, from,
                    new Label { Text = "Bis", Left = 14, Top = 56, Width = 70 }, to, note, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return false;
                customFrom = from.Value.Date <= to.Value.Date ? from.Value.Date : to.Value.Date;
                customTo = from.Value.Date <= to.Value.Date ? to.Value.Date : from.Value.Date;
                return true;
            }
        }
    }

    internal static class Csv
    {
        // Semicolons and a byte order mark, so that Excel opens the file directly.
        public static void Save(IWin32Window owner, string suggestedName, string[] header, IEnumerable<string[]> rows)
        {
            using (SaveFileDialog dialog = new SaveFileDialog { Filter = "CSV-Datei|*.csv", FileName = suggestedName })
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK) return;
                try
                {
                    StringBuilder text = new StringBuilder();
                    text.AppendLine(String.Join(";", header.Select(Escape)));
                    foreach (string[] row in rows) text.AppendLine(String.Join(";", row.Select(Escape)));
                    File.WriteAllText(dialog.FileName, text.ToString(), new UTF8Encoding(true));
                }
                catch (Exception ex) { MessageBox.Show(owner, "Export fehlgeschlagen: " + ex.Message); }
            }
        }

        private static string Escape(string value)
        {
            value = value ?? "";
            return value.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }
    }

    internal static class Format
    {
        public static string Local(DateTime utc) { return utc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"); }
        public static string LocalShort(DateTime utc) { return utc.ToLocalTime().ToString("dd.MM. HH:mm"); }
        public static string Weekday(DateTime local) { return new[] { "So", "Mo", "Di", "Mi", "Do", "Fr", "Sa" }[(int)local.DayOfWeek]; }

        public static string Duration(double seconds)
        {
            if (seconds <= 0) return "";
            if (seconds < 60) return seconds.ToString("0", CultureInfo.GetCultureInfo("de-DE")) + " s";
            if (seconds < 3600) return ((int)(seconds / 60)) + " min " + ((int)(seconds % 60)).ToString("00") + " s";
            return ((int)(seconds / 3600)) + " h " + ((int)(seconds % 3600 / 60)).ToString("00") + " min";
        }

        public static string Span(TimeSpan span)
        {
            if (span.TotalMinutes < 1) return "< 1 min";
            if (span.TotalHours < 1) return ((int)span.TotalMinutes) + " min";
            if (span.TotalDays < 1) return ((int)span.TotalHours) + " h " + span.Minutes.ToString("00") + " min";
            return ((int)span.TotalDays) + " T " + span.Hours + " h";
        }
    }
}
