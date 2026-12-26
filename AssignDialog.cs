using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // "Wer ist das?": assigns one or more events to a known or new person or vehicle,
    // or removes the assignment. The candidates are sorted by similarity to the event.
    internal sealed class AssignDialog : Form
    {
        private readonly Workspace workspace;
        private readonly List<EventRef> events;
        private readonly string kind;
        private readonly RadioButton chooseExisting = new RadioButton(), chooseNew = new RadioButton(), chooseNone = new RadioButton();
        private readonly TextBox newName = new TextBox { Width = 260, Font = Theme.Body };
        private readonly CheckBox withOthers = new CheckBox { AutoSize = true, Font = Theme.Body, Checked = true };
        private readonly FlowLayoutPanel candidates = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Card };
        private readonly List<CandidateTile> tiles = new List<CandidateTile>();
        private readonly List<Image> images = new List<Image>();
        private readonly Button ok = Theme.Button("Zuordnen", true);
        private CandidateTile selected;

        public string TargetId { get; private set; }
        public string NewName { get; private set; }
        public bool WithOthers { get; private set; }

        public AssignDialog(Workspace workspace, List<EventRef> events)
        {
            this.workspace = workspace;
            this.events = events;
            kind = Learning.IdentityKind(events[0].Record.Kind);
            bool person = kind == IdentityKinds.Person;
            Text = person ? "Person zuordnen" : "Fahrzeug zuordnen";
            Font = Theme.Body;
            BackColor = Theme.Page;
            ClientSize = new Size(900, 600);
            MinimumSize = new Size(760, 520);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;

            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2,
                Padding = new Padding(16, 16, 4, 8), BackColor = Theme.Page };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 280));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            Controls.Add(root);
            root.Controls.Add(EventCard(person), 0, 0);
            root.Controls.Add(ChoiceCard(person), 1, 0);

            FlowLayoutPanel buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft,
                BackColor = Theme.Page, Padding = new Padding(0, 8, 8, 0) };
            Button cancel = Theme.Button("Abbrechen");
            cancel.DialogResult = DialogResult.Cancel;
            ok.Click += delegate { Accept(); };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            root.Controls.Add(buttons, 0, 1);
            root.SetColumnSpan(buttons, 2);
            CancelButton = cancel;
            FillCandidates();
            UpdateState();
        }

        // ---- left: what the event shows ---------------------------------------------

        private Control EventCard(bool person)
        {
            Card card = new Card(events.Count == 1 ? "Ereignis" : events.Count + " Ereignisse") { Dock = DockStyle.Fill };
            FlowLayoutPanel stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, BackColor = Theme.Card };
            EventRef first = events[0];
            PictureBox big = new PictureBox { Size = new Size(232, 200), SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Theme.VideoBack, Margin = new Padding(0, 0, 0, 8) };
            big.Image = Keep(Picture(first, true));
            stack.Controls.Add(big);
            if (events.Count > 1)
            {
                FlowLayoutPanel strip = new FlowLayoutPanel { MaximumSize = new Size(236, 0), AutoSize = true, BackColor = Theme.Card,
                    Margin = new Padding(0, 0, 0, 8) };
                foreach (EventRef e in events.Skip(1).Take(12))
                    strip.Controls.Add(new PictureBox { Size = new Size(56, 56), SizeMode = PictureBoxSizeMode.Zoom,
                        BackColor = Theme.VideoBack, Margin = new Padding(0, 0, 4, 4), Image = Keep(Picture(e, true)) });
                stack.Controls.Add(strip);
            }
            List<string> lines = new List<string>();
            lines.Add(first.Record.Kind + " · " + first.Camera.Camera.Name);
            lines.Add(events.Count == 1 ? Format.Local(first.Record.TimeUtc)
                : Format.LocalShort(events.Min(e => e.Record.TimeUtc)) + " – " + Format.LocalShort(events.Max(e => e.Record.TimeUtc)));
            List<string> current = events.Select(e => workspace.Identities.Get(e.Record.IdentityId))
                .Select(i => i == null ? "nicht zugeordnet" : i.Name + (i.Known ? "" : " (unbekannt)")).Distinct().ToList();
            lines.Add("Bisher: " + (current.Count <= 2 ? String.Join(", ", current) : current.Count + " verschiedene"));
            if (!events.Any(e => Features(e) != null && Features(e).HasFeatures))
                lines.Add("\n" + (person ? "Kein Gesicht erkannt" : "Weder Aussehen noch Kennzeichen erfasst") +
                    ": Das Ereignis wird zugeordnet und gezählt, die Erkennung kann daraus aber nichts lernen.");
            Label text = Theme.Label(String.Join("\n", lines), Theme.Body, Theme.SecondaryText);
            text.MaximumSize = new Size(232, 0);
            stack.Controls.Add(text);
            card.Controls.Add(stack);
            return card;
        }

        private readonly Dictionary<EventRef, EventFeatures> loaded = new Dictionary<EventRef, EventFeatures>();

        private EventFeatures Features(EventRef e)
        {
            EventFeatures features;
            if (!loaded.TryGetValue(e, out features)) loaded[e] = features = e.Features();
            return features;
        }

        // The picture of the face or vehicle when it was stored, otherwise the event picture.
        private Image Picture(EventRef e, bool preferCrop)
        {
            EventFeatures features = preferCrop ? Features(e) : null;
            Bitmap crop = features == null ? null : ImageTools.Load(features.Crop);
            return crop ?? (Image)ImageTools.LoadFile(e.Record.ImagePath);
        }

        private Image Keep(Image image)
        {
            if (image != null) images.Add(image);
            return image;
        }

        // ---- right: who it is -----------------------------------------------

        private Control ChoiceCard(bool person)
        {
            Card card = new Card(person ? "Wer ist das?" : "Welches Fahrzeug ist das?") { Dock = DockStyle.Fill };
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Theme.Card };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            chooseExisting.Text = person ? "Bekannte oder angelernte Person (nach Ähnlichkeit sortiert):" :
                "Bekanntes oder angelerntes Fahrzeug (nach Ähnlichkeit sortiert):";
            chooseNew.Text = person ? "Neue Person:" : "Neues Fahrzeug:";
            chooseNone.Text = person ? "Keine bestimmte Person (Zuordnung entfernen)" : "Kein bestimmtes Fahrzeug (Zuordnung entfernen)";
            foreach (RadioButton radio in new[] { chooseExisting, chooseNew, chooseNone })
            {
                radio.AutoSize = true;
                radio.Font = Theme.Body;
                radio.Margin = new Padding(0, 4, 0, 4);
                radio.CheckedChanged += delegate { UpdateState(); };
            }
            chooseExisting.Checked = true;
            layout.Controls.Add(chooseExisting, 0, 0);
            candidates.Margin = new Padding(0, 0, 0, 8);
            layout.Controls.Add(candidates, 0, 1);

            FlowLayoutPanel line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Card, Margin = new Padding(0) };
            line.Controls.Add(chooseNew);
            newName.Margin = new Padding(6, 2, 0, 0);
            newName.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
            newName.AutoCompleteSource = AutoCompleteSource.CustomSource;
            newName.AutoCompleteCustomSource.AddRange(workspace.Identities.List().Where(i => i.Kind == kind && i.Known)
                .Select(i => i.Name).ToArray());
            newName.TextChanged += delegate { if (newName.Focused && newName.Text.Length > 0) chooseNew.Checked = true; UpdateState(); };
            line.Controls.Add(newName);
            layout.Controls.Add(line, 0, 2);
            layout.Controls.Add(chooseNone, 0, 3);

            IdentityInfo source = SingleSource();
            int others = source == null ? 0 : Math.Max(0, OtherEvents(source.Id));
            withOthers.Text = source == null ? "" : "Auch die übrigen " + others + " Ereignisse von „" + source.Name + "“ übernehmen " +
                "(" + source.Name + " ist " + (person ? "dieselbe Person" : "dasselbe Fahrzeug") + ")";
            withOthers.Visible = source != null && others > 0;
            withOthers.Margin = new Padding(0, 8, 0, 0);
            layout.Controls.Add(withOthers, 0, 4);
            Label hint = Theme.Label("Die Erkennung merkt sich " + (person ? "dieses Gesicht" : "dieses Aussehen") +
                " für die gewählte Auswahl, entfernt es beim bisherigen Eintrag und ordnet passende gespeicherte Ereignisse " +
                "danach selbst zu.", Theme.Small, Theme.MutedText);
            hint.MaximumSize = new Size(560, 0);
            hint.Margin = new Padding(0, 8, 0, 0);
            layout.Controls.Add(hint, 0, 5);
            card.Controls.Add(layout);
            return card;
        }

        // The automatically learned entry all events come from, if any.
        private IdentityInfo SingleSource()
        {
            List<string> ids = events.Select(e => workspace.Identities.Resolve(e.Record.IdentityId)).Distinct().ToList();
            if (ids.Count != 1 || ids[0] == null) return null;
            IdentityInfo info = workspace.Identities.Get(ids[0]);
            return info != null && !info.Known ? info : null;
        }

        private int OtherEvents(string identityId)
        {
            int count;
            Learning.Counts(workspace).TryGetValue(identityId, out count);
            return count - events.Count(e => workspace.Identities.Resolve(e.Record.IdentityId) == identityId);
        }

        private void FillCandidates()
        {
            EventFeatures features = events.Select(e => Features(e)).FirstOrDefault(f => f != null && f.HasFeatures);
            List<KeyValuePair<IdentityInfo, float>> ranked = workspace.Identities.Rank(kind, features);
            string current = workspace.Identities.Resolve(events[0].Record.IdentityId);
            float unknownMinimum = kind == IdentityKinds.Person ? 0.30f : VehicleLook.AppearanceThreshold - 0.15f;
            List<KeyValuePair<IdentityInfo, float>> shown = ranked.Where(p => p.Key.Known)
                .OrderByDescending(p => features == null ? 0 : p.Value).ThenBy(p => p.Key.Name).ToList();
            shown.AddRange(ranked.Where(p => !p.Key.Known && (p.Key.Id == current || (features != null && p.Value >= unknownMinimum)))
                .OrderByDescending(p => p.Value).Take(12));
            if (features != null)
                shown = shown.OrderByDescending(p => p.Value >= Strong ? 1 : 0).ThenByDescending(p => p.Key.Known)
                    .ThenByDescending(p => p.Value).ToList();
            foreach (KeyValuePair<IdentityInfo, float> pair in shown)
            {
                CandidateTile tile = new CandidateTile(pair.Key, Keep(ImageTools.Load(workspace.Identities.Sample(pair.Key.Id))),
                    features == null ? "" : Similarity(pair.Value), pair.Key.Id == current);
                tile.Click += delegate { Select(tile); };
                tile.DoubleClick += delegate { Select(tile); Accept(); };
                tiles.Add(tile);
                candidates.Controls.Add(tile);
            }
            if (tiles.Count == 0)
            {
                Label empty = Theme.Label("Noch keine " + (kind == IdentityKinds.Person ? "Personen" : "Fahrzeuge") +
                    " angelernt – unten einen Namen eingeben.", Theme.Body, Theme.MutedText);
                empty.Margin = new Padding(4, 8, 0, 0);
                candidates.Controls.Add(empty);
                chooseNew.Checked = true;
            }
            // A clear match is preselected; it is first in the list.
            else if (features != null && shown[0].Value >= Strong) Select(tiles[0]);
        }

        private float Strong { get { return kind == IdentityKinds.Person ? IdentityStore.FaceLearnThreshold : VehicleLook.AppearanceThreshold; } }

        private string Similarity(float score)
        {
            if (kind == IdentityKinds.Vehicle)
            {
                if (score >= 0.999f) return "gleiches Kennzeichen";
                if (score >= VehicleLook.AppearanceThreshold) return "sehr ähnlich";
                if (score >= VehicleLook.AppearanceThreshold - 0.08f) return "ähnlich";
                return "";
            }
            if (score >= IdentityStore.FaceLearnThreshold) return "sehr ähnlich";
            if (score >= IdentityStore.FaceMatchThreshold) return "ähnlich";
            if (score >= 0.30f) return "etwas ähnlich";
            return "";
        }

        private void Select(CandidateTile tile)
        {
            selected = tile;
            foreach (CandidateTile t in tiles) t.Selected = t == tile;
            chooseExisting.Checked = true;
            UpdateState();
        }

        private void UpdateState()
        {
            candidates.Enabled = true;
            newName.Enabled = true;
            ok.Enabled = chooseNone.Checked || (chooseExisting.Checked && selected != null) ||
                (chooseNew.Checked && newName.Text.Trim().Length > 0);
            withOthers.Enabled = !chooseNone.Checked;
        }

        private void Accept()
        {
            if (!ok.Enabled) return;
            TargetId = chooseExisting.Checked && selected != null ? selected.Identity.Id : null;
            NewName = chooseNew.Checked ? newName.Text.Trim() : null;
            WithOthers = withOthers.Visible && withOthers.Checked && !chooseNone.Checked;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) foreach (Image image in images) image.Dispose();
            base.Dispose(disposing);
        }

        // One person or vehicle: picture, name, status and similarity.
        private sealed class CandidateTile : Control
        {
            public readonly IdentityInfo Identity;
            private readonly Image image;
            private readonly string similarity;
            private readonly bool current;
            private bool selected, hover;

            public CandidateTile(IdentityInfo identity, Image image, string similarity, bool current)
            {
                Identity = identity;
                this.image = image;
                this.similarity = similarity;
                this.current = current;
                Size = new Size(132, 168);
                Margin = new Padding(0, 0, 8, 8);
                Cursor = Cursors.Hand;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }

            public bool Selected { get { return selected; } set { selected = value; Invalidate(); } }

            protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(Theme.Card);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
                using (GraphicsPath path = Theme.Rounded(r, 8))
                using (Brush fill = new SolidBrush(selected ? Theme.AccentLight : hover ? ColorTranslator.FromHtml("#F6F7F9") : Theme.Card))
                using (Pen border = new Pen(selected ? Theme.Accent : Theme.Border, selected ? 2 : 1))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(border, path);
                }
                Rectangle picture = new Rectangle(14, 10, Width - 28, Width - 28);
                using (Brush back = new SolidBrush(Theme.VideoBack)) g.FillRectangle(back, picture);
                if (image != null) ImageTools.DrawFitted(g, image, picture);
                int y = picture.Bottom + 6;
                TextRenderer.DrawText(g, Identity.Name, Theme.Strong, new Rectangle(6, y, Width - 12, 18), Theme.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                string status = (Identity.Known ? "bekannt" : "angelernt") + (current ? " · bisher" : "");
                TextRenderer.DrawText(g, status, Theme.Small, new Rectangle(6, y + 18, Width - 12, 16),
                    Identity.Known ? Theme.Good : Theme.SecondaryText, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
                if (similarity.Length > 0)
                    TextRenderer.DrawText(g, similarity, Theme.Small, new Rectangle(6, y + 33, Width - 12, 16), Theme.Accent,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
            }
        }
    }
}
