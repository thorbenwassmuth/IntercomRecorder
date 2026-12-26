using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // Shared colors of the analysis charts. The three series colors passed a color
    // vision check (deuteranopia/protanopia/tritanopia) against the light surface.
    internal static class ChartColors
    {
        public static readonly Color Surface = ColorTranslator.FromHtml("#fcfcfb");
        public static readonly Color Ink = ColorTranslator.FromHtml("#0b0b0b");
        public static readonly Color SecondaryInk = ColorTranslator.FromHtml("#52514e");
        public static readonly Color Muted = ColorTranslator.FromHtml("#898781");
        public static readonly Color Grid = ColorTranslator.FromHtml("#e1e0d9");
        public static readonly Color Axis = ColorTranslator.FromHtml("#c3c2b7");
        public static readonly Color Known = ColorTranslator.FromHtml("#2a78d6");
        public static readonly Color Unknown = ColorTranslator.FromHtml("#eb6834");
        public static readonly Color Unassigned = ColorTranslator.FromHtml("#1baf7a");
        public static readonly Color NoData = ColorTranslator.FromHtml("#f0efec");
        // Sequential blue ramp, light to dark.
        public static readonly Color[] Ramp = new[] { "#cde2fb", "#b7d3f6", "#9ec5f4", "#86b6ef", "#6da7ec",
            "#5598e7", "#3987e5", "#2a78d6", "#256abf", "#1c5cab", "#184f95", "#104281", "#0d366b" }
            .Select(ColorTranslator.FromHtml).ToArray();
        public static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

        public static Color RampColor(double share)
        {
            int index = (int)Math.Round(Math.Max(0, Math.Min(1, share)) * (Ramp.Length - 1));
            return Ramp[index];
        }

        public static GraphicsPath TopRounded(RectangleF r, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            radius = Math.Min(radius, Math.Min(r.Width / 2, r.Height));
            if (radius < 0.5f) { path.AddRectangle(r); return path; }
            float d = radius * 2;
            path.AddLine(r.Left, r.Bottom, r.Left, r.Top + radius);
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddLine(r.Right, r.Top + radius, r.Right, r.Bottom);
            path.CloseFigure();
            return path;
        }

        public static GraphicsPath RightRounded(RectangleF r, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            radius = Math.Min(radius, Math.Min(r.Height / 2, r.Width));
            if (radius < 0.5f) { path.AddRectangle(r); return path; }
            float d = radius * 2;
            path.AddLine(r.Left, r.Top, r.Right - radius, r.Top);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddLine(r.Right - radius, r.Bottom, r.Left, r.Bottom);
            path.CloseFigure();
            return path;
        }

        // Axis maximum with a whole-numbered middle tick (2, 4, 6, 8, 10, 20, ...).
        public static int NiceMaximum(double value)
        {
            if (value <= 2) return 2;
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
            foreach (double step in new[] { 1, 2, 4, 6, 8, 10 })
            {
                int candidate = (int)Math.Ceiling(step * magnitude);
                if (candidate >= value && candidate % 2 == 0) return candidate;
            }
            int rounded = (int)Math.Ceiling(value);
            return rounded + rounded % 2;
        }
    }

    // Base class with a tooltip that follows the hovered mark.
    internal abstract class HoverChart : Control
    {
        private readonly ToolTip tip = new ToolTip { InitialDelay = 0, ReshowDelay = 0, UseAnimation = false, UseFading = false };
        private string shown;

        protected HoverChart()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = ChartColors.Surface;
            ForeColor = ChartColors.Ink;
            Font = new Font("Segoe UI", 8.5f);
        }

        protected abstract string HitText(Point location);

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string text = HitText(e.Location);
            if (text == shown) return;
            shown = text;
            if (text == null) tip.Hide(this);
            else tip.Show(text, this, e.X + 14, e.Y + 14);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            shown = null;
            tip.Hide(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tip.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class ChartSeries
    {
        public string Name;
        public Color Color;
        public double[] Values;
    }

    // Columns per category, optionally stacked, with an optional reference line.
    internal sealed class ColumnChart : HoverChart
    {
        private string[] categories = new string[0];
        private List<ChartSeries> series = new List<ChartSeries>();
        private double? reference;
        private string referenceLabel;
        private Func<double, string> format = v => v.ToString("0", ChartColors.German);
        private readonly List<Tuple<RectangleF, string>> hits = new List<Tuple<RectangleF, string>>();
        public string Title = "";
        public string EmptyText = "Noch keine Daten im gewählten Zeitraum.";
        // Shorter texts under the columns; the tooltips keep the categories.
        public string[] AxisLabels;

        public void SetData(string[] categories, List<ChartSeries> series, Func<double, string> format,
            double? reference = null, string referenceLabel = null)
        {
            this.categories = categories ?? new string[0];
            this.series = series ?? new List<ChartSeries>();
            if (format != null) this.format = format;
            this.reference = reference;
            this.referenceLabel = referenceLabel;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            hits.Clear();
            using (Font titleFont = new Font(Font, FontStyle.Bold))
            using (Brush ink = new SolidBrush(ChartColors.Ink))
            using (Brush secondary = new SolidBrush(ChartColors.SecondaryInk))
            using (Brush muted = new SolidBrush(ChartColors.Muted))
            using (Pen grid = new Pen(ChartColors.Grid))
            using (Pen axis = new Pen(ChartColors.Axis))
            {
                g.DrawString(Title, titleFont, ink, 8, 6);
                float legendY = 26;
                if (series.Count >= 2)
                {
                    float x = 8;
                    foreach (ChartSeries s in series)
                    {
                        using (Brush swatch = new SolidBrush(s.Color))
                            g.FillRectangle(swatch, x, legendY + 3, 10, 10);
                        g.DrawString(s.Name, Font, secondary, x + 14, legendY);
                        x += 14 + g.MeasureString(s.Name, Font).Width + 14;
                    }
                }
                int count = categories.Length;
                double[] totals = new double[count];
                foreach (ChartSeries s in series)
                    for (int i = 0; i < count && i < s.Values.Length; i++) totals[i] += Math.Max(0, s.Values[i]);
                double peak = Math.Max(totals.DefaultIfEmpty(0).Max(), reference ?? 0);
                if (peak <= 0)
                {
                    g.DrawString(EmptyText, Font, muted, 8, legendY + (series.Count >= 2 ? 24 : 4));
                    return;
                }
                int maximum = ChartColors.NiceMaximum(peak);
                string maxText = format(maximum);
                float left = 10 + g.MeasureString(maxText, Font).Width;
                float top = legendY + (series.Count >= 2 ? 26 : 6), bottom = Height - 22, right = Width - 10;
                if (right - left < 40 || bottom - top < 30) return;
                for (int step = 0; step <= 2; step++)
                {
                    double value = maximum * step / 2.0;
                    float y = bottom - (float)(value / maximum) * (bottom - top);
                    g.DrawLine(step == 0 ? axis : grid, left, y, right, y);
                    string label = format(value);
                    SizeF size = g.MeasureString(label, Font);
                    g.DrawString(label, Font, muted, left - size.Width - 2, y - size.Height / 2);
                }
                float band = (right - left) / count;
                float width = Math.Max(2, Math.Min(24, band * 0.7f));
                string[] axisLabels = AxisLabels != null && AxisLabels.Length == count ? AxisLabels : categories;
                float widest = axisLabels.Length == 0 ? 0 : axisLabels.Max(l => g.MeasureString(l, Font).Width);
                int labelEvery = Math.Max(1, (int)Math.Ceiling((widest + 10) / Math.Max(1f, band)));
                for (int i = 0; i < count; i++)
                {
                    float x = left + band * i + (band - width) / 2;
                    float y = bottom;
                    List<ChartSeries> visible = series.Where(s => i < s.Values.Length && s.Values[i] > 0).ToList();
                    for (int k = 0; k < visible.Count; k++)
                    {
                        float h = (float)(visible[k].Values[i] / maximum) * (bottom - top);
                        RectangleF segment = new RectangleF(x, y - h, width, h);
                        // 2px surface gap between stacked segments.
                        RectangleF drawn = k < visible.Count - 1
                            ? new RectangleF(segment.X, segment.Y + 2, segment.Width, Math.Max(0, segment.Height - 2))
                            : segment;
                        using (Brush fill = new SolidBrush(visible[k].Color))
                        using (GraphicsPath path = k == visible.Count - 1 ? ChartColors.TopRounded(drawn, 4) : null)
                        {
                            if (path != null) g.FillPath(fill, path);
                            else g.FillRectangle(fill, drawn);
                        }
                        y -= h;
                    }
                    string tooltip = categories[i] + "\n" + String.Join("\n", series.Select(s =>
                        s.Name + ": " + format(i < s.Values.Length ? s.Values[i] : 0)));
                    hits.Add(Tuple.Create(new RectangleF(left + band * i, top, band, bottom - top), tooltip));
                    // Labels are counted back from the newest category, so it is always labelled.
                    if ((count - 1 - i) % labelEvery == 0)
                    {
                        SizeF size = g.MeasureString(axisLabels[i], Font);
                        float lx = Math.Max(0, Math.Min(Width - size.Width, left + band * i + band / 2 - size.Width / 2));
                        g.DrawString(axisLabels[i], Font, muted, lx, bottom + 4);
                    }
                }
                if (reference.HasValue && reference.Value > 0)
                {
                    float y = bottom - (float)(reference.Value / maximum) * (bottom - top);
                    using (Pen line = new Pen(ChartColors.SecondaryInk, 2))
                        g.DrawLine(line, left, y, right, y);
                    string text = referenceLabel ?? format(reference.Value);
                    SizeF size = g.MeasureString(text, Font);
                    using (Brush back = new SolidBrush(Color.FromArgb(230, ChartColors.Surface)))
                        g.FillRectangle(back, right - size.Width - 2, y - size.Height - 2, size.Width, size.Height);
                    g.DrawString(text, Font, secondary, right - size.Width - 2, y - size.Height - 2);
                }
            }
        }

        protected override string HitText(Point location)
        {
            foreach (Tuple<RectangleF, string> hit in hits)
                if (hit.Item1.Contains(location)) return hit.Item2;
            return null;
        }
    }

    // Horizontal bars for a ranked list (top persons and vehicles).
    internal sealed class BarListChart : HoverChart
    {
        private List<Tuple<string, double, string>> items = new List<Tuple<string, double, string>>();
        private readonly List<Tuple<RectangleF, string>> hits = new List<Tuple<RectangleF, string>>();
        public string Title = "";
        public Color BarColor = ChartColors.Known;

        // label, value, tooltip
        public void SetData(List<Tuple<string, double, string>> values)
        {
            items = values ?? new List<Tuple<string, double, string>>();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            hits.Clear();
            using (Font titleFont = new Font(Font, FontStyle.Bold))
            using (Brush ink = new SolidBrush(ChartColors.Ink))
            using (Brush secondary = new SolidBrush(ChartColors.SecondaryInk))
            using (Brush muted = new SolidBrush(ChartColors.Muted))
            using (Brush fill = new SolidBrush(BarColor))
            using (Pen axis = new Pen(ChartColors.Axis))
            {
                g.DrawString(Title, titleFont, ink, 8, 6);
                if (items.Count == 0)
                {
                    g.DrawString("Noch keine Daten im gewählten Zeitraum.", Font, muted, 8, 30);
                    return;
                }
                float labelWidth = Math.Min(Width * 0.4f, items.Max(i => g.MeasureString(i.Item1, Font).Width) + 6);
                double maximum = Math.Max(1, items.Max(i => i.Item2));
                float top = 30, rowHeight = Math.Min(26, Math.Max(16, (Height - top - 6) / (float)items.Count));
                float left = 8 + labelWidth, right = Width - 46;
                g.DrawLine(axis, left, top, left, top + rowHeight * items.Count);
                for (int i = 0; i < items.Count; i++)
                {
                    float y = top + rowHeight * i;
                    RectangleF labelBox = new RectangleF(4, y, labelWidth, rowHeight);
                    using (StringFormat formatLeft = new StringFormat { Trimming = StringTrimming.EllipsisCharacter,
                        LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(items[i].Item1, Font, secondary, labelBox, formatLeft);
                    float thickness = Math.Min(16, rowHeight - 6);
                    float length = (float)(items[i].Item2 / maximum) * Math.Max(10, right - left);
                    RectangleF bar = new RectangleF(left, y + (rowHeight - thickness) / 2, Math.Max(2, length), thickness);
                    using (GraphicsPath path = ChartColors.RightRounded(bar, 4)) g.FillPath(fill, path);
                    string value = items[i].Item2.ToString("0", ChartColors.German);
                    SizeF size = g.MeasureString(value, Font);
                    g.DrawString(value, Font, ink, bar.Right + 4, y + (rowHeight - size.Height) / 2);
                    hits.Add(Tuple.Create(new RectangleF(0, y, Width, rowHeight), items[i].Item3));
                }
            }
        }

        protected override string HitText(Point location)
        {
            foreach (Tuple<RectangleF, string> hit in hits)
                if (hit.Item1.Contains(location)) return hit.Item2;
            return null;
        }
    }

    // Hour-by-day grid: rows are the last days (or weekdays as averages), columns the hours.
    internal sealed class HeatmapChart : HoverChart
    {
        private HeatmapData data;
        private bool weekdays;
        private string unit = "Ereignisse";
        private readonly List<Tuple<RectangleF, string>> hits = new List<Tuple<RectangleF, string>>();
        private static readonly string[] DayNames = { "Mo", "Di", "Mi", "Do", "Fr", "Sa", "So" };

        public void SetData(HeatmapData value, bool byWeekday, string unitName)
        {
            data = value;
            weekdays = byWeekday;
            unit = unitName;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            hits.Clear();
            if (data == null) return;
            // Weekdays: only those that occur in the period.
            List<int> weekdayRows = Enumerable.Range(0, 7).Where(w => Enumerable.Range(0, data.Days.Length)
                .Any(d => ((int)data.Days[d].DayOfWeek + 6) % 7 == w)).ToList();
            int rows = weekdays ? weekdayRows.Count : data.Days.Length;
            if (rows == 0) return;
            double[,] values = new double[rows, 24];
            bool[,] noData = new bool[rows, 24];
            string[] labels = new string[rows];
            if (weekdays)
            {
                int[,] sums = new int[7, 24], covered = new int[7, 24];
                for (int d = 0; d < data.Days.Length; d++)
                {
                    int w = ((int)data.Days[d].DayOfWeek + 6) % 7;
                    for (int h = 0; h < 24; h++)
                        if (data.OnlineMinutes[d, h] > 0) { sums[w, h] += data.Counts[d, h]; covered[w, h]++; }
                }
                for (int r = 0; r < rows; r++)
                {
                    int w = weekdayRows[r];
                    labels[r] = DayNames[w];
                    for (int h = 0; h < 24; h++)
                    {
                        noData[r, h] = covered[w, h] == 0;
                        values[r, h] = covered[w, h] == 0 ? 0 : sums[w, h] / (double)covered[w, h];
                    }
                }
            }
            else
                for (int d = 0; d < rows; d++)
                {
                    labels[d] = DayNames[((int)data.Days[d].DayOfWeek + 6) % 7] + " " + data.Days[d].ToString("dd.MM.");
                    for (int h = 0; h < 24; h++)
                    {
                        values[d, h] = data.Counts[d, h];
                        // Hours without video are shown as "no recording", not as a quiet hour.
                        noData[d, h] = data.OnlineMinutes[d, h] <= 0 && data.Counts[d, h] == 0;
                    }
                }
            double maximum = 0;
            foreach (double v in values) maximum = Math.Max(maximum, v);
            using (Brush muted = new SolidBrush(ChartColors.Muted))
            using (Brush secondary = new SolidBrush(ChartColors.SecondaryInk))
            using (Brush empty = new SolidBrush(ChartColors.NoData))
            using (HatchBrush hatch = new HatchBrush(HatchStyle.BackwardDiagonal, ChartColors.Grid, ChartColors.Surface))
            {
                float labelWidth = g.MeasureString("Mo 00.00.", Font).Width + 6;
                float top = 20, bottom = Height - 34, left = labelWidth, right = Width - 8;
                float cellW = (right - left) / 24f, cellH = Math.Min(40, Math.Max(4, (bottom - top) / rows));
                for (int h = 0; h < 24; h += 3)
                    g.DrawString(h.ToString("00"), Font, muted, left + cellW * h, 2);
                int labelEvery = Math.Max(1, (int)Math.Ceiling(14 / cellH));
                for (int r = 0; r < rows; r++)
                {
                    float y = top + cellH * r;
                    // Counted back from the newest day, so today is always labelled without overlap.
                    if ((rows - 1 - r) % labelEvery == 0)
                        g.DrawString(labels[r], Font, secondary, 2, y + (cellH - Font.Height) / 2);
                    for (int h = 0; h < 24; h++)
                    {
                        RectangleF cell = new RectangleF(left + cellW * h + 1, y + 1, cellW - 2, cellH - 2);
                        bool future = !weekdays && data.OnlineMinutes[r, h] < 0;
                        if (future) continue;
                        if (noData[r, h]) g.FillRectangle(hatch, cell);
                        else if (values[r, h] <= 0) g.FillRectangle(empty, cell);
                        else using (Brush fill = new SolidBrush(ChartColors.RampColor(values[r, h] / Math.Max(1, maximum))))
                            g.FillRectangle(fill, cell);
                        string value = weekdays ? values[r, h].ToString("0.0", ChartColors.German)
                            : values[r, h].ToString("0", ChartColors.German);
                        hits.Add(Tuple.Create(cell, labels[r] + ", " + h.ToString("00") + ":00–" + h.ToString("00") + ":59\n" +
                            (noData[r, h] ? "keine Aufzeichnung" : (weekdays ? "Ø " : "") + value + " " + unit)));
                    }
                }
                // Legend: scale from 0 to the maximum plus the "no recording" swatch.
                float ly = Math.Min(Height - 22, top + cellH * rows + 12), lx = left;
                g.DrawString("0", Font, muted, lx, ly);
                lx += 12;
                for (int i = 0; i < ChartColors.Ramp.Length; i++)
                    using (Brush b = new SolidBrush(ChartColors.Ramp[i])) g.FillRectangle(b, lx + i * 10, ly + 3, 10, 10);
                lx += ChartColors.Ramp.Length * 10 + 4;
                string maxText = (weekdays ? maximum.ToString("0.0", ChartColors.German) : maximum.ToString("0", ChartColors.German)) +
                    " " + unit + (weekdays ? " (Ø)" : "") + " je Stunde";
                g.DrawString(maxText, Font, muted, lx, ly);
                lx += g.MeasureString(maxText, Font).Width + 16;
                g.FillRectangle(hatch, lx, ly + 3, 14, 10);
                g.DrawString("keine Aufzeichnung", Font, muted, lx + 18, ly);
            }
        }

        protected override string HitText(Point location)
        {
            foreach (Tuple<RectangleF, string> hit in hits)
                if (hit.Item1.Contains(location)) return hit.Item2;
            return null;
        }
    }

    // Typical times per vehicle: one row per vehicle and kind of day on a 0–24 h line, a dot
    // per typical time (larger = on more of these days), labelled with the time.
    internal sealed class TypicalTimesChart : HoverChart
    {
        public const int RowHeight = 50, HeaderHeight = 46;
        private List<TypicalTimesRow> rows = new List<TypicalTimesRow>();
        private readonly List<Tuple<RectangleF, string>> hits = new List<Tuple<RectangleF, string>>();
        public static readonly Color ArrivalColor = ChartColors.Known, DepartureColor = ChartColors.Unknown,
            SeenColor = ChartColors.Unassigned;

        public void SetData(List<TypicalTimesRow> data)
        {
            rows = data ?? new List<TypicalTimesRow>();
            Height = HeaderHeight + Math.Max(1, rows.Count) * RowHeight + 8;
            Invalidate();
        }

        private static Color ColorOf(TypicalTime t)
        {
            return t.Label == "Ankunft" ? ArrivalColor : t.Label == "Abfahrt" ? DepartureColor : SeenColor;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            hits.Clear();
            using (Font bold = new Font(Font, FontStyle.Bold))
            using (Brush ink = new SolidBrush(ChartColors.Ink))
            using (Brush secondary = new SolidBrush(ChartColors.SecondaryInk))
            using (Brush muted = new SolidBrush(ChartColors.Muted))
            using (Pen grid = new Pen(ChartColors.Grid))
            using (Pen axis = new Pen(ChartColors.Axis))
            {
                // Legend
                float lx = 8;
                foreach (Tuple<string, Color> item in new[] { Tuple.Create("meist Ankunft", ArrivalColor),
                    Tuple.Create("meist Abfahrt", DepartureColor), Tuple.Create("gesehen", SeenColor) })
                {
                    using (Brush b = new SolidBrush(item.Item2)) g.FillEllipse(b, lx, 6, 10, 10);
                    g.DrawString(item.Item1, Font, secondary, lx + 14, 3);
                    lx += 14 + g.MeasureString(item.Item1, Font).Width + 16;
                }
                g.DrawString("Punktgröße: an wie vielen dieser Tage", Font, muted, lx + 8, 3);
                if (rows.Count == 0)
                {
                    g.DrawString("Im gewählten Zeitraum wurden keine Fahrzeuge erkannt.", Font, muted, 8, HeaderHeight);
                    return;
                }
                float left = 230, right = Width - 24, top = HeaderHeight;
                Func<int, float> x = minute => left + (right - left) * minute / 1440f;
                for (int h = 0; h <= 24; h += 3)
                {
                    float px = x(h * 60);
                    g.DrawLine(grid, px, top - 4, px, top + rows.Count * RowHeight);
                    string text = h.ToString("00") + ":00";
                    SizeF size = g.MeasureString(text, Font);
                    g.DrawString(text, Font, muted, px - size.Width / 2, top - 20);
                }
                for (int r = 0; r < rows.Count; r++)
                {
                    TypicalTimesRow row = rows[r];
                    float y = top + r * RowHeight;
                    bool firstOfVehicle = r == 0 || rows[r - 1].IdentityId != row.IdentityId;
                    if (r > 0) g.DrawLine(firstOfVehicle ? axis : grid, 8, y, right, y);
                    if (firstOfVehicle)
                        g.DrawString(Shorten(g, row.Name + (row.Known ? "" : " (unbekannt)"), bold, 150), bold, ink, 8, y + 8);
                    g.DrawString(row.GroupName, Font, secondary, 160, y + 8);
                    g.DrawString(row.DaysSeen + " von " + row.GroupDays + " Tagen", Font, muted, 8, y + 27);
                    float lineY = y + RowHeight / 2f + 6;
                    g.DrawLine(axis, left, lineY, right, lineY);
                    if (row.Times.Count == 0)
                    {
                        g.DrawString("noch keine regelmäßige Zeit", Font, muted, left + 6, lineY - 18);
                        continue;
                    }
                    float aboveRight = -1000, belowRight = -1000;
                    foreach (TypicalTime t in row.Times)
                    {
                        double share = row.GroupDays == 0 ? 0 : t.Days / (double)row.GroupDays;
                        float radius = 4 + (float)(5 * Math.Min(1, share));
                        float px = x(t.Minute);
                        using (Brush b = new SolidBrush(ColorOf(t))) g.FillEllipse(b, px - radius, lineY - radius, radius * 2, radius * 2);
                        SizeF size = g.MeasureString(t.Clock, Font);
                        // The label of a time close to the previous one goes below the line.
                        float labelX = px - size.Width / 2;
                        bool below = labelX < aboveRight + 4 && labelX >= belowRight + 4;
                        g.DrawString(t.Clock, Font, ink, labelX, below ? lineY + 9 : lineY - 9 - size.Height);
                        if (below) belowRight = labelX + size.Width;
                        else aboveRight = labelX + size.Width;
                        hits.Add(Tuple.Create(new RectangleF(px - 12, y, 24, RowHeight),
                            row.Name + " · " + row.GroupName + "\n" + t.Clock + " Uhr" + (t.Label == "gesehen" ? "" : " – meist " + t.Label) +
                            "\nan " + t.Days + " von " + row.GroupDays + " Tagen (" + t.Sightings + " Sichtungen)"));
                    }
                }
            }
        }

        private static string Shorten(Graphics g, string text, Font font, float width)
        {
            if (g.MeasureString(text, font).Width <= width) return text;
            while (text.Length > 3 && g.MeasureString(text + "…", font).Width > width) text = text.Substring(0, text.Length - 1);
            return text + "…";
        }

        protected override string HitText(Point location)
        {
            foreach (Tuple<RectangleF, string> hit in hits)
                if (hit.Item1.Contains(location)) return hit.Item2;
            return null;
        }
    }
}
