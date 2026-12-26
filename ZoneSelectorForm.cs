using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace IntercomRecorder
{
    internal sealed class ZoneSelectorForm : Form
    {
        private readonly Bitmap image;
        private readonly ZoneCanvas canvas;
        private readonly Label count = new Label();
        public List<ExcludedArea> ResultAreas { get; private set; }

        public ZoneSelectorForm(Bitmap snapshot, List<ExcludedArea> current)
        {
            image = snapshot;
            Text = "Ignorierte Bildbereiche";
            Font = new Font("Segoe UI", 9F);
            ClientSize = new Size(960, 690);
            MinimumSize = new Size(600, 450);
            StartPosition = FormStartPosition.CenterParent;
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill,
                ColumnCount = 1, RowCount = 3, Padding = new Padding(10) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
            Controls.Add(layout);
            Label help = new Label { Dock = DockStyle.Fill,
                Text = "Mit gedrückter Maustaste rote Ausschlussbereiche ziehen. Rechtsklick entfernt einen Bereich. Das aufgenommene Video bleibt vollständig.",
                TextAlign = ContentAlignment.MiddleLeft };
            layout.Controls.Add(help, 0, 0);
            canvas = new ZoneCanvas(image, current);
            canvas.Dock = DockStyle.Fill;
            canvas.AreasChanged += delegate { UpdateCount(); };
            layout.Controls.Add(canvas, 0, 1);
            FlowLayoutPanel buttons = new FlowLayoutPanel { Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
            Button remove = new Button { Text = "Auswahl entfernen", AutoSize = true };
            remove.Click += delegate { canvas.RemoveSelected(); };
            buttons.Controls.Add(remove);
            Button clear = new Button { Text = "Alle entfernen", AutoSize = true };
            clear.Click += delegate { canvas.ClearAreas(); };
            buttons.Controls.Add(clear);
            count.AutoSize = true; count.Margin = new Padding(18, 7, 15, 0);
            buttons.Controls.Add(count);
            Button save = new Button { Text = "Übernehmen", AutoSize = true };
            save.Click += delegate {
                ResultAreas = canvas.Areas.Select(a => a.Copy()).ToList();
                DialogResult = DialogResult.OK;
            };
            buttons.Controls.Add(save);
            Button cancel = new Button { Text = "Abbrechen", AutoSize = true,
                DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(cancel);
            layout.Controls.Add(buttons, 0, 2);
            AcceptButton = save; CancelButton = cancel;
            UpdateCount();
        }

        private void UpdateCount()
        { count.Text = canvas.Areas.Count + " Bereich(e)"; }

        protected override void Dispose(bool disposing)
        {
            if (disposing && image != null) image.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class ZoneCanvas : Control
    {
        private readonly Bitmap image;
        private PointF? dragStart;
        private PointF? dragEnd;
        private int selected = -1;
        public readonly List<ExcludedArea> Areas;
        public event EventHandler AreasChanged;

        public ZoneCanvas(Bitmap source, List<ExcludedArea> initial)
        {
            image = source;
            Areas = initial == null ? new List<ExcludedArea>() :
                initial.Where(a => a != null).Select(a => a.Copy()).ToList();
            BackColor = Color.FromArgb(20, 23, 28);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = true;
        }

        private RectangleF ImageRectangle()
        {
            float scale = Math.Min((float)ClientSize.Width / image.Width,
                (float)ClientSize.Height / image.Height);
            if (scale <= 0) return RectangleF.Empty;
            float width = image.Width * scale, height = image.Height * scale;
            return new RectangleF((ClientSize.Width - width) / 2,
                (ClientSize.Height - height) / 2, width, height);
        }

        private PointF ToNormalized(Point location, bool clamp)
        {
            RectangleF display = ImageRectangle();
            if (display.IsEmpty || (!clamp && !display.Contains(location)))
                return new PointF(-1, -1);
            float x = (location.X - display.Left) * 10000f / display.Width;
            float y = (location.Y - display.Top) * 10000f / display.Height;
            return new PointF(Math.Max(0, Math.Min(10000, x)),
                Math.Max(0, Math.Min(10000, y)));
        }

        private RectangleF ToDisplay(ExcludedArea area, RectangleF display)
        {
            return new RectangleF(display.Left + area.X * display.Width / 10000f,
                display.Top + area.Y * display.Height / 10000f,
                area.Width * display.Width / 10000f,
                area.Height * display.Height / 10000f);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            RectangleF display = ImageRectangle();
            if (display.IsEmpty) return;
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(image, display);
            using (SolidBrush shade = new SolidBrush(Color.FromArgb(95, 220, 30, 30)))
            using (Pen edge = new Pen(Color.Red, 2))
            using (Pen selectedEdge = new Pen(Color.Yellow, 3))
            {
                for (int i = 0; i < Areas.Count; i++)
                {
                    RectangleF rect = ToDisplay(Areas[i], display);
                    e.Graphics.FillRectangle(shade, rect);
                    e.Graphics.DrawRectangle(i == selected ? selectedEdge : edge,
                        rect.X, rect.Y, rect.Width, rect.Height);
                }
                if (dragStart.HasValue && dragEnd.HasValue)
                {
                    float left = Math.Min(dragStart.Value.X, dragEnd.Value.X);
                    float top = Math.Min(dragStart.Value.Y, dragEnd.Value.Y);
                    ExcludedArea draft = new ExcludedArea {
                        X = (int)left, Y = (int)top,
                        Width = (int)Math.Abs(dragEnd.Value.X - dragStart.Value.X),
                        Height = (int)Math.Abs(dragEnd.Value.Y - dragStart.Value.Y) };
                    RectangleF rect = ToDisplay(draft, display);
                    e.Graphics.FillRectangle(shade, rect);
                    e.Graphics.DrawRectangle(edge, rect.X, rect.Y, rect.Width, rect.Height);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            PointF point = ToNormalized(e.Location, false);
            if (point.X < 0) return;
            Focus();
            if (e.Button == MouseButtons.Right)
            {
                int hit = FindArea(point);
                if (hit >= 0) { Areas.RemoveAt(hit); selected = -1; Changed(); }
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            dragStart = point; dragEnd = point;
            Capture = true; Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragStart.HasValue) return;
            dragEnd = ToNormalized(e.Location, true);
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragStart.HasValue || e.Button != MouseButtons.Left) return;
            PointF end = ToNormalized(e.Location, true);
            float left = Math.Min(dragStart.Value.X, end.X);
            float top = Math.Min(dragStart.Value.Y, end.Y);
            float width = Math.Abs(end.X - dragStart.Value.X);
            float height = Math.Abs(end.Y - dragStart.Value.Y);
            if (width >= 100 && height >= 100)
            {
                Areas.Add(new ExcludedArea { X = (int)left, Y = (int)top,
                    Width = (int)width, Height = (int)height });
                selected = Areas.Count - 1;
                Changed();
            }
            else selected = FindArea(end);
            dragStart = null; dragEnd = null; Capture = false; Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Delete) { RemoveSelected(); e.Handled = true; }
        }

        private int FindArea(PointF point)
        {
            for (int i = Areas.Count - 1; i >= 0; i--)
                if (ZoneFilter.Contains(new List<ExcludedArea> { Areas[i] }, point.X, point.Y)) return i;
            return -1;
        }

        public void RemoveSelected()
        {
            if (selected < 0 || selected >= Areas.Count) return;
            Areas.RemoveAt(selected); selected = -1; Changed();
        }

        public void ClearAreas()
        {
            Areas.Clear(); selected = -1; Changed();
        }

        private void Changed()
        {
            Invalidate();
            if (AreasChanged != null) AreasChanged(this, EventArgs.Empty);
        }
    }
}
