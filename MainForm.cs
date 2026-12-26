using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // Main window: navigation on the left (overview, events, analysis, cameras, settings)
    // and the monitoring of all cameras.
    internal sealed class MainForm : Form
    {
        private sealed class Health
        {
            public bool Online;
            public DateTime SinceUtc;
            public string Reason;
            public bool Mailed;
        }

        private enum TrayState { Stopped, Good, Warning, Critical }
        private const int PageOverview = 0, PageEvents = 1, PageAnalysis = 2, PageCameras = 3, PageSettings = 4;

        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly Dictionary<TrayState, Icon> trayIcons = new Dictionary<TrayState, Icon>();
        private readonly System.Windows.Forms.Timer cleanup = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer minute = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer heartbeat = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer refreshSoon = new System.Windows.Forms.Timer();
        private readonly Dictionary<string, CaptureWorker> workers = new Dictionary<string, CaptureWorker>();
        private readonly HashSet<string> restartAfterStop = new HashSet<string>();
        private readonly Dictionary<string, string> states = new Dictionary<string, string>();
        private readonly Dictionary<string, Health> health = new Dictionary<string, Health>();
        private readonly Dictionary<string, CameraAnalytics> analytics = new Dictionary<string, CameraAnalytics>();
        private readonly Dictionary<string, ActivityImageStore> activityImages = new Dictionary<string, ActivityImageStore>();
        private readonly object imageStoreGate = new object(), analyticsGate = new object(), camerasGate = new object();
        private readonly string dataDirectory;
        private readonly bool recovered;
        private AppConfig config;
        private AiDetector ai;
        private VehicleRecognition vehicles;
        private FaceRecognizer faces;
        private AppearanceEncoder appearance;
        private readonly IdentityStore identities;
        private readonly EventArchive archive;
        private readonly Workspace workspace;
        private EmailNotifier mailer;
        private bool monitoring;
        private bool exitRequested;
        private bool closed;
        private volatile bool previewVisible = true;
        private volatile bool todayDirty = true;
        private int cleaning;
        private EventWaitHandle showSignal;
        private RegisteredWaitHandle showWait;

        private readonly NavItem[] navItems = new NavItem[5];
        private readonly Control[] pages = new Control[5];
        private readonly OverviewPage overview;
        private readonly EventsPage eventsPage;
        private readonly AnalysisPage analysisPage;
        private readonly CamerasPage camerasPage;
        private readonly SettingsPage settingsPage;
        private readonly Button toggle = new Button();
        private readonly Label monitorState = new Label();
        private readonly Panel monitorDot = new Panel();

        public MainForm(bool recovered) : this(null, null, recovered) { }

        internal MainForm(AppConfig suppliedConfig, string dataDirectory = null, bool recovered = false)
        {
            this.dataDirectory = dataDirectory;
            this.recovered = recovered;
            Text = "Kamera-Aufzeichnung";
            Font = Theme.Body;
            BackColor = Theme.Page;
            MinimumSize = new Size(1100, 700);
            ClientSize = new Size(1360, 860);
            StartPosition = FormStartPosition.CenterScreen;
            config = suppliedConfig ?? ConfigStore.Load();
            identities = new IdentityStore(SetStatus, dataDirectory);
            LoadModels();
            mailer = new EmailNotifier(config.Email, SetStatus);
            archive = new EventArchive(() => config, identities, CameraList, AppPaths.ProgramFile("ffmpeg.exe"), SetStatus);
            workspace = new Workspace { Config = () => config, Cameras = CameraList, Identities = identities, Archive = archive,
                Status = SetStatus, View = new ViewSettings(dataDirectory) };
            workspace.ShowEvent = (camera, id) => { Navigate(PageEvents); eventsPage.Select(camera, id); };
            workspace.ShowIdentityEvents = id => { Navigate(PageEvents); eventsPage.ShowIdentity(id); };
            workspace.ShowAnalysis = (tab, camera) => { Navigate(PageAnalysis); analysisPage.ShowTab(tab, camera); };

            Panel host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Page };
            overview = new OverviewPage(workspace);
            eventsPage = new EventsPage(workspace);
            analysisPage = new AnalysisPage(workspace);
            camerasPage = new CamerasPage { Add = AddCamera, Edit = EditCamera, Remove = RemoveCamera, OpenFolder = OpenFolder };
            settingsPage = new SettingsPage(workspace) { Save = () => SaveConfiguration(), EditEmail = EditEmail };
            pages[PageOverview] = overview; pages[PageEvents] = eventsPage; pages[PageAnalysis] = analysisPage;
            pages[PageCameras] = camerasPage; pages[PageSettings] = settingsPage;
            foreach (Control page in pages) { page.Visible = false; host.Controls.Add(page); }
            Controls.Add(host);
            Controls.Add(BuildNavigation());
            overview.CameraOpened += id => { Navigate(PageEvents); eventsPage.Select(id, null); };
            overview.LightOpened += index =>
            {
                LightResult light = LightAt(index);
                if (index == 0) workspace.ShowAnalysis(0, light == null ? null : light.CameraId);
                else if (index == 1) workspace.ShowAnalysis(1, light == null ? null : light.CameraId);
                else if (index == 2) Navigate(PageEvents);
                else Navigate(PageCameras);
            };

            foreach (TrayState state in Enum.GetValues(typeof(TrayState))) trayIcons[state] = MakeTrayIcon(state);
            Icon = trayIcons[TrayState.Stopped];
            tray.Icon = trayIcons[TrayState.Stopped]; tray.Text = "Kamera-Aufzeichnung"; tray.Visible = true;
            tray.DoubleClick += delegate { Restore(); };
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Öffnen", null, delegate { Restore(); });
            menu.Items.Add("Ereignisse", null, delegate { Restore(); Navigate(PageEvents); });
            menu.Items.Add("Überwachung starten", null, delegate { StartMonitoring(); });
            menu.Items.Add("Stoppen", null, delegate { StopMonitoring(); });
            menu.Items.Add("Beenden", null, delegate { RequestExit(); });
            tray.ContextMenuStrip = menu;

            RefreshCameras();
            Navigate(PageOverview);
            UpdateButtons();
            cleanup.Interval = 60 * 60 * 1000; cleanup.Tick += delegate { CleanFiles(); };
            cleanup.Start();
            minute.Interval = 60 * 1000;
            minute.Tick += delegate { RefreshActivityCharts(); CheckOfflineMail(); RefreshToday(); };
            minute.Start();
            refreshSoon.Interval = 3000;
            refreshSoon.Tick += delegate { if (todayDirty) RefreshToday(); };
            refreshSoon.Start();
            heartbeat.Interval = 15000;
            heartbeat.Tick += delegate { Supervisor.Beat(); };
            heartbeat.Start();
            Supervisor.Beat();
            FormClosing += OnFormClosing;
            VisibleChanged += delegate { UpdatePreviewFlag(); };
            Resize += delegate { UpdatePreviewFlag(); };
            HandleCreated += delegate { ListenForShow(); };
            Shown += delegate { OnStarted(); };
        }

        private void OnStarted()
        {
            CleanFiles();
            if (config.StartWithWindows) try { ConfigStore.ApplyStartup(true); }
                catch (Exception ex) { SetStatus("Windows-Start konnte nicht eingerichtet werden: " + ex.Message); }
            if (ConfigStore.LoadWarning != null) SetStatus(ConfigStore.LoadWarning);
            bool background = Environment.GetCommandLineArgs().Any(x => x == "--background");
            if (background) Hide();
            else if (ConfigStore.LoadWarning != null)
                MessageBox.Show(this, ConfigStore.LoadWarning, "Einstellungen", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (recovered)
            {
                string note = Supervisor.TakeRecoveryNote();
                AppLog.Write("Nach einem Absturz automatisch neu gestartet.");
                tray.BalloonTipTitle = "Kamera-Aufzeichnung neu gestartet";
                tray.BalloonTipText = "Das Programm wurde nach einem Absturz automatisch neu gestartet und überwacht wieder.";
                tray.ShowBalloonTip(8000);
                mailer.NotifyRestart(note);
            }
            // The monitoring always starts with the program.
            StartMonitoring();
            RefreshToday();
        }

        // A second start of the program brings this window to the front.
        private void ListenForShow()
        {
            if (showSignal != null) return;
            try
            {
                showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Supervisor.ShowEventName);
                showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, delegate
                {
                    try { if (IsHandleCreated && !IsDisposed) BeginInvoke((MethodInvoker)Restore); }
                    catch (InvalidOperationException) { }
                }, null, -1, false);
            }
            catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
        }

        private void LoadModels()
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                string model = Path.Combine(root, "ssd_mobilenet_v1_12.onnx");
                if (File.Exists(model)) ai = new AiDetector(model);
                vehicles = new VehicleRecognition(Path.Combine(root, "tessdata"));
            }
            catch (Exception ex) { SetStatus("KI-Modell konnte nicht geladen werden: " + ex.Message); }
            faces = FaceRecognizer.TryLoad(root, SetStatus);
            appearance = AppearanceEncoder.TryLoad(root, SetStatus);
        }

        // ---- navigation ------------------------------------------------------

        private Control BuildNavigation()
        {
            Panel nav = new Panel { Dock = DockStyle.Left, Width = 224, BackColor = Theme.Nav };
            Panel brand = new Panel { Dock = DockStyle.Top, Height = 84, BackColor = Theme.Nav };
            Label title = new Label { Text = "Kamera-Aufzeichnung", ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 12.5F),
                AutoSize = true, Location = new Point(20, 22) };
            Label owner = new Label { Text = "© 2026 Thorben Wassmuth", ForeColor = Theme.MutedText, Font = Theme.Small,
                AutoSize = true, Location = new Point(21, 48) };
            brand.Controls.Add(title);
            brand.Controls.Add(owner);
            string[] names = { "Übersicht", "Ereignisse", "Auswertung", "Kameras", "Einstellungen" };
            string[] icons = { Theme.IconHome, Theme.IconHistory, Theme.IconChart, Theme.IconVideo, Theme.IconSettings };
            for (int i = names.Length - 1; i >= 0; i--)
            {
                navItems[i] = new NavItem(names[i], icons[i]);
                int index = i;
                navItems[i].Click += delegate { Navigate(index); };
                nav.Controls.Add(navItems[i]);
            }
            nav.Controls.Add(brand);
            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 104, BackColor = Theme.Nav, Padding = new Padding(16, 10, 16, 16) };
            monitorDot.SetBounds(18, 18, 10, 10);
            monitorDot.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.Clear(Theme.Nav);
                using (Brush b = new SolidBrush(monitorDot.ForeColor)) e.Graphics.FillEllipse(b, 0, 0, 9, 9);
            };
            monitorState.SetBounds(34, 12, 180, 22);
            monitorState.ForeColor = Theme.NavText;
            monitorState.Font = Theme.Small;
            toggle.SetBounds(16, 44, 192, 38);
            toggle.FlatStyle = FlatStyle.Flat;
            toggle.FlatAppearance.BorderSize = 0;
            toggle.Font = Theme.Strong;
            toggle.Cursor = Cursors.Hand;
            toggle.Click += delegate { if (monitoring) StopMonitoring(); else StartMonitoring(); };
            bottom.Controls.Add(monitorDot);
            bottom.Controls.Add(monitorState);
            bottom.Controls.Add(toggle);
            nav.Controls.Add(bottom);
            return nav;
        }

        private void Navigate(int index)
        {
            for (int i = 0; i < pages.Length; i++)
            {
                pages[i].Visible = i == index;
                navItems[i].Selected = i == index;
                navItems[i].Invalidate();
            }
            if (index == PageOverview) RefreshToday();
            UpdatePreviewFlag();
        }

        private void UpdatePreviewFlag()
        {
            previewVisible = Visible && WindowState != FormWindowState.Minimized && overview != null && overview.Visible;
        }

        // ---- cameras ---------------------------------------------------------

        private List<CameraData> CameraList()
        {
            List<CameraConfig> list;
            lock (camerasGate) list = config.Cameras.ToList();
            return list.Select(c => new CameraData { Camera = c, Analytics = AnalyticsFor(c) }).ToList();
        }

        private CameraConfig CameraById(string id)
        {
            lock (camerasGate) return config.Cameras.FirstOrDefault(c => c.Id == id);
        }

        private string StateOf(CameraConfig camera)
        {
            string message;
            return states.TryGetValue(camera.Id, out message) ? message : camera.Enabled ? "Noch kein Livebild" : "Überwachung deaktiviert";
        }

        private void RefreshCameras()
        {
            List<CameraConfig> list;
            lock (camerasGate) list = config.Cameras.ToList();
            overview.SetCameras(list, StateOf, id => AnalyticsFor(id).Activity.Snapshot(DateTime.UtcNow));
            camerasPage.SetCameras(list, StateOf);
            eventsPage.FillCameras();
            analysisPage.FillCameras();
        }

        private CameraAnalytics AnalyticsFor(CameraConfig camera) { return AnalyticsFor(camera.Id); }

        private CameraAnalytics AnalyticsFor(string id)
        {
            lock (analyticsGate)
            {
                CameraAnalytics result;
                if (!analytics.TryGetValue(id, out result))
                {
                    CameraConfig camera = CameraById(id);
                    Action<string> status = camera == null ? (Action<string>)SetStatus : message => SetCameraStatus(camera, message);
                    ActivityLog log = new ActivityLog(id, status, dataDirectory == null ? null : Path.Combine(dataDirectory, "activity"));
                    EventStore events = new EventStore(id, status, dataDirectory);
                    result = new CameraAnalytics(id, log, events, identities, () => CameraById(id), () => mailer, status);
                    CameraAnalytics created = result;
                    result.Finished = (record, pictures) =>
                    {
                        CameraConfig current = CameraById(id);
                        if (current != null) archive.EventFinished(new CameraData { Camera = current, Analytics = created }, record, pictures);
                    };
                    result.Changed += delegate { todayDirty = true; workspace.RaiseDataChanged(); };
                    analytics[id] = result;
                }
                return result;
            }
        }

        private ActivityImageStore ImagesFor(CameraConfig camera)
        {
            lock (imageStoreGate)
            {
                ActivityImageStore images;
                if (!activityImages.TryGetValue(camera.Id, out images))
                {
                    images = new ActivityImageStore(camera.Id, dataDirectory == null ? null : Path.Combine(dataDirectory, "activity-images"));
                    activityImages[camera.Id] = images;
                }
                return images;
            }
        }

        private void RefreshActivityCharts()
        {
            foreach (CameraData c in CameraList()) overview.SetChart(c.Camera.Id, c.Analytics.Activity.Snapshot(DateTime.UtcNow));
        }

        private void RecordActivity(CameraConfig camera, ActivityLog log, byte[] jpeg, DateTime utc)
        {
            try
            {
                bool notify = config.Email.Enabled && camera.EmailOnHighActivity;
                if (notify)
                    try { ImagesFor(camera).Add(jpeg, utc); }
                    catch (Exception ex) { SetStatus("Bewegungsbild für E-Mail konnte nicht gespeichert werden: " + ex.Message); }
                ActivityAlert alert = log.RecordMovement(utc, notify, camera.HighActivityThresholdPercent, camera.ActivityWindowMinutes);
                if (alert != null)
                {
                    List<ActivityImage> attachments = new List<ActivityImage>();
                    try { attachments = ImagesFor(camera).Recent(); }
                    catch (Exception ex) { SetStatus("Bewegungsbilder konnten nicht gelesen werden: " + ex.Message); }
                    mailer.NotifyHighActivity(camera, alert, attachments);
                }
                todayDirty = true;
                if (!IsDisposed && IsHandleCreated)
                    BeginInvoke((MethodInvoker)delegate { overview.SetChart(camera.Id, log.Snapshot(DateTime.UtcNow)); });
            }
            catch (Exception ex) { SetCameraStatus(camera, "Aktivitätsprotokoll: " + ex.Message); }
        }

        private void AddCamera()
        {
            CameraConfig fresh = new CameraConfig();
            using (CameraEditorForm editor = new CameraEditorForm(fresh, ai, appearance))
                if (editor.ShowDialog(this) == DialogResult.OK)
                {
                    lock (camerasGate) config.Cameras.Add(editor.Result);
                    if (!SaveConfiguration()) { lock (camerasGate) config.Cameras.Remove(editor.Result); return; }
                    RefreshCameras();
                    if (monitoring && editor.Result.Enabled) StartCamera(editor.Result);
                }
        }

        private void EditCamera(string id)
        {
            CameraConfig selected = CameraById(id);
            if (selected == null) return;
            using (CameraEditorForm editor = new CameraEditorForm(selected, ai, appearance, overview.Snapshot(id)))
                if (editor.ShowDialog(this) == DialogResult.OK)
                {
                    int index;
                    lock (camerasGate) { index = config.Cameras.IndexOf(selected); config.Cameras[index] = editor.Result; }
                    if (!SaveConfiguration()) { lock (camerasGate) config.Cameras[index] = selected; return; }
                    RefreshCameras();
                    RestartCamera(editor.Result);
                }
        }

        // Only the changed camera is restarted; the others keep recording.
        private void RestartCamera(CameraConfig camera)
        {
            if (!monitoring) return;
            CaptureWorker worker;
            if (workers.TryGetValue(camera.Id, out worker))
            {
                restartAfterStop.Add(camera.Id);
                worker.Stop();
                SetCameraStatus(camera, "Kameraeinstellungen werden übernommen …");
            }
            else if (camera.Enabled) StartCamera(camera);
        }

        private void RemoveCamera(string id)
        {
            CameraConfig selected = CameraById(id);
            if (selected == null) return;
            if (workers.ContainsKey(selected.Id))
            { MessageBox.Show(this, "Bitte die Überwachung vor dem Entfernen stoppen."); return; }
            if (MessageBox.Show(this, "Kamera „" + selected.Name + "“ entfernen? Aufnahmen und Archiv bleiben erhalten; " +
                "Aktivitäten und Ereignisse dieser Kamera werden gelöscht.", "Kamera entfernen", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            int index;
            lock (camerasGate) { index = config.Cameras.IndexOf(selected); config.Cameras.RemoveAt(index); }
            if (!SaveConfiguration()) { lock (camerasGate) config.Cameras.Insert(index, selected); return; }
            try
            {
                CredentialVault.Delete(CredentialVault.Camera(selected.Id));
                CredentialVault.Delete(CredentialVault.Ftp(selected.Id));
                ImagesFor(selected).Clear();
                lock (imageStoreGate) activityImages.Remove(selected.Id);
                CameraAnalytics data = AnalyticsFor(selected);
                data.Events.DeleteAll();
                data.Activity.DeleteAll();
                lock (analyticsGate) analytics.Remove(selected.Id);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Die Kamera wurde entfernt, aber ihre gespeicherten Zugangsdaten oder Daten konnten nicht vollständig gelöscht werden: " + ex.Message);
            }
            RefreshCameras();
        }

        private void EditEmail()
        {
            using (EmailSettingsForm form = new EmailSettingsForm(config.Email))
                if (form.ShowDialog(this) == DialogResult.OK)
                {
                    EmailConfig previous = config.Email;
                    config.Email = form.Result;
                    if (!SaveConfiguration()) { config.Email = previous; return; }
                    mailer = new EmailNotifier(config.Email, SetStatus);
                }
        }

        private bool SaveConfiguration()
        {
            try { lock (camerasGate) ConfigStore.Save(config); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Einstellungen konnten nicht gespeichert werden");
                return false;
            }
            try { ConfigStore.ApplyStartup(config.StartWithWindows); }
            catch (Exception ex) { SetStatus("Windows-Start konnte nicht eingerichtet werden: " + ex.Message); }
            return true;
        }

        // ---- monitoring -------------------------------------------------------

        private void StartMonitoring()
        {
            if (InvokeRequired) { BeginInvoke((MethodInvoker)StartMonitoring); return; }
            if (monitoring) return;
            if (!SaveConfiguration()) return;
            monitoring = true;
            List<CameraConfig> list;
            lock (camerasGate) list = config.Cameras.Where(c => c.Enabled).ToList();
            foreach (CameraConfig camera in list)
                if (!workers.ContainsKey(camera.Id)) StartCamera(camera);
            if (workers.Count == 0)
            {
                monitoring = false;
                SetStatus("Keine aktive, gültig eingerichtete Kamera vorhanden.");
            }
            UpdateButtons();
        }

        private void StartCamera(CameraConfig camera)
        {
            try
            {
                bool usb = camera.SourceType == "USB";
                bool doorbird = camera.SourceType == DoorBird.SourceType;
                Uri doorbirdBase = null;
                Uri parsed = null;
                if (doorbird)
                {
                    doorbirdBase = DoorBird.BaseUri(camera.Url);
                    if (doorbirdBase == null) throw new InvalidDataException("Bitte die Adresse der DoorBird eintragen.");
                    parsed = DoorBird.VideoUri(doorbirdBase, camera.DoorBirdUseRtsp);
                }
                else if (!usb && (!Uri.TryCreate(camera.Url, UriKind.Absolute, out parsed) || parsed.Host.Contains("<")))
                    throw new InvalidDataException("Bitte unter „Kameras“ die Stream-Adresse eintragen.");
                if (usb && String.IsNullOrWhiteSpace(camera.UsbVideoId))
                    throw new InvalidDataException("Bitte eine USB-Kamera auswählen.");
                bool ff = usb || camera.SourceType == "FFmpeg" || (doorbird && camera.DoorBirdUseRtsp);
                if (!ff && parsed.Scheme != "http" && parsed.Scheme != "https")
                    throw new InvalidDataException("MJPEG benötigt eine HTTP- oder HTTPS-Adresse.");
                if (camera.DetectionMode != "Pixelbewegung" && ai == null)
                    throw new FileNotFoundException("Das KI-Modell fehlt im Programmordner.");
                CameraAnalytics data = AnalyticsFor(camera);
                ActivityLog activity = data.Activity;
                RecorderOptions options = new RecorderOptions {
                    Url = parsed, Username = camera.Username, Password = camera.Password,
                    AllowCameraCertificate = camera.AllowCameraCertificate,
                    Folder = camera.Folder, MotionOnly = camera.MotionOnly,
                    SensitivityPercent = camera.SensitivityPercent, FramesPerSecond = camera.FramesPerSecond,
                    SegmentMinutes = camera.SegmentMinutes, PrerollSeconds = camera.PrerollSeconds,
                    ReconnectSeconds = camera.ReconnectSeconds, PostrollSeconds = camera.PostrollSeconds, UseFfmpeg = ff,
                    UseUsb = usb, UsbVideoId = camera.UsbVideoId, UsbAudioId = camera.UsbAudioId,
                    FfmpegPath = AppPaths.ProgramFile("ffmpeg.exe"),
                    DetectionMode = camera.DetectionMode, AiConfidencePercent = camera.AiConfidencePercent,
                    Ai = ai, Vehicles = vehicles, Faces = faces, Appearance = appearance, Identities = identities, Camera = camera,
                    Event = evt => mailer.Notify(camera, evt),
                    Activity = (jpeg, utc) => RecordActivity(camera, activity, jpeg, utc),
                    ActivityHeartbeat = activity.RecordOnline,
                    PreviewWanted = () => previewVisible,
                    TrackStarted = data.TrackStarted, TrackReported = data.TrackReported,
                    MotionEventStarted = data.MotionStarted, MotionEventEnded = data.MotionEnded, Doorbell = data.Doorbell,
                    ClipRecorded = data.Events.AddClip,
                    KeepEventPictures = config.ArchiveEnabled,
                    DoorBirdBase = doorbirdBase, DoorBirdRing = doorbird && camera.DoorBirdRingEvents,
                    DoorBirdMotion = doorbird && camera.DoorBirdMotionTrigger };
                CaptureWorker worker = new CaptureWorker(options,
                    message => SetCameraStatus(camera, message),
                    frame => ShowFrame(camera, frame),
                    path =>
                    {
                        SetCameraStatus(camera, "Gespeichert: " + Path.GetFileName(path));
                        archive.ClipSaved(new CameraData { Camera = camera, Analytics = data }, path);
                    },
                    (online, reason) => OnHealth(camera, online, reason),
                    () => WorkerFinished(camera));
                workers.Add(camera.Id, worker);
                worker.Start();
            }
            catch (Exception ex) { SetCameraStatus(camera, "Start fehlgeschlagen: " + ex.Message); }
            UpdateButtons();
        }

        private void StopMonitoring()
        {
            if (InvokeRequired) { BeginInvoke((MethodInvoker)StopMonitoring); return; }
            monitoring = false;
            restartAfterStop.Clear();
            foreach (CaptureWorker worker in workers.Values.ToArray()) worker.Stop();
            if (workers.Count > 0) SetStatus("Aufnahmen werden beendet …");
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            toggle.Text = monitoring ? "Überwachung stoppen" : "Überwachung starten";
            toggle.BackColor = monitoring ? Theme.NavSelected : Theme.Accent;
            toggle.ForeColor = Color.White;
            UpdateTray();
        }

        private void WorkerFinished(CameraConfig camera)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate {
                workers.Remove(camera.Id);
                health.Remove(camera.Id);
                if (restartAfterStop.Remove(camera.Id) && monitoring)
                {
                    CameraConfig current = CameraById(camera.Id);
                    if (current != null && current.Enabled) StartCamera(current);
                    else if (current != null) UpdateCameraStatus(current.Id, "Überwachung deaktiviert");
                }
                else if (!exitRequested) UpdateCameraStatus(camera.Id, "Überwachung beendet");
                if (workers.Count == 0 && exitRequested) Close();
                UpdateButtons();
            }); } catch (InvalidOperationException) { }
        }

        // ---- connection state, lights, tray icon and failure messages ------------

        private void OnHealth(CameraConfig camera, bool online, string reason)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate {
                if (closed || !workers.ContainsKey(camera.Id)) return;
                Health state;
                bool known = health.TryGetValue(camera.Id, out state);
                if (online)
                {
                    if (known && !state.Online)
                    {
                        AppLog.Write(camera.Name + ": wieder verbunden nach " + Format.Span(DateTime.UtcNow - state.SinceUtc) + ".");
                        if (state.Mailed) mailer.NotifyOnline(camera, DateTime.UtcNow - state.SinceUtc);
                    }
                    health[camera.Id] = new Health { Online = true, SinceUtc = DateTime.UtcNow };
                }
                else if (!known || state.Online)
                {
                    health[camera.Id] = new Health { Online = false, SinceUtc = DateTime.UtcNow, Reason = reason };
                    tray.BalloonTipTitle = "Kameraverbindung unterbrochen";
                    string detail = camera.Name + ": " + reason;
                    tray.BalloonTipText = detail.Substring(0, Math.Min(250, detail.Length));
                    tray.ShowBalloonTip(5000);
                }
                else state.Reason = reason;
                todayDirty = true;
                UpdateTray();
            }); } catch (InvalidOperationException) { }
        }

        private void CheckOfflineMail()
        {
            int minutes = config.Email.OfflineAlertMinutes;
            if (!config.Email.Enabled || minutes <= 0) return;
            foreach (KeyValuePair<string, Health> item in health.ToList())
            {
                Health state = item.Value;
                CameraConfig camera = CameraById(item.Key);
                if (camera == null || state.Online || state.Mailed || DateTime.UtcNow - state.SinceUtc < TimeSpan.FromMinutes(minutes)) continue;
                state.Mailed = true;
                mailer.NotifyOffline(camera, state.SinceUtc.ToLocalTime(), state.Reason);
            }
        }

        private LightResult[] lastLights = new LightResult[0];

        private LightResult LightAt(int index) { return index < lastLights.Length ? lastLights[index] : null; }

        private void RefreshToday()
        {
            todayDirty = false;
            try
            {
                DateTime now = DateTime.UtcNow;
                List<CameraData> cameras = CameraList();
                lastLights = new[] { Insights.Activity(cameras, now), Insights.Dwell(cameras, identities, now),
                    Insights.Night(cameras, identities, now), CamerasLight(cameras, now) };
                overview.SetLights(lastLights);
                if (overview.Visible) overview.RefreshToday();
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                AppLog.Write("Übersicht konnte nicht aktualisiert werden: " + ex);
            }
        }

        private LightResult CamerasLight(List<CameraData> cameras, DateTime now)
        {
            LightResult light = new LightResult { Title = "Kameras" };
            int running = workers.Count;
            int online = workers.Keys.Count(id => { Health h; return health.TryGetValue(id, out h) && h.Online; });
            int offline = workers.Keys.Count(id => { Health h; return health.TryGetValue(id, out h) && !h.Online; });
            if (!monitoring || running == 0) { light.Level = Level.Unknown; light.Value = "gestoppt"; light.Note = "Überwachung ist aus"; }
            else
            {
                // Cameras without a first message yet are still connecting.
                light.Level = offline == 0 && online == running ? Level.Normal : offline == 0 ? Level.Unknown :
                    offline < running ? Level.Elevated : Level.High;
                light.Value = online + " von " + running;
                light.Note = offline > 0 ? offline + " unterbrochen" : online == running ? "alle verbunden" : "verbindet …";
            }
            DateTime todayUtc = ActivityLog.LocalToUtc(DateTime.Now.Date);
            int elapsed = (int)Math.Max(1, (now - todayUtc).TotalMinutes);
            foreach (CameraData c in cameras)
            {
                Health h;
                bool running1 = workers.ContainsKey(c.Camera.Id);
                string state = !running1 ? (c.Camera.Enabled ? "nicht aktiv" : "deaktiviert") :
                    !health.TryGetValue(c.Camera.Id, out h) ? "verbindet …" :
                    h.Online ? "verbunden" : "unterbrochen seit " + h.SinceUtc.ToLocalTime().ToString("HH:mm") + " (" + h.Reason + ")";
                int video = c.Analytics.Activity.OnlineMinutes(todayUtc, now);
                light.Details.Add(c.Camera.Name + ": " + state + " · heute " + Math.Min(100, video * 100 / elapsed) + " % der Zeit mit Bild");
                if (offline > 0 && running1 && health.TryGetValue(c.Camera.Id, out h) && !h.Online) light.CameraId = c.Camera.Id;
            }
            return light;
        }

        private void UpdateTray()
        {
            // Late messages of camera threads may arrive after the tray icon was removed on exit.
            if (closed) return;
            TrayState state;
            string text;
            int running = workers.Count, offline = workers.Keys.Count(id => { Health h; return health.TryGetValue(id, out h) && !h.Online; });
            if (!monitoring || running == 0) { state = TrayState.Stopped; text = "Überwachung gestoppt"; }
            else if (offline == 0) { state = TrayState.Good; text = running == 1 ? "1 Kamera aktiv" : running + " Kameras aktiv"; }
            else if (offline < running) { state = TrayState.Warning; text = offline + " von " + running + " Kameras unterbrochen"; }
            else { state = TrayState.Critical; text = running == 1 ? "Kamera unterbrochen" : "Alle Kameras unterbrochen"; }
            tray.Icon = trayIcons[state];
            Icon = trayIcons[state];
            string tooltip = "Kamera-Aufzeichnung: " + text;
            tray.Text = tooltip.Substring(0, Math.Min(63, tooltip.Length));
            monitorState.Text = text;
            monitorDot.ForeColor = state == TrayState.Good ? Theme.Good : state == TrayState.Warning ? Theme.Warning :
                state == TrayState.Critical ? Theme.Critical : Theme.Neutral;
            monitorDot.Invalidate();
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        // Camera symbol with a status dot (gray stopped, green fine, yellow partly, red all interrupted).
        private static Icon MakeTrayIcon(TrayState state)
        {
            Color dot = state == TrayState.Good ? Theme.Good : state == TrayState.Warning ? Theme.Warning :
                state == TrayState.Critical ? Theme.Critical : Theme.Neutral;
            using (Bitmap bitmap = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bitmap))
                using (Brush body = new SolidBrush(Color.FromArgb(70, 76, 84)))
                using (Brush lens = new SolidBrush(Color.FromArgb(200, 214, 228)))
                using (Brush status = new SolidBrush(dot))
                using (Pen ring = new Pen(Color.White, 2))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    g.FillRectangle(body, 2, 8, 21, 15);
                    g.FillPolygon(body, new[] { new Point(22, 13), new Point(30, 9), new Point(30, 22), new Point(22, 18) });
                    g.FillEllipse(lens, 8, 11, 9, 9);
                    g.FillEllipse(status, 17, 17, 14, 14);
                    g.DrawEllipse(ring, 17, 17, 14, 14);
                }
                IntPtr handle = bitmap.GetHicon();
                try { using (Icon temporary = Icon.FromHandle(handle)) return (Icon)temporary.Clone(); }
                finally { DestroyIcon(handle); }
            }
        }

        // ---- status messages -------------------------------------------------

        private static bool Noisy(string message)
        {
            return message.StartsWith("Aufnahme:", StringComparison.Ordinal) ||
                message.StartsWith("Gespeichert:", StringComparison.Ordinal) ||
                message.StartsWith("Bewegung erkannt", StringComparison.Ordinal) ||
                message.StartsWith("Verbindung zur Kamera wird", StringComparison.Ordinal) ||
                message.StartsWith("USB-Kamera wird geöffnet", StringComparison.Ordinal);
        }

        private void SetCameraStatus(CameraConfig camera, string message)
        {
            if (!Noisy(message)) AppLog.Write(camera.Name + ": " + message);
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate {
                Health state;
                bool offline = health.TryGetValue(camera.Id, out state) && !state.Online;
                // Keep an interruption visible instead of overwriting it with clip messages.
                if (offline && (message.StartsWith("Gespeichert:", StringComparison.Ordinal) ||
                    message.StartsWith("Aufnahme:", StringComparison.Ordinal))) return;
                states[camera.Id] = message;
                UpdateCameraStatus(camera.Id, message);
            }); } catch (InvalidOperationException) { }
        }

        private void UpdateCameraStatus(string id, string message)
        {
            overview.SetStatus(id, message);
            camerasPage.SetStatus(id, message);
        }

        private void SetStatus(string message)
        {
            AppLog.Write(message);
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate {
                if (closed) return;
                if (message.Contains("konnte nicht") || message.Contains("fehlgeschlagen") || message.Contains("beschädigt"))
                {
                    tray.BalloonTipTitle = "Kamera-Aufzeichnung";
                    tray.BalloonTipText = message.Substring(0, Math.Min(250, message.Length));
                    tray.ShowBalloonTip(5000);
                }
            }); }
            catch (InvalidOperationException) { }
        }

        private void ShowFrame(CameraConfig camera, Bitmap frame)
        {
            if (IsDisposed || !IsHandleCreated) { frame.Dispose(); return; }
            try { BeginInvoke((MethodInvoker)delegate {
                if (!Visible || !overview.ShowFrame(camera.Id, frame)) frame.Dispose();
            }); } catch (InvalidOperationException) { frame.Dispose(); }
        }

        // Retention runs in the background so that folders on slow or network drives
        // do not block the window.
        private void CleanFiles()
        {
            if (Interlocked.Exchange(ref cleaning, 1) == 1) return;
            List<CameraData> work = CameraList();
            Task.Run(delegate
            {
                try
                {
                    DateTime now = DateTime.UtcNow;
                    foreach (CameraData item in work)
                    {
                        CameraConfig camera = item.Camera;
                        try
                        {
                            Retention.Clean(camera, now);
                            item.Analytics.Activity.Prune(now);
                            item.Analytics.Events.Prune(now);
                            FtpImageRetention.Schedule(camera, message => SetCameraStatus(camera, message));
                        }
                        catch (Exception ex) { SetCameraStatus(camera, "Alte Clips konnten nicht gelöscht werden: " + ex.Message); }
                    }
                    identities.Prune(now);
                    archive.Prune();
                }
                catch (Exception ex) { SetStatus("Aufräumen fehlgeschlagen: " + ex.Message); }
                finally { Interlocked.Exchange(ref cleaning, 0); }
            });
        }

        private void OpenFolder(string id)
        {
            CameraConfig camera = CameraById(id);
            if (camera == null) return;
            try { Directory.CreateDirectory(camera.Folder); Process.Start("explorer.exe", camera.Folder); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message); }
        }

        private void Restore() { Show(); WindowState = FormWindowState.Normal; Activate(); }
        private void RequestExit() { exitRequested = true; Close(); }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            bool shutdown = e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing;
            if (!shutdown && !exitRequested && e.CloseReason == CloseReason.UserClosing)
            { e.Cancel = true; Hide(); return; }
            if (shutdown && workers.Count > 0)
            {
                // Windows waits only a few seconds: close the clips now and convert them
                // to MP4 at the next start.
                AppLog.Write("Windows wird beendet – Aufnahmen werden schnell abgeschlossen.");
                CaptureWorker[] running = workers.Values.ToArray();
                foreach (CaptureWorker worker in running) worker.Stop(true);
                Stopwatch waited = Stopwatch.StartNew();
                foreach (CaptureWorker worker in running) worker.Join((int)Math.Max(0, 8000 - waited.ElapsedMilliseconds));
            }
            else if (workers.Count > 0)
            { e.Cancel = true; exitRequested = true; StopMonitoring(); return; }
            cleanup.Stop(); minute.Stop(); heartbeat.Stop(); refreshSoon.Stop();
            closed = true;
            tray.Visible = false; tray.Dispose();
            if (showWait != null) showWait.Unregister(null);
            if (showSignal != null) showSignal.Dispose();
            identities.Flush();
            if (!shutdown) archive.WaitForPending(10000);
            if (vehicles != null) vehicles.Dispose();
            if (ai != null) ai.Dispose();
            if (faces != null) faces.Dispose();
            if (appearance != null) appearance.Dispose();
        }
    }
}
