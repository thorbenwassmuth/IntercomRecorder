using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace IntercomRecorder
{
    internal sealed class ActivityChart : Control
    {
        private ActivitySnapshot snapshot = new ActivitySnapshot();

        public ActivityChart()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(27, 32, 38);
            ForeColor = Color.Gainsboro;
        }

        public void SetSnapshot(ActivitySnapshot value)
        { snapshot = value ?? new ActivitySnapshot(); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            using (Font titleFont = new Font("Segoe UI", 8F, FontStyle.Bold))
            using (Font axisFont = new Font("Segoe UI", 7F))
            using (Brush title = new SolidBrush(Color.Gainsboro))
            using (Brush axis = new SolidBrush(Color.FromArgb(175, 185, 194)))
            using (Brush bar = new SolidBrush(Color.FromArgb(69, 163, 226)))
            using (Pen grid = new Pen(Color.FromArgb(65, 72, 80)))
            {
                g.DrawString("Bewegungen / Stunde", titleFont, title, 6, 2);
                string average = "Ø/Tag (7 T): " + snapshot.DailyAverage.ToString("0.0",
                    CultureInfo.GetCultureInfo("de-DE"));
                SizeF averageSize = g.MeasureString(average, titleFont);
                g.DrawString(average, titleFont, title,
                    Math.Max(6, Width - averageSize.Width - 6), 2);
                float left = 25, right = Width - 7;
                float top = 23, bottom = Height - 19;
                if (right <= left || bottom <= top) return;
                int maximum = 1;
                foreach (int count in snapshot.Hours) maximum = Math.Max(maximum, count);
                g.DrawLine(grid, left, bottom, right, bottom);
                g.DrawLine(grid, left, top, right, top);
                g.DrawString(maximum.ToString(), axisFont, axis, 3, top - 6);
                g.DrawString("0", axisFont, axis, 10, bottom - 8);
                float step = (right - left) / 24f;
                for (int i = 0; i < 24; i++)
                {
                    float height = (bottom - top) * snapshot.Hours[i] / maximum;
                    if (height > 0)
                        g.FillRectangle(bar, left + i * step + 1,
                            bottom - height, Math.Max(1, step - 2), height);
                    if (i % 4 == 0 || i == 23)
                    {
                        string label = snapshot.HourLabels[i] ?? "";
                        SizeF size = g.MeasureString(label, axisFont);
                        float x = left + (i + 0.5f) * step - size.Width / 2;
                        x = Math.Max(0, Math.Min(Width - size.Width, x));
                        g.DrawString(label, axisFont, axis, x, Height - 17);
                    }
                }
            }
        }
    }
}
