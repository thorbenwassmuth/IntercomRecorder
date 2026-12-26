using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IntercomRecorder
{
    // Local pictures are optional. FTP jobs use a separate, durable outbox so
    // a stopped application can resume the remaining attempts on its next run.
    internal sealed class MotionImagePublisher
    {
        private static readonly object logGate = new object();
        private readonly bool saveLocal;
        private readonly string localFolder;
        private readonly bool uploadFtp;
        private readonly string cameraName;
        private readonly string cameraId;
        private readonly string outbox;
        private readonly string logPath;
        private readonly FtpImageStore store;
        private readonly Action<string> report;
        private readonly TimeSpan retryDelay;
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly object gate = new object();
        private Task pending = Task.FromResult(0);
        private Thread ftpThread;
        private volatile bool stopping;
        private volatile FtpWebRequest activeRequest;

        public MotionImagePublisher(CameraConfig camera, Action<string> report)
            : this(camera, report, TimeSpan.FromMinutes(1), AppPaths.DataRoot) { }

        internal MotionImagePublisher(CameraConfig camera, Action<string> report,
            TimeSpan retryDelay, string dataRoot)
        {
            saveLocal = camera.SaveMotionImages;
            localFolder = camera.MotionImageFolder;
            uploadFtp = camera.FtpEnabled;
            cameraName = camera.Name ?? "Kamera";
            cameraId = FtpImageStore.CameraId(camera);
            this.report = report;
            this.retryDelay = retryDelay;
            outbox = Path.Combine(dataRoot, "ftp-outbox", cameraId);
            logPath = Path.Combine(dataRoot, "ftp-upload.log");
            if (uploadFtp)
            {
                store = new FtpImageStore(camera);
                Directory.CreateDirectory(outbox);
                ftpThread = new Thread(UploadLoop) { IsBackground = true,
                    Name = "FTP-Bewegungsbilder" };
                ftpThread.Start();
            }
        }

        public bool Enabled { get { return saveLocal || uploadFtp; } }

        public void Enqueue(byte[] jpeg, DateTime time)
        {
            if (!Enabled) return;
            byte[] picture = (byte[])jpeg.Clone();
            string name = "Bewegung_" + cameraId + "_" +
                time.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture) + "_" +
                Guid.NewGuid().ToString("N").Substring(0, 6) + ".jpg";
            lock (gate)
                pending = pending.ContinueWith(_ => Publish(name, picture), TaskScheduler.Default);
        }

        public void WaitForPending()
        {
            Task current;
            lock (gate) current = pending;
            try { current.Wait(); }
            catch (AggregateException ex)
            { report("Bewegungsbild-Verarbeitung fehlgeschlagen: " + ex.GetBaseException().Message); }
            stopping = true;
            FtpWebRequest request = activeRequest;
            if (request != null) request.Abort();
            wake.Set();
            if (ftpThread != null && !ftpThread.Join(5000))
                report("Offene FTP-Uploads werden beim nächsten Programmstart fortgesetzt.");
        }

        // Fast shutdown: the outbox keeps the open uploads for the next start.
        public void Abandon()
        {
            stopping = true;
            FtpWebRequest request = activeRequest;
            if (request != null) request.Abort();
            wake.Set();
        }

        private void Publish(string name, byte[] picture)
        {
            if (saveLocal)
                try { WritePicture(Path.Combine(localFolder, name), picture); }
                catch (Exception ex)
                { report("Bewegungsbild konnte nicht gespeichert werden: " + ex.Message); }
            if (uploadFtp)
                try
                {
                    WritePicture(Path.Combine(outbox, name), picture);
                    wake.Set();
                }
                catch (Exception ex)
                {
                    report("Bewegungsbild konnte nicht für FTP vorgemerkt werden: " + ex.Message);
                    WriteLog(name, "FTP-Warteschlange konnte nicht geschrieben werden: " + ex.Message);
                }
        }

        private static void WritePicture(string path, byte[] picture)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + ".part";
            try
            {
                using (FileStream file = new FileStream(temporary, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                { file.Write(picture, 0, picture.Length); file.Flush(true); }
                File.Move(temporary, path);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
            }
        }

        private void UploadLoop()
        {
            while (!stopping)
                try
                {
                    DateTime next = DateTime.MaxValue;
                    bool processed = false;
                    foreach (string path in Directory.GetFiles(outbox, "*.jpg"))
                    {
                        if (stopping) break;
                        int failed;
                        DateTime due;
                        ReadState(path, out failed, out due);
                        if (failed == -1 || failed >= 3)
                        {
                            RemoveJob(path);
                            processed = true;
                            break;
                        }
                        if (due <= DateTime.UtcNow)
                        {
                            TryUpload(path, failed);
                            processed = true;
                            break;
                        }
                        if (due < next) next = due;
                    }
                    if (processed) continue;
                    double remaining = next == DateTime.MaxValue ? 60000 :
                        (next - DateTime.UtcNow).TotalMilliseconds;
                    int waitMs = (int)Math.Max(1, Math.Min(60000, remaining));
                    wake.WaitOne(waitMs);
                }
                catch (Exception ex)
                {
                    if (!stopping) report("FTP-Warteschlange konnte nicht bearbeitet werden: " + ex.Message);
                    wake.WaitOne(5000);
                }
        }

        private void TryUpload(string path, int failures)
        {
            string name = Path.GetFileName(path);
            try
            {
                store.Upload(name, File.ReadAllBytes(path), request => activeRequest = request);
            }
            catch (Exception ex)
            {
                if (stopping) return;
                int failed = failures + 1;
                if (failed < 3)
                {
                    WriteState(path, failed, DateTime.UtcNow.Add(retryDelay));
                    report("FTP-Upload fehlgeschlagen (Versuch " + failed + "/3); " +
                        "erneuter Versuch in einer Minute: " + name);
                }
                else
                {
                    if (WriteLog(name, "FTP-Upload nach 3 Versuchen fehlgeschlagen: " + ex.Message))
                    {
                        WriteState(path, 3, DateTime.MaxValue);
                        RemoveJob(path);
                        report("FTP-Upload endgültig fehlgeschlagen; Eintrag in ftp-upload.log: " + name);
                    }
                }
                return;
            }
            try
            {
                WriteState(path, -1, DateTime.MaxValue);
                RemoveJob(path);
                if (failures > 0) report("FTP-Upload nach Wiederholung erfolgreich: " + name);
            }
            catch (Exception ex)
            { report("FTP-Upload erfolgreich, Warteschlange konnte nicht bereinigt werden: " + ex.Message); }
        }

        private static void ReadState(string path, out int failed, out DateTime due)
        {
            failed = 0;
            due = DateTime.MinValue;
            try
            {
                string[] parts = File.ReadAllText(path + ".retry").Split('|');
                long ticks;
                if (parts.Length == 2 && Int32.TryParse(parts[0], out failed) &&
                    Int64.TryParse(parts[1], out ticks) && failed >= -1 && failed <= 3)
                    due = new DateTime(ticks, DateTimeKind.Utc);
                else failed = 0;
            }
            catch (FileNotFoundException) { }
            catch (IOException) { }
            catch (ArgumentOutOfRangeException) { failed = 0; due = DateTime.MinValue; }
        }

        private static void WriteState(string path, int failed, DateTime due)
        {
            File.WriteAllText(path + ".retry", failed.ToString(CultureInfo.InvariantCulture) + "|" +
                due.Ticks.ToString(CultureInfo.InvariantCulture), Encoding.ASCII);
        }

        private static void RemoveJob(string path)
        {
            if (File.Exists(path)) File.Delete(path);
            string state = path + ".retry";
            if (File.Exists(state)) File.Delete(state);
        }

        private bool WriteLog(string name, string message)
        {
            try
            {
                lock (logGate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(logPath));
                    string safeCamera = cameraName.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
                    string safeMessage = message.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
                    File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                        "\t" + safeCamera + "\t" + name + "\t" + safeMessage + Environment.NewLine,
                        Encoding.UTF8);
                }
                return true;
            }
            catch (Exception ex)
            {
                report("FTP-Protokoll konnte nicht geschrieben werden: " + ex.Message);
                return false;
            }
        }
    }
}
