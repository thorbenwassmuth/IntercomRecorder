using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Threading;

namespace IntercomRecorder
{
    internal sealed class CaptureWorker
    {
        // Settings errors (password, certificate) are retried less often.
        private const int SettingsRetrySeconds = 300;
        private const int MaximumRetrySeconds = 300;
        // No new frame for this long counts as a stalled connection.
        internal static int StallSeconds = 20, FirstFrameSeconds = 40;

        private readonly RecorderOptions options;
        private readonly Action<string> report;
        private readonly Action<Bitmap> preview;
        private readonly Action<string> clipSaved;
        private readonly Action<bool, string> health;
        private readonly Action finished;
        private readonly ManualResetEvent stopSignal = new ManualResetEvent(false);
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private Thread thread;
        private volatile IFrameReader reader;
        private volatile CaptureSession activeSession;
        private volatile FramePump activePump;
        private TimeSpan lastDropReport;
        private volatile bool stalled;
        private long lastFrameTicks;
        private long attemptTicks;
        private volatile bool frameSeen;
        private UsbCameraRelay usbRelay;
        private ClipFinalizer finalizer;

        public CaptureWorker(RecorderOptions options, Action<string> report,
            Action<Bitmap> preview, Action<string> clipSaved, Action<bool, string> health, Action finished)
        {
            this.options = options;
            this.report = report;
            this.preview = preview;
            this.clipSaved = clipSaved;
            this.health = health;
            this.finished = finished;
        }

        public void Start()
        {
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "Kamera-Aufnahme";
            thread.Start();
        }

        public void Stop(bool fast = false)
        {
            if (fast)
            {
                options.FastStop = true;
                ClipFinalizer active = finalizer;
                if (active != null) active.CancelPending();
            }
            stopSignal.Set();
            IFrameReader current = reader;
            if (current != null) current.Stop();
        }

        public bool Join(int milliseconds) { return thread == null || thread.Join(milliseconds); }

        private void Watchdog(object state)
        {
            try { CheckStall(); }
            catch (Exception ex) { if (ex is OutOfMemoryException) throw; } // a timer error would end the program
        }

        private void CheckStall()
        {
            FramePump pump = activePump;
            if (pump != null && clock.Elapsed - lastDropReport >= TimeSpan.FromMinutes(1))
            {
                int dropped = Interlocked.Exchange(ref pump.Dropped, 0);
                if (dropped > 0)
                {
                    lastDropReport = clock.Elapsed;
                    report("Rechner ausgelastet: " + dropped + " Bilder wurden nicht ausgewertet.");
                }
            }
            IFrameReader current = reader;
            if (current == null || stopSignal.WaitOne(0)) return;
            long reference = frameSeen ? Interlocked.Read(ref lastFrameTicks) : Interlocked.Read(ref attemptTicks);
            double seconds = (clock.ElapsedTicks - reference) / (double)Stopwatch.Frequency;
            if (seconds < (frameSeen ? StallSeconds : FirstFrameSeconds)) return;
            stalled = true;
            current.Stop();
        }

        private void Run()
        {
            finalizer = new ClipFinalizer(options.FfmpegPath, report, clipSaved);
            MotionImagePublisher images = null;
            DoorBirdMonitor doorbird = null;
            int retrySeconds = options.ReconnectSeconds < 1 || options.ReconnectSeconds > 3600
                ? 5 : options.ReconnectSeconds;
            int failures = 0;
            bool online = false;
            Timer watchdog = new Timer(Watchdog, null, 2000, 2000);
            try
            {
                try { ClipRecovery.Run(options.Folder, finalizer, report); }
                catch (Exception ex) { report("Unfertige Clips konnten nicht geprüft werden: " + ex.Message); }
                images = new MotionImagePublisher(options.Camera, report);
                options.MotionImage = images.Enabled ? (Action<byte[], DateTime>)images.Enqueue : null;
                if (options.DoorBirdBase != null && (options.DoorBirdRing || options.DoorBirdMotion))
                {
                    doorbird = new DoorBirdMonitor(options.DoorBirdBase, options.Username, options.Password,
                        options.AllowCameraCertificate, options.DoorBirdRing, options.DoorBirdMotion,
                        OnDoorBirdEvent, report);
                    doorbird.Start();
                }
                while (!stopSignal.WaitOne(0))
                {
                    report(failures > 0 ? "Verbindung unterbrochen – neuer Verbindungsversuch läuft …" :
                        options.UseUsb ? "USB-Kamera wird geöffnet …" :
                        "Verbindung zur Kamera wird aufgebaut …");
                    string problem = null;
                    bool settingsProblem = false;
                    frameSeen = false;
                    stalled = false;
                    Interlocked.Exchange(ref attemptTicks, clock.ElapsedTicks);
                    try
                    {
                        if (options.UseUsb && (usbRelay == null || usbRelay.HasExited))
                        {
                            if (usbRelay != null) usbRelay.Dispose();
                            usbRelay = new UsbCameraRelay(options, report);
                            usbRelay.Start();
                            options.Url = usbRelay.Url;
                        }
                        using (CaptureSession session = new CaptureSession(options, report, preview, finalizer.Enqueue))
                        {
                            activeSession = session;
                            try
                            {
                                reader = options.UseFfmpeg
                                    ? (IFrameReader)new FfmpegReader(options)
                                    : new MjpegReader(options.Url, options.Username, options.Password,
                                        options.AllowCameraCertificate);
                                using (FramePump pump = new FramePump(session, Math.Max(10, options.FramesPerSecond * 2), options))
                                {
                                    activePump = pump;
                                    reader.ReadFrames(delegate(byte[] frame)
                                    {
                                        Interlocked.Exchange(ref lastFrameTicks, clock.ElapsedTicks);
                                        frameSeen = true;
                                        if (!online)
                                        {
                                            online = true;
                                            failures = 0;
                                            health(true, null);
                                        }
                                        pump.Post(frame, DateTime.UtcNow);
                                    });
                                }
                            }
                            finally { activeSession = null; activePump = null; }
                        }
                        if (!stopSignal.WaitOne(0))
                            problem = stalled ? "Seit " + (frameSeen ? StallSeconds : FirstFrameSeconds) +
                                    " Sekunden keine Videobilder." :
                                options.UseUsb && usbRelay.HasExited ? "USB-Kamera beendet: " + usbRelay.ErrorSummary :
                                "Die Kamera hat die Verbindung beendet.";
                    }
                    catch (WebException ex)
                    {
                        if (stopSignal.WaitOne(0)) break;
                        HttpWebResponse response = ex.Response as HttpWebResponse;
                        if (response != null && response.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            problem = "Anmeldung abgelehnt (HTTP 401). Benutzername und Passwort prüfen.";
                            settingsProblem = true;
                        }
                        else if (ex.Status == WebExceptionStatus.TrustFailure)
                        {
                            problem = "HTTPS-Zertifikat nicht vertrauenswürdig. Falls es das Zertifikat Ihrer Kamera ist, " +
                                "Option für Kamerazertifikat aktivieren.";
                            settingsProblem = true;
                        }
                        else problem = stalled ? "Seit " + StallSeconds + " Sekunden keine Videobilder." :
                            ex.Status == WebExceptionStatus.Timeout ? TimeoutText : ex.Message;
                    }
                    catch (InvalidDataException ex) { problem = ex.Message; settingsProblem = true; }
                    catch (FileNotFoundException ex) { problem = ex.Message; settingsProblem = true; }
                    catch (IOException ex)
                    {
                        if (stopSignal.WaitOne(0)) break;
                        System.Net.Sockets.SocketException socket = ex.InnerException as System.Net.Sockets.SocketException;
                        problem = options.UseUsb && usbRelay != null && usbRelay.HasExited
                            ? "USB-Kamera beendet: " + usbRelay.ErrorSummary
                            : stalled ? "Seit " + StallSeconds + " Sekunden keine Videobilder." :
                            socket != null && socket.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut
                                ? TimeoutText : ex.Message;
                    }
                    catch (Exception ex)
                    {
                        if (ex is OutOfMemoryException) throw;
                        if (stopSignal.WaitOne(0)) break;
                        // Unexpected errors are retried as well; a camera must not stay off silently.
                        problem = "Aufnahmefehler: " + ex.Message;
                    }
                    finally
                    {
                        reader = null;
                    }
                    if (stopSignal.WaitOne(0)) break;
                    failures++;
                    int wait = settingsProblem ? Math.Max(retrySeconds, SettingsRetrySeconds)
                        : failures <= 3 ? retrySeconds
                        : (int)Math.Min(MaximumRetrySeconds, retrySeconds * Math.Pow(2, Math.Min(10, failures - 3)));
                    online = false;
                    report("Verbindung unterbrochen: " + problem + " Neuer Versuch in " + Duration(wait) + ".");
                    health(false, problem);
                    if (stopSignal.WaitOne(wait * 1000)) break;
                }
            }
            catch (Exception ex) { report("Überwachung konnte nicht gestartet werden: " + ex.Message); }
            finally
            {
                watchdog.Dispose();
                if (doorbird != null) doorbird.Stop();
                if (usbRelay != null) usbRelay.Dispose();
                finalizer.WaitForPending();
                if (images != null)
                {
                    if (options.FastStop) images.Abandon();
                    else images.WaitForPending();
                }
                finished();
            }
        }

        private void OnDoorBirdEvent(string kind)
        {
            CaptureSession session = activeSession;
            if (session != null) session.Signal(kind);
            else if (kind == DoorBirdMonitor.DoorbellEvent && options.Doorbell != null)
                options.Doorbell(DateTime.UtcNow, null); // no picture while the video is interrupted
        }

        private const string TimeoutText = "Keine Videobilder mehr (Zeitüberschreitung, Kamera antwortet nicht).";

        // Decouples reading from analysing. The reader never waits for the analysis: when
        // the computer is busy, the oldest waiting frame is skipped instead of the camera
        // connection running full and breaking off.
        private sealed class FramePump : IDisposable
        {
            private readonly CaptureSession session;
            private readonly RecorderOptions options;
            private readonly Queue<KeyValuePair<byte[], DateTime>> queue = new Queue<KeyValuePair<byte[], DateTime>>();
            private readonly int capacity;
            private readonly Thread thread;
            private bool closing;
            private System.Runtime.ExceptionServices.ExceptionDispatchInfo failure;
            public int Dropped;

            public FramePump(CaptureSession session, int capacity, RecorderOptions options)
            {
                this.session = session;
                this.capacity = capacity;
                this.options = options;
                thread = new Thread(Run) { IsBackground = true, Name = "Kamera-Auswertung" };
                thread.Start();
            }

            public void Post(byte[] frame, DateTime utc)
            {
                lock (queue)
                {
                    // An error of the analysis ends this connection attempt as before.
                    if (failure != null) failure.Throw();
                    if (queue.Count >= capacity)
                    {
                        queue.Dequeue();
                        Interlocked.Increment(ref Dropped);
                    }
                    queue.Enqueue(new KeyValuePair<byte[], DateTime>(frame, utc));
                    Monitor.Pulse(queue);
                }
            }

            private void Run()
            {
                while (true)
                {
                    KeyValuePair<byte[], DateTime> item;
                    lock (queue)
                    {
                        while (queue.Count == 0 && !closing) Monitor.Wait(queue);
                        if (queue.Count == 0) return;
                        item = queue.Dequeue();
                    }
                    try { session.OnFrame(item.Key, item.Value); }
                    catch (Exception ex)
                    {
                        lock (queue)
                        {
                            failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                            queue.Clear();
                        }
                        return;
                    }
                }
            }

            public void Dispose()
            {
                lock (queue)
                {
                    closing = true;
                    if (options.FastStop) queue.Clear();
                    Monitor.Pulse(queue);
                }
                thread.Join(30000);
            }
        }

        private static string Duration(int seconds)
        {
            if (seconds % 60 == 0 && seconds >= 120) return (seconds / 60) + " Minuten";
            return seconds + (seconds == 1 ? " Sekunde" : " Sekunden");
        }
    }
}
