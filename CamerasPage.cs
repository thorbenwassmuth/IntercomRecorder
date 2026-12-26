using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // List of the cameras as cards with state and actions.
    internal sealed class CamerasPage : UserControl
    {
        private readonly FlowLayoutPanel list = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, BackColor = Theme.Page, Padding = new Padding(0, 4, 0, 0) };
        private readonly Dictionary<string, Label> states = new Dictionary<string, Label>();
        public Action Add;
        public Action<string> Edit, Remove, OpenFolder;

        public CamerasPage()
        {
            BackColor = Theme.Page;
            Dock = DockStyle.Fill;
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                Padding = new Padding(24, 18, 12, 8), BackColor = Theme.Page };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);
            FlowLayoutPanel header = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            header.Controls.Add(Theme.Label("Kameras", Theme.Heading));
            Button add = Theme.Button("Kamera hinzufügen", true);
            add.Margin = new Padding(24, 6, 0, 0);
            add.Click += delegate { if (Add != null) Add(); };
            header.Controls.Add(add);
            root.Controls.Add(header, 0, 0);
            root.Controls.Add(list, 0, 1);
            list.SizeChanged += delegate { foreach (Control c in list.Controls) c.Width = Math.Max(400, list.ClientSize.Width - 16); };
        }

        public void SetCameras(List<CameraConfig> cameras, Func<CameraConfig, string> status)
        {
            list.SuspendLayout();
            foreach (Control c in list.Controls) c.Dispose();
            list.Controls.Clear();
            states.Clear();
            foreach (CameraConfig camera in cameras) list.Controls.Add(CameraCard(camera, status(camera)));
            if (cameras.Count == 0)
                list.Controls.Add(Theme.Label("Noch keine Kamera eingerichtet.", Theme.Body, Theme.SecondaryText));
            list.ResumeLayout();
        }

        public void SetStatus(string id, string text)
        {
            Label label;
            if (states.TryGetValue(id, out label) && !label.IsDisposed) label.Text = text;
        }

        private Control CameraCard(CameraConfig camera, string status)
        {
            Card card = new Card { Height = 96, Width = Math.Max(400, list.ClientSize.Width - 16), Padding = new Padding(18, 12, 14, 12) };
            TableLayoutPanel grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, BackColor = Theme.Card };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.Controls.Add(Theme.Label(camera.Name + (camera.Enabled ? "" : "  (deaktiviert)"), Theme.CardTitle), 0, 0);
            grid.Controls.Add(Theme.Label(Describe(camera), Theme.Small, Theme.SecondaryText), 0, 1);
            Label state = Theme.Label(status, Theme.Small, Theme.MutedText);
            state.AutoEllipsis = true;
            state.AutoSize = false;
            state.Dock = DockStyle.Fill;
            states[camera.Id] = state;
            grid.Controls.Add(state, 0, 2);
            FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Card,
                Margin = new Padding(0, 10, 0, 0) };
            Button edit = Theme.Button("Einstellen", true), folder = Theme.Button("Aufnahmen"), remove = Theme.Button("Entfernen");
            edit.Click += delegate { if (Edit != null) Edit(camera.Id); };
            folder.Click += delegate { if (OpenFolder != null) OpenFolder(camera.Id); };
            remove.Click += delegate { if (Remove != null) Remove(camera.Id); };
            buttons.Controls.AddRange(new Control[] { edit, folder, remove });
            grid.Controls.Add(buttons, 1, 0);
            grid.SetRowSpan(buttons, 3);
            card.Controls.Add(grid);
            return card;
        }

        private static string Describe(CameraConfig c)
        {
            string source = c.SourceType == "USB" ? "USB-Kamera " + c.UsbVideoName : c.SourceType == DoorBird.SourceType ?
                "DoorBird " + (DoorBird.BaseUri(c.Url) == null ? "" : DoorBird.BaseUri(c.Url).Host) + (c.DoorBirdUseRtsp ? " (RTSP mit Ton)" : " (MJPEG)") :
                (c.SourceType == "FFmpeg" ? "Stream " : "MJPEG ") + Hide(c.Url);
            return source + " · Auslöser: " + c.DetectionMode + (c.AutoLearn && c.DetectionMode != "Pixelbewegung" ? " · Anlernen ein" : "") +
                " · " + (c.MotionOnly ? "Aufnahme bei Bewegung" : "Daueraufnahme") + " · Ordner " + c.Folder;
        }

        private static string Hide(string url)
        {
            Uri parsed;
            return Uri.TryCreate(url, UriKind.Absolute, out parsed) ? parsed.Scheme + "://" + parsed.Host + (parsed.IsDefaultPort ? "" : ":" + parsed.Port) : url;
        }
    }
}
