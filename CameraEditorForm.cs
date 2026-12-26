using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace IntercomRecorder
{
    internal sealed class CameraEditorForm : Form
    {
        private const int SourceMjpeg = 0, SourceFfmpeg = 1, SourceUsb = 2, SourceDoorBird = 3;
        private readonly CameraConfig source;
        private readonly AiDetector ai;
        private readonly AppearanceEncoder appearance;
        private readonly TextBox name = new TextBox(), url = new TextBox(), user = new TextBox(),
            password = new TextBox(), folder = new TextBox(), imageFolder = new TextBox(),
            ftpHost = new TextBox(), ftpUser = new TextBox(), ftpPassword = new TextBox(),
            ftpRemoteFolder = new TextBox();
        private readonly ComboBox sourceType = new ComboBox(), detection = new ComboBox(),
            usbVideo = new ComboBox(), usbAudio = new ComboBox(), arrivalDirection = new ComboBox();
        private readonly Button refreshUsb = new Button(), doorbirdTest = new Button();
        private readonly CheckBox enabled = new CheckBox(), certificate = new CheckBox(),
            motion = new CheckBox(), mailMotion = new CheckBox(), mailPerson = new CheckBox(),
            mailVehicle = new CheckBox(), mailKnown = new CheckBox(), mailUnknown = new CheckBox(),
            mailHighActivity = new CheckBox(), mailDoorbell = new CheckBox(), mailDwell = new CheckBox(),
            saveImages = new CheckBox(), ftpEnabled = new CheckBox(), ftpTls = new CheckBox(),
            ftpDeleteOld = new CheckBox(), autoLearn = new CheckBox(),
            doorbirdRtsp = new CheckBox(), doorbirdRing = new CheckBox(), doorbirdMotion = new CheckBox();
        private readonly NumericUpDown sensitivity = Num(1, 40), fps = Num(1, 30),
            segment = Num(1, 60), pre = Num(0, 30), post = Num(1, 120),
            retention = Num(0, 3650), confidence = Num(20, 95), ftpPort = Num(1, 65535),
            imageCooldown = Num(0, 3600), reconnect = Num(1, 3600), identifyDelay = Num(0, 60),
            dwellHours = Num(1, 336), dwellThreshold = Num(1, 1000);
        private readonly NumericUpDown activityThreshold = Num(1, 1000);
        private readonly NumericUpDown activityWindow = Num(15, 240);
        private readonly ListBox vehicles = new ListBox();
        private readonly List<KnownVehicle> known;
        private readonly List<ExcludedArea> excluded;
        private readonly Button zonesButton = new Button();
        private readonly TabControl tabs = new TabControl();
        private readonly TabPage sourcePage = new TabPage("Kamera"),
            recordingPage = new TabPage("Aufnahme"),
            imagesPage = new TabPage("Bilder & FTP"),
            emailPage = new TabPage("E-Mail & Aktivität"),
            learnPage = new TabPage("Anlernen");
        private Label urlLabel;
        private Control doorbirdRow, doorbirdLabel;
        private Bitmap sampleImage;
        public CameraConfig Result { get; private set; }

        private static NumericUpDown Num(int min, int max)
        { return new NumericUpDown { Minimum = min, Maximum = max, Width = 110 }; }

        public CameraEditorForm(CameraConfig camera, AiDetector detector, AppearanceEncoder appearance,
            Bitmap snapshot = null)
        {
            source = camera; ai = detector; this.appearance = appearance;
            sampleImage = snapshot;
            known = camera.KnownVehicles.Select(v => new KnownVehicle {
                Name = v.Name, Plate = v.Plate, Fingerprint = v.Fingerprint, Appearance = v.Appearance }).ToList();
            excluded = (camera.ExcludedAreas ?? new List<ExcludedArea>())
                .Where(a => a != null).Select(a => a.Copy()).ToList();
            Text = "Kamera einstellen"; Font = new Font("Segoe UI", 9F);
            ClientSize = new Size(780, 660); MinimumSize = new Size(720, 540);
            StartPosition = FormStartPosition.CenterParent;
            tabs.Dock = DockStyle.Fill;
            tabs.TabPages.AddRange(new[] { sourcePage, recordingPage, imagesPage, emailPage, learnPage });
            Controls.Add(tabs);
            Panel footer = new Panel { Dock = DockStyle.Bottom, Height = 55 };
            Controls.Add(footer);
            Button save = new Button { Text = "Speichern", Width = 105, Height = 31,
                Left = 540, Top = 11, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            save.Click += delegate { SaveCamera(); }; footer.Controls.Add(save);
            Button cancel = new Button { Text = "Abbrechen", Width = 105, Height = 31,
                Left = 653, Top = 11, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; }; footer.Controls.Add(cancel);
            AcceptButton = save; CancelButton = cancel;
            BuildSourcePage(camera);
            BuildRecordingPage(camera);
            BuildImagesPage(camera);
            BuildEmailPage(camera);
            BuildLearnPage(camera);
        }

        private void BuildSourcePage(CameraConfig camera)
        {
            TableLayoutPanel rows = NewRows(sourcePage);
            Add(rows, "Name", name); name.Text = camera.Name;
            enabled.Text = "Kamera überwachen"; enabled.Checked = camera.Enabled; Add(rows, "Aktiv", enabled);
            sourceType.DropDownStyle = ComboBoxStyle.DropDownList;
            sourceType.Width = 330;
            sourceType.Items.AddRange(new object[] { "MJPEG (ohne Ton)",
                "RTSP / HLS / HTTP (Ton falls vorhanden)", "USB-Kamera / Webcam (Mikrofon optional)",
                "DoorBird-Videotürstation (Klingel, Ton)" });
            sourceType.SelectedIndex = camera.SourceType == "USB" ? SourceUsb :
                camera.SourceType == "FFmpeg" ? SourceFfmpeg :
                camera.SourceType == DoorBird.SourceType ? SourceDoorBird : SourceMjpeg;
            Add(rows, "Streamtyp", sourceType);
            urlLabel = Add(rows, "Stream-Adresse", url);
            if (camera.SourceType == DoorBird.SourceType)
            {
                Uri doorbird = DoorBird.BaseUri(camera.Url);
                url.Text = doorbird == null ? camera.Url : doorbird.Scheme == "http" && doorbird.IsDefaultPort
                    ? doorbird.Host : doorbird.GetLeftPart(UriPartial.Authority);
            }
            else url.Text = camera.Url;
            Add(rows, "Benutzername", user); user.Text = camera.Username;
            password.UseSystemPasswordChar = true; Add(rows, "Passwort", password); password.Text = camera.Password;
            Add(rows, "", new Label { Text = "Passwortspeicherung im Windows-Tresor.",
                Width = 410, Height = 23 });

            FlowLayoutPanel doorbirdBox = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false };
            doorbirdRtsp.Text = "Video über RTSP mit Ton (sonst MJPEG ohne Ton)";
            doorbirdRtsp.Checked = camera.DoorBirdUseRtsp;
            doorbirdRing.Text = "Klingeln erkennen: Aufnahme, Ereignis und optional E-Mail mit Bild";
            doorbirdRing.Checked = camera.DoorBirdRingEvents;
            doorbirdMotion.Text = "Bewegungsmelder der DoorBird startet ebenfalls eine Aufnahme";
            doorbirdMotion.Checked = camera.DoorBirdMotionTrigger;
            foreach (CheckBox box in new[] { doorbirdRtsp, doorbirdRing, doorbirdMotion })
            { box.AutoSize = true; box.Margin = new Padding(0, 2, 0, 2); doorbirdBox.Controls.Add(box); }
            doorbirdTest.Text = "DoorBird prüfen"; doorbirdTest.AutoSize = true;
            doorbirdTest.Click += delegate { TestDoorBird(); };
            doorbirdBox.Controls.Add(doorbirdTest);
            doorbirdBox.Controls.Add(new Label { AutoSize = false, Width = 470, Height = 34,
                Text = "Adresse ohne http://, z. B. 192.168.1.50. Der DoorBird-Benutzer braucht die Rechte für Live-Bild und Ereignisse." });
            doorbirdRtsp.CheckedChanged += delegate { UpdateSourceControls(); };
            doorbirdLabel = Add(rows, "DoorBird", doorbirdBox);
            doorbirdRow = doorbirdBox;

            certificate.Text = "Selbst signiertes Kamerazertifikat akzeptieren";
            certificate.Checked = camera.AllowCameraCertificate; Add(rows, "HTTPS", certificate);
            reconnect.Value = Math.Max(1, Math.Min(3600, camera.ReconnectSeconds));
            Add(rows, "Neuer Versuch nach (s)", reconnect);
            new ToolTip().SetToolTip(reconnect,
                "Wartezeit nach einer unterbrochenen Verbindung. Bei wiederholten Fehlern wächst sie bis 5 Minuten.");
            usbVideo.DropDownStyle = ComboBoxStyle.DropDownList; usbVideo.Width = 320;
            usbAudio.DropDownStyle = ComboBoxStyle.DropDownList; usbAudio.Width = 320;
            refreshUsb.Text = "Geräte suchen"; refreshUsb.AutoSize = true;
            refreshUsb.Click += delegate { RefreshUsbDevices(); };
            Add(rows, "USB-Kamera", usbVideo);
            Add(rows, "USB-Mikrofon", usbAudio);
            Add(rows, "", refreshUsb);
            PopulateUsbDevices(new List<UsbDevice>());
            sourceType.SelectedIndexChanged += delegate {
                UpdateSourceControls();
                if (sourceType.SelectedIndex == SourceUsb && usbVideo.Items.Count <= 1 && IsHandleCreated)
                    BeginInvoke((MethodInvoker)delegate { RefreshUsbDevices(); });
            };
            Shown += delegate {
                if (sourceType.SelectedIndex == SourceUsb && usbVideo.Items.Count <= 1)
                    RefreshUsbDevices();
            };
        }

        private void BuildRecordingPage(CameraConfig camera)
        {
            TableLayoutPanel rows = NewRows(recordingPage);
            FlowLayoutPanel folderRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            folder.Width = 340; folder.Text = camera.Folder; folderRow.Controls.Add(folder);
            Button browse = new Button { Text = "Wählen …", AutoSize = true };
            browse.Click += delegate { using (FolderBrowserDialog d = new FolderBrowserDialog())
                { if (d.ShowDialog(this) == DialogResult.OK) folder.Text = d.SelectedPath; } };
            folderRow.Controls.Add(browse); Add(rows, "Speicherordner", folderRow);
            motion.Text = "Nur bei erkannter Bewegung"; motion.Checked = camera.MotionOnly;
            Add(rows, "Aufnahme", motion);
            detection.DropDownStyle = ComboBoxStyle.DropDownList;
            detection.Width = 300;
            detection.Items.AddRange(new object[] { "Pixelbewegung", "Personen", "Fahrzeuge", "Personen und Fahrzeuge" });
            detection.SelectedItem = camera.DetectionMode;
            if (detection.SelectedIndex < 0) detection.SelectedIndex = 0;
            Add(rows, "Auslöser", detection);
            zonesButton.Width = 300; zonesButton.Height = 28;
            zonesButton.Click += delegate { EditZones(); };
            UpdateZonesButton();
            Add(rows, "Ignorierte Bereiche", zonesButton);
            sensitivity.Value = Math.Max(1, Math.Min(40, camera.SensitivityPercent));
            Add(rows, "Pixel-Empfindlichkeit (%)", sensitivity);
            confidence.Value = Math.Max(20, Math.Min(95, camera.AiConfidencePercent == 0 ? 55 : camera.AiConfidencePercent));
            Add(rows, "KI-Sicherheit (%)", confidence);
            new ToolTip().SetToolTip(confidence, "Mindest-Sicherheit der Objekterkennung. Eine zusätzliche Bildänderung ist für die Aufnahme erforderlich.");
            fps.Value = Math.Max(1, Math.Min(30, camera.FramesPerSecond)); Add(rows, "Bilder pro Sekunde", fps);
            segment.Value = Math.Max(1, Math.Min(60, camera.SegmentMinutes)); Add(rows, "Clip-Länge max. (min)", segment);
            pre.Value = Math.Max(0, Math.Min(30, camera.PrerollSeconds)); Add(rows, "Vorlauf MJPEG (s)", pre);
            post.Value = Math.Max(1, Math.Min(120, camera.PostrollSeconds)); Add(rows, "Nachlauf (s)", post);
            retention.Value = Math.Max(0, Math.Min(3650, camera.RetentionDays));
            Add(rows, "Löschen nach Tagen (0 = nie)", retention);
        }

        private void BuildImagesPage(CameraConfig camera)
        {
            TableLayoutPanel rows = NewRows(imagesPage);
            saveImages.Text = "Bei neuer Bewegung ein JPG speichern";
            saveImages.Checked = camera.SaveMotionImages; Add(rows, "Bewegungsbilder", saveImages);
            imageCooldown.Value = Math.Max(0, Math.Min(3600, camera.MotionImageCooldownSeconds));
            Add(rows, "Mindestabstand Bilder (s)", imageCooldown);
            FlowLayoutPanel imageFolderRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            imageFolder.Width = 340;
            string suggestedImageFolder = Path.Combine(camera.Folder, "Bewegungsbilder");
            imageFolder.Text = String.IsNullOrWhiteSpace(camera.MotionImageFolder)
                ? suggestedImageFolder : camera.MotionImageFolder;
            folder.TextChanged += delegate {
                if (imageFolder.Text == suggestedImageFolder)
                {
                    suggestedImageFolder = Path.Combine(folder.Text, "Bewegungsbilder");
                    imageFolder.Text = suggestedImageFolder;
                }
            };
            imageFolderRow.Controls.Add(imageFolder);
            Button imageBrowse = new Button { Text = "Wählen …", AutoSize = true };
            imageBrowse.Click += delegate { using (FolderBrowserDialog d = new FolderBrowserDialog())
                { if (d.ShowDialog(this) == DialogResult.OK) imageFolder.Text = d.SelectedPath; } };
            imageFolderRow.Controls.Add(imageBrowse); Add(rows, "Bildordner", imageFolderRow);
            ftpEnabled.Text = "Bewegungsbilder automatisch hochladen";
            ftpEnabled.Checked = camera.FtpEnabled; Add(rows, "FTP", ftpEnabled);
            ftpDeleteOld.Text = "Alte FTP-Bewegungsbilder löschen";
            ftpDeleteOld.Checked = camera.FtpDeleteOldImages;
            Add(rows, "FTP-Aufbewahrung", ftpDeleteOld);
            ftpDeleteOld.Enabled = ftpEnabled.Checked;
            ftpEnabled.CheckedChanged += delegate { ftpDeleteOld.Enabled = ftpEnabled.Checked; };
            new ToolTip().SetToolTip(ftpDeleteOld,
                "Verwendet die eingestellte Anzahl Tage. Löscht nur Bilder dieser Kamera im FTP-Zielordner.");
            ftpHost.Text = camera.FtpHost ?? ""; Add(rows, "FTP-Server", ftpHost);
            ftpPort.Value = Math.Max(1, Math.Min(65535, camera.FtpPort)); Add(rows, "FTP-Port", ftpPort);
            ftpTls.Text = "Explizites FTPS (TLS; empfohlen)";
            ftpTls.Checked = camera.FtpUseTls; Add(rows, "Verschlüsselung", ftpTls);
            ftpUser.Text = camera.FtpUsername ?? ""; Add(rows, "FTP-Benutzername", ftpUser);
            ftpPassword.UseSystemPasswordChar = true;
            ftpPassword.Text = camera.FtpPassword ?? ""; Add(rows, "FTP-Passwort", ftpPassword);
            Add(rows, "", new Label { Text = "FTP-Passwortspeicherung im Windows-Tresor.",
                Width = 410, Height = 23 });
            ftpRemoteFolder.Text = camera.FtpRemoteFolder ?? "";
            Add(rows, "FTP-Zielordner", ftpRemoteFolder);
            new ToolTip().SetToolTip(ftpRemoteFolder,
                "Ordner relativ zum Anmeldeverzeichnis; muss bereits existieren. Leer = Anmeldeverzeichnis.");
        }

        private void BuildEmailPage(CameraConfig camera)
        {
            TableLayoutPanel rows = NewRows(emailPage);
            mailMotion.Text = "Pixelbewegung"; mailMotion.Checked = camera.EmailOnMotion; Add(rows, "E-Mail-Auslöser", mailMotion);
            mailPerson.Text = "Person"; mailPerson.Checked = camera.EmailOnPerson; Add(rows, "", mailPerson);
            mailVehicle.Text = "Fahrzeug (sofort, ohne Prüfung bekannt/unbekannt)"; mailVehicle.Checked = camera.EmailOnVehicle;
            Add(rows, "", mailVehicle);
            mailKnown.Text = "Bekanntes Fahrzeug (nach der Prüfung)"; mailKnown.Checked = camera.EmailOnKnownVehicle;
            Add(rows, "", mailKnown);
            mailUnknown.Text = "Unbekanntes Fahrzeug (nach der Prüfung)"; mailUnknown.Checked = camera.EmailOnUnknownVehicle;
            Add(rows, "", mailUnknown);
            mailDoorbell.Text = "Klingel (DoorBird, mit Bild im Anhang)"; mailDoorbell.Checked = camera.EmailOnDoorbell;
            Add(rows, "", mailDoorbell);
            mailHighActivity.Text = "Erhöhte Aktivität melden";
            mailHighActivity.Checked = camera.EmailOnHighActivity;
            Add(rows, "Aktivitätsalarm", mailHighActivity);
            activityThreshold.Value = Math.Max(1, Math.Min(1000,
                camera.HighActivityThresholdPercent <= 0 ? 25 : camera.HighActivityThresholdPercent));
            Add(rows, "Abweichung vom Ø (%)", activityThreshold);
            activityWindow.Increment = 5;
            activityWindow.Value = Math.Max(15, Math.Min(240,
                camera.ActivityWindowMinutes <= 0 ? 60 : camera.ActivityWindowMinutes));
            Add(rows, "Gleitendes Zeitfenster (min)", activityWindow);
            activityThreshold.Enabled = activityWindow.Enabled = mailHighActivity.Checked;
            mailHighActivity.CheckedChanged += delegate {
                activityThreshold.Enabled = activityWindow.Enabled = mailHighActivity.Checked;
            };
            Add(rows, "", new Label { Text = "Vergleich mit demselben Zeitfenster an den letzten drei Wochentagen, Samstagen oder Sonntagen.",
                Width = 405, Height = 36 });
            mailDwell.Text = "Längere Verweildauer von Personen melden";
            mailDwell.Checked = camera.EmailOnLongDwell;
            Add(rows, "Verweildauer", mailDwell);
            dwellHours.Value = Math.Max(1, Math.Min(336, camera.DwellWindowHours));
            Add(rows, "Aktueller Zeitraum (Stunden)", dwellHours);
            dwellThreshold.Value = Math.Max(1, Math.Min(1000, camera.DwellThresholdPercent));
            Add(rows, "Überschreitung des Ø (%)", dwellThreshold);
            dwellHours.Enabled = dwellThreshold.Enabled = mailDwell.Checked;
            mailDwell.CheckedChanged += delegate { dwellHours.Enabled = dwellThreshold.Enabled = mailDwell.Checked; };
            Add(rows, "", new Label { Text = "Ø Verweildauer im aktuellen Zeitraum gegen den Ø der Aufenthalte davor (bis 28 Tage). " +
                "Erst ab 3 aktuellen und 10 früheren Aufenthalten; höchstens eine Meldung je Zeitraum.",
                Width = 405, Height = 50 });
        }

        private void BuildLearnPage(CameraConfig camera)
        {
            TableLayoutPanel rows = NewRows(learnPage);
            autoLearn.Text = "Personen (Gesicht) und Fahrzeuge (Kennzeichen, Aussehen) automatisch anlernen";
            autoLearn.Checked = camera.AutoLearn;
            Add(rows, "Anlernen", autoLearn);
            identifyDelay.Value = Math.Max(0, Math.Min(60, camera.IdentifyDelaySeconds));
            Add(rows, "Prüfen ab Sichtdauer (s)", identifyDelay);
            Add(rows, "", new Label { Width = 450, Height = 64, Text = "Ob es sich um eine Person oder ein Fahrzeug handelt, wird immer erkannt. " +
                "Ob sie bekannt oder unbekannt sind, wird erst geprüft, wenn sie mindestens so lange im Bild sind. " +
                "Gesichtsdaten sind biometrische Daten – nur für das eigene Grundstück verwenden." });
            arrivalDirection.DropDownStyle = ComboBoxStyle.DropDownList;
            arrivalDirection.Width = 220;
            arrivalDirection.Items.AddRange(ArrivalDirections.All);
            arrivalDirection.SelectedItem = camera.ArrivalDirection;
            if (arrivalDirection.SelectedIndex < 0) arrivalDirection.SelectedIndex = 0;
            Add(rows, "Ankunft ist Fahrtrichtung", arrivalDirection);
            Add(rows, "", new Label { Width = 450, Height = 50, Text = "Automatisch: Parkt ein Fahrzeug im Bild, gilt die Fahrt davor als Ankunft " +
                "und die danach als Abfahrt; sonst gilt Näherkommen als Ankunft. Die Gegenrichtung ist jeweils die Abfahrt." });
            vehicles.Width = 450; vehicles.Height = 80; RefreshVehicles(); Add(rows, "Bekannte Fahrzeuge", vehicles);
            FlowLayoutPanel vehicleButtons = new FlowLayoutPanel { AutoSize = true };
            Button addVehicle = new Button { Text = "Hinzufügen …", AutoSize = true };
            addVehicle.Click += delegate { AddVehicle(); }; vehicleButtons.Controls.Add(addVehicle);
            Button removeVehicle = new Button { Text = "Entfernen", AutoSize = true };
            removeVehicle.Click += delegate { if (vehicles.SelectedIndex >= 0) { known.RemoveAt(vehicles.SelectedIndex); RefreshVehicles(); } };
            vehicleButtons.Controls.Add(removeVehicle); Add(rows, "", vehicleButtons);
            Add(rows, "", new Label { Width = 450, Height = 36, Text = "Angelernte Personen und Fahrzeuge lassen sich unter " +
                "„Auswertung“ benennen, zusammenführen und löschen." });
            UpdateSourceControls();
        }

        private static TableLayoutPanel NewRows(TabPage page)
        {
            TableLayoutPanel rows = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true,
                ColumnCount = 2, Padding = new Padding(14), AutoSize = false };
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 215));
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.Controls.Add(rows);
            return rows;
        }

        private static Label Add(TableLayoutPanel panel, string label, Control control)
        {
            int row = panel.RowCount++;
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Label caption = new Label { Text = label, AutoSize = true, Margin = new Padding(3, 8, 3, 7) };
            panel.Controls.Add(caption, 0, row);
            control.Margin = new Padding(3, 3, 3, 7);
            if (control is TextBox) control.Dock = DockStyle.Top;
            if (control is CheckBox) { control.Width = 470; control.Height = 27; }
            panel.Controls.Add(control, 1, row);
            return caption;
        }

        private void UpdateSourceControls()
        {
            int kind = sourceType.SelectedIndex;
            bool usb = kind == SourceUsb, doorbird = kind == SourceDoorBird;
            url.Enabled = user.Enabled = password.Enabled = certificate.Enabled = !usb;
            usbVideo.Enabled = usbAudio.Enabled = refreshUsb.Enabled = usb;
            if (urlLabel != null) urlLabel.Text = doorbird ? "DoorBird-Adresse (IP)" : "Stream-Adresse";
            if (doorbirdRow != null) doorbirdRow.Visible = doorbirdLabel.Visible = doorbird;
            pre.Enabled = kind == SourceMjpeg || (doorbird && !doorbirdRtsp.Checked);
            mailDoorbell.Enabled = doorbird;
        }

        private async void TestDoorBird()
        {
            Uri address = DoorBird.BaseUri(url.Text);
            if (address == null) { Invalid(sourcePage, "Bitte die IP-Adresse der DoorBird eingeben, z. B. 192.168.1.50."); return; }
            string account = user.Text.Trim(), secret = password.Text;
            bool allow = certificate.Checked;
            doorbirdTest.Enabled = false;
            doorbirdTest.Text = "Prüfung läuft …";
            try
            {
                string info = await Task.Run(() => DoorBird.QueryInfo(address, account, secret, allow));
                if (!IsDisposed) MessageBox.Show(this, "Verbindung erfolgreich: " + info, "DoorBird",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                System.Net.WebException web = ex as System.Net.WebException;
                System.Net.HttpWebResponse response = web == null ? null : web.Response as System.Net.HttpWebResponse;
                string message = response != null && response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                    ? "Benutzername oder Passwort wurden abgelehnt." : ex.Message;
                if (!IsDisposed) MessageBox.Show(this, "DoorBird nicht erreichbar: " + message, "DoorBird",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                if (!IsDisposed) { doorbirdTest.Enabled = true; doorbirdTest.Text = "DoorBird prüfen"; }
            }
        }

        private void PopulateUsbDevices(List<UsbDevice> devices)
        {
            UsbDevice selectedVideo = usbVideo.SelectedItem as UsbDevice;
            UsbDevice selectedAudio = usbAudio.SelectedItem as UsbDevice;
            string videoId = selectedVideo == null ? source.UsbVideoId : selectedVideo.Id;
            string audioId = selectedAudio == null ? source.UsbAudioId : selectedAudio.Id;
            usbVideo.Items.Clear(); usbAudio.Items.Clear();
            usbAudio.Items.Add(new UsbDevice { Name = "Ohne Mikrofon", Id = "" });
            foreach (UsbDevice device in devices)
                (device.IsVideo ? usbVideo : usbAudio).Items.Add(device);
            SelectUsb(usbVideo, videoId, source.UsbVideoName);
            SelectUsb(usbAudio, audioId, source.UsbAudioName);
            if (usbAudio.SelectedIndex < 0) usbAudio.SelectedIndex = 0;
        }

        private static void SelectUsb(ComboBox combo, string id, string name)
        {
            if (String.IsNullOrWhiteSpace(id)) return;
            for (int i = 0; i < combo.Items.Count; i++)
                if ((combo.Items[i] as UsbDevice).Id == id)
                { combo.SelectedIndex = i; return; }
            combo.Items.Add(new UsbDevice { Id = id,
                Name = (String.IsNullOrWhiteSpace(name) ? id : name) + " (nicht verbunden)" });
            combo.SelectedIndex = combo.Items.Count - 1;
        }

        private async void RefreshUsbDevices()
        {
            refreshUsb.Enabled = false; refreshUsb.Text = "Suche läuft …";
            try
            {
                string ffmpeg = AppPaths.ProgramFile("ffmpeg.exe");
                List<UsbDevice> devices = await Task.Run(() => UsbDeviceEnumerator.List(ffmpeg));
                if (IsDisposed) return;
                PopulateUsbDevices(devices);
                refreshUsb.Text = devices.Any(d => d.IsVideo) ? "Geräte erneut suchen" :
                    "Keine USB-Kamera gefunden – erneut suchen";
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    refreshUsb.Text = "Geräte erneut suchen";
                    MessageBox.Show(this, "USB-Geräte konnten nicht gesucht werden: " + ex.Message,
                        "USB-Kamera", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally { if (!IsDisposed) refreshUsb.Enabled = sourceType.SelectedIndex == SourceUsb; }
        }

        private void RefreshVehicles()
        { vehicles.Items.Clear(); foreach (KnownVehicle v in known) vehicles.Items.Add(v); }

        private void UpdateZonesButton()
        { zonesButton.Text = "Bereiche auswählen … (" + excluded.Count + ")"; }

        private void EditZones()
        {
            if (sampleImage == null)
            {
                using (OpenFileDialog dialog = new OpenFileDialog {
                    Title = "Kamerabild zum Markieren wählen",
                    Filter = "Bilder|*.jpg;*.jpeg;*.png;*.bmp" })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    try
                    {
                        using (Bitmap loaded = new Bitmap(dialog.FileName))
                            sampleImage = new Bitmap(loaded);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "Bild konnte nicht geöffnet werden: " + ex.Message);
                        return;
                    }
                }
            }
            using (ZoneSelectorForm form = new ZoneSelectorForm(new Bitmap(sampleImage), excluded))
                if (form.ShowDialog(this) == DialogResult.OK)
                {
                    excluded.Clear();
                    excluded.AddRange(form.ResultAreas);
                    UpdateZonesButton();
                }
        }

        private void AddVehicle()
        {
            using (Form dialog = new Form { Text = "Fahrzeug anlernen", ClientSize = new Size(480, 200),
                Font = Font, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog })
            {
                Label l1 = new Label { Text = "Name", Left = 12, Top = 15, Width = 100 };
                TextBox vehicleName = new TextBox { Left = 115, Top = 12, Width = 340 };
                Label l2 = new Label { Text = "Kennzeichen", Left = 12, Top = 50, Width = 100 };
                TextBox plate = new TextBox { Left = 115, Top = 47, Width = 340 };
                Label l3 = new Label { Text = "Fahrzeugfoto (optional)", Left = 12, Top = 85, Width = 145 };
                TextBox photo = new TextBox { Left = 160, Top = 82, Width = 210, ReadOnly = true };
                Button choose = new Button { Text = "Wählen …", Left = 375, Top = 81, Width = 82 };
                choose.Click += delegate { using (OpenFileDialog d = new OpenFileDialog {
                    Filter = "Bilder|*.jpg;*.jpeg;*.png;*.bmp" })
                    { if (d.ShowDialog(dialog) == DialogResult.OK) photo.Text = d.FileName; } };
                Label l4 = new Label { Left = 12, Top = 112, Width = 450, Height = 30,
                    Text = "Das Foto am besten aus dem Blickwinkel dieser Kamera aufnehmen (z. B. ein gespeichertes Bewegungsbild)." };
                Button ok = new Button { Text = "Speichern", Left = 265, Top = 155, Width = 90, DialogResult = DialogResult.OK };
                Button cancel = new Button { Text = "Abbrechen", Left = 365, Top = 155, Width = 90, DialogResult = DialogResult.Cancel };
                dialog.Controls.AddRange(new Control[] { l1, vehicleName, l2, plate, l3, photo, choose, l4, ok, cancel });
                dialog.AcceptButton = ok; dialog.CancelButton = cancel;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                if (String.IsNullOrWhiteSpace(vehicleName.Text)) { MessageBox.Show(this, "Bitte einen Namen eingeben."); return; }
                KnownVehicle item = new KnownVehicle { Name = vehicleName.Text.Trim(),
                    Plate = VehicleRecognition.NormalizePlate(plate.Text) };
                if (!String.IsNullOrEmpty(photo.Text))
                {
                    try
                    {
                        if (ai == null) throw new InvalidOperationException("KI-Modell nicht geladen.");
                        using (Bitmap image = new Bitmap(photo.Text))
                        {
                            Detection found = ai.Detect(image, 0.45f)
                                .Where(d => d.Kind == "Fahrzeug")
                                .OrderByDescending(d => d.Box.Width * d.Box.Height).FirstOrDefault();
                            if (found == null) throw new InvalidOperationException("Auf dem Bild wurde kein Fahrzeug erkannt.");
                            item.Fingerprint = VehicleRecognition.Fingerprint(image, found.Box);
                            if (appearance != null)
                            {
                                VehicleLook look = appearance.Encode(image, found.Box);
                                if (look != null) item.Appearance = look.Serialize();
                            }
                        }
                    }
                    catch (Exception ex) { MessageBox.Show(this, ex.Message, "Bildmuster", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                }
                known.Add(item); RefreshVehicles();
            }
        }

        private void SaveCamera()
        {
            int kind = sourceType.SelectedIndex;
            bool usb = kind == SourceUsb, doorbird = kind == SourceDoorBird;
            Uri parsed = null;
            if (doorbird)
            {
                parsed = DoorBird.BaseUri(url.Text);
                if (parsed == null)
                { Invalid(sourcePage, "Bitte die IP-Adresse oder den Namen der DoorBird eingeben, z. B. 192.168.1.50."); return; }
            }
            else if (!usb && (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out parsed) ||
                (parsed.Scheme != "http" && parsed.Scheme != "https" && parsed.Scheme != "rtsp" && parsed.Scheme != "rtsps") ||
                !String.IsNullOrEmpty(parsed.UserInfo)))
            { Invalid(sourcePage, "Bitte eine gültige Stream-Adresse eingeben."); return; }
            if (kind == SourceMjpeg && parsed.Scheme != "http" && parsed.Scheme != "https")
            { Invalid(sourcePage, "MJPEG benötigt HTTP oder HTTPS."); return; }
            UsbDevice videoDevice = usbVideo.SelectedItem as UsbDevice;
            UsbDevice audioDevice = usbAudio.SelectedItem as UsbDevice;
            if (usb && (videoDevice == null || String.IsNullOrWhiteSpace(videoDevice.Id)))
            { Invalid(sourcePage, "Bitte eine USB-Kamera auswählen."); return; }
            if (String.IsNullOrWhiteSpace(folder.Text))
            { Invalid(recordingPage, "Bitte Speicherordner wählen."); return; }
            string fullFolder;
            try { fullFolder = Path.GetFullPath(folder.Text.Trim()); }
            catch (Exception ex) { Invalid(recordingPage, "Speicherordner ist ungültig: " + ex.Message); return; }
            string fullImageFolder = "";
            if (saveImages.Checked || !String.IsNullOrWhiteSpace(imageFolder.Text))
            {
                try { fullImageFolder = Path.GetFullPath(imageFolder.Text.Trim()); }
                catch (Exception ex) { Invalid(imagesPage, "Bildordner ist ungültig: " + ex.Message); return; }
            }
            if (saveImages.Checked && String.IsNullOrWhiteSpace(fullImageFolder))
            { Invalid(imagesPage, "Bitte einen Bildordner wählen."); return; }
            if (ftpEnabled.Checked)
            {
                Uri ftpUri;
                string host = ftpHost.Text.Trim();
                if (String.IsNullOrWhiteSpace(host) ||
                    !Uri.TryCreate("ftp://" + host + ":" + (int)ftpPort.Value + "/",
                        UriKind.Absolute, out ftpUri) ||
                    ftpUri.Scheme != "ftp" || String.IsNullOrEmpty(ftpUri.Host) ||
                    ftpUri.AbsolutePath != "/" || !String.IsNullOrEmpty(ftpUri.UserInfo))
                { Invalid(imagesPage, "Bitte einen gültigen FTP-Servernamen ohne Pfad eingeben."); return; }
            }
            if (String.IsNullOrWhiteSpace(name.Text))
            { Invalid(sourcePage, "Bitte einen Kameranamen eingeben."); return; }
            Result = new CameraConfig { Id = source.Id, Name = name.Text.Trim(), Enabled = enabled.Checked,
                SourceType = usb ? "USB" : doorbird ? DoorBird.SourceType : kind == SourceMjpeg ? "MJPEG" : "FFmpeg",
                Url = usb ? "" : parsed.AbsoluteUri,
                UsbVideoId = videoDevice == null ? source.UsbVideoId : videoDevice.Id,
                UsbVideoName = videoDevice == null ? source.UsbVideoName : videoDevice.Name.Replace(" (nicht verbunden)", ""),
                UsbAudioId = audioDevice == null ? source.UsbAudioId : audioDevice.Id,
                UsbAudioName = audioDevice == null ? source.UsbAudioName : audioDevice.Name.Replace(" (nicht verbunden)", ""),
                Username = user.Text.Trim(), Password = password.Text,
                AllowCameraCertificate = certificate.Checked, Folder = fullFolder,
                MotionOnly = motion.Checked, DetectionMode = detection.SelectedItem.ToString(),
                SensitivityPercent = (int)sensitivity.Value, AiConfidencePercent = (int)confidence.Value,
                FramesPerSecond = (int)fps.Value, SegmentMinutes = (int)segment.Value,
                ReconnectSeconds = (int)reconnect.Value,
                PrerollSeconds = (int)pre.Value, PostrollSeconds = (int)post.Value,
                SaveMotionImages = saveImages.Checked, MotionImageFolder = fullImageFolder,
                MotionImageCooldownSeconds = (int)imageCooldown.Value,
                FtpEnabled = ftpEnabled.Checked,
                FtpDeleteOldImages = ftpEnabled.Checked && ftpDeleteOld.Checked,
                FtpHost = ftpHost.Text.Trim(),
                FtpPort = (int)ftpPort.Value, FtpUseTls = ftpTls.Checked,
                FtpUsername = ftpUser.Text.Trim(), FtpPassword = ftpPassword.Text,
                FtpRemoteFolder = ftpRemoteFolder.Text.Trim(),
                RetentionDays = (int)retention.Value, EmailOnMotion = mailMotion.Checked,
                EmailOnPerson = mailPerson.Checked, EmailOnVehicle = mailVehicle.Checked,
                EmailOnKnownVehicle = mailKnown.Checked,
                EmailOnUnknownVehicle = mailUnknown.Checked, KnownVehicles = known,
                EmailOnHighActivity = mailHighActivity.Checked,
                HighActivityThresholdPercent = (int)activityThreshold.Value,
                ActivityWindowMinutes = (int)activityWindow.Value,
                EmailOnDoorbell = mailDoorbell.Checked,
                EmailOnLongDwell = mailDwell.Checked,
                DwellWindowHours = (int)dwellHours.Value,
                DwellThresholdPercent = (int)dwellThreshold.Value,
                AutoLearn = autoLearn.Checked,
                IdentifyDelaySeconds = (int)identifyDelay.Value,
                ArrivalDirection = (string)arrivalDirection.SelectedItem ?? ArrivalDirections.Automatic,
                DoorBirdUseRtsp = doorbirdRtsp.Checked,
                DoorBirdRingEvents = doorbirdRing.Checked,
                DoorBirdMotionTrigger = doorbirdMotion.Checked,
                ExcludedAreas = excluded.Select(a => a.Copy()).ToList() };
            DialogResult = DialogResult.OK;
        }

        private void Invalid(TabPage page, string message)
        {
            tabs.SelectedTab = page;
            MessageBox.Show(this, message, "Angabe prüfen", MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && sampleImage != null) sampleImage.Dispose();
            base.Dispose(disposing);
        }
    }
}
