using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace IntercomRecorder
{
    // Remuxes a finished AVI/MKV clip to MP4 and embeds the event frame as
    // attached cover art. This runs after capture on a serial background queue.
    // A ".pending" marker next to the clip keeps the job if the program ends first.
    internal sealed class ClipFinalizer
    {
        public const string MarkerExtension = ".pending";
        private readonly string ffmpegPath;
        private readonly Action<string> report;
        private readonly Action<string> clipSaved;
        private readonly object gate = new object();
        private Task pending = Task.FromResult(0);
        private volatile bool cancelled;
        private volatile Process running;

        public ClipFinalizer(string ffmpegPath, Action<string> report, Action<string> clipSaved)
        {
            this.ffmpegPath = ffmpegPath;
            this.report = report;
            this.clipSaved = clipSaved;
        }

        public void Enqueue(string originalPath, byte[] coverJpeg)
        {
            byte[] picture = coverJpeg == null ? null : (byte[])coverJpeg.Clone();
            try { File.WriteAllBytes(originalPath + MarkerExtension, new byte[0]); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            lock (gate)
                pending = pending.ContinueWith(_ => FinalizeClip(originalPath, picture),
                    TaskScheduler.Default);
        }

        // Fast shutdown: queued clips stay as AVI/MKV with their marker and are
        // converted at the next start.
        public void CancelPending()
        {
            cancelled = true;
            Process active = running;
            if (active != null)
                try { if (!active.HasExited) active.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
        }

        public void WaitForPending()
        {
            Task current;
            lock (gate) current = pending;
            try { current.Wait(); }
            catch (AggregateException ex)
            { report("Titelbild-Verarbeitung fehlgeschlagen: " + ex.GetBaseException().Message); }
        }

        private void FinalizeClip(string originalPath, byte[] picture)
        {
            if (cancelled || !File.Exists(originalPath)) return;
            string marker = originalPath + MarkerExtension;
            FileStream claim = null;
            try
            {
                // An exclusively opened marker shows other workers that this clip is in progress.
                try { claim = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { return; }
                Convert(originalPath, picture);
            }
            finally
            {
                if (claim != null) claim.Dispose();
                if (!cancelled)
                    try { if (File.Exists(marker)) File.Delete(marker); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
            }
        }

        private void Convert(string originalPath, byte[] picture)
        {
            string target = Path.ChangeExtension(originalPath, ".mp4");
            string baseName = Path.Combine(Path.GetDirectoryName(target),
                Path.GetFileNameWithoutExtension(target));
            for (int number = 2; File.Exists(target) || File.Exists(target + ".part"); number++)
                target = baseName + "_" + number + ".mp4";
            string temporary = target + ".part";
            string coverPath = originalPath + "." + Guid.NewGuid().ToString("N") + ".jpg";
            bool finished = false;
            try
            {
                if (!File.Exists(ffmpegPath))
                    throw new FileNotFoundException("FFmpeg fehlt im Programmordner.");
                if (picture != null && picture.Length >= 4) File.WriteAllBytes(coverPath, picture);
                else
                {
                    // Recovered clips have no event frame; the first frame becomes the cover.
                    RunFfmpeg("-hide_banner -nostdin -loglevel error -i " + FfmpegReader.Quote(originalPath) +
                        " -frames:v 1 -q:v 3 -f image2 -y " + FfmpegReader.Quote(coverPath), 120000);
                    if (!File.Exists(coverPath)) throw new InvalidDataException("Ein Ereignisbild fehlt.");
                }
                bool avi = String.Equals(Path.GetExtension(originalPath), ".avi",
                    StringComparison.OrdinalIgnoreCase);
                try
                {
                    // MJPEG inside MP4 is not handled consistently by Windows
                    // video players. AVI recordings get ordinary H.264 video.
                    RunFfmpeg(Arguments(originalPath, coverPath, temporary, avi), 600000);
                }
                catch (IOException)
                {
                    if (avi || cancelled) throw;
                    // Some cameras use a video codec that MP4 cannot contain directly.
                    // Keep the original until an MP4 with a cover is fully written.
                    if (File.Exists(temporary)) File.Delete(temporary);
                    RunFfmpeg(Arguments(originalPath, coverPath, temporary, true), 600000);
                }
                if (!File.Exists(temporary) || new FileInfo(temporary).Length < 1024)
                    throw new IOException("Der MP4-Clip ist unvollständig.");
                File.Move(temporary, target);
                finished = true;
                try { File.Delete(originalPath); }
                catch (Exception ex) { report("Originalclip blieb zusätzlich erhalten: " +
                    Path.GetFileName(originalPath) + " (" + ex.Message + ")"); }
                clipSaved(target);
            }
            catch (Exception ex)
            {
                if (cancelled) return;
                report("Titelbild konnte nicht eingebettet werden: " + ex.Message);
                if (File.Exists(originalPath)) clipSaved(originalPath);
            }
            finally
            {
                try { if (File.Exists(coverPath)) File.Delete(coverPath); }
                catch (IOException) { }
                if (!finished)
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (IOException) { }
            }
        }

        private static string Arguments(string originalPath, string coverPath, string temporary, bool transcode)
        {
            StringBuilder args = new StringBuilder("-hide_banner -nostdin -loglevel error -i ");
            args.Append(FfmpegReader.Quote(originalPath));
            args.Append(" -f image2 -i ").Append(FfmpegReader.Quote(coverPath));
            args.Append(" -map 0:v:0 -map 0:a:0? -map 1:v:0");
            if (transcode)
                args.Append(" -c:v:0 libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -c:a aac -b:a 128k");
            else
                args.Append(" -c copy");
            args.Append(" -c:v:1 mjpeg -disposition:v:1 attached_pic");
            args.Append(" -movflags +faststart -f mp4 -y ").Append(FfmpegReader.Quote(temporary));
            return args.ToString();
        }

        private void RunFfmpeg(string arguments, int timeoutMs)
        {
            ProcessStartInfo start = new ProcessStartInfo(ffmpegPath, arguments);
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            start.RedirectStandardError = true;
            StringBuilder errors = new StringBuilder();
            using (Process process = new Process())
            {
                process.StartInfo = start;
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                { FfmpegReader.Collect(errors, e.Data); };
                process.Start();
                running = process;
                try
                {
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(timeoutMs))
                    {
                        process.Kill();
                        process.WaitForExit();
                        throw new IOException("Die Titelbild-Verarbeitung hat zu lange gedauert.");
                    }
                    process.WaitForExit();
                }
                finally { running = null; }
                if (cancelled) throw new IOException("Abgebrochen.");
                if (process.ExitCode != 0)
                    lock (errors)
                        throw new IOException("FFmpeg konnte keinen MP4-Clip erstellen: " +
                            errors.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim());
            }
        }
    }
}
