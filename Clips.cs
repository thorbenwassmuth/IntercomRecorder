using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace IntercomRecorder
{
    // The clip that contains an event and where in it the event begins.
    internal sealed class ClipMatch
    {
        public string Path;
        // Time of the first picture of the clip.
        public DateTime StartUtc;
        // The start was estimated from the file name (clip recorded before the clip list existed).
        public bool Estimated;
        // The clip is still being recorded; it can be opened once it is finished.
        public bool InProgress;

        public double Offset(DateTime utc) { return (utc - StartUtc).TotalSeconds; }
    }

    internal static class ClipLocator
    {
        private static readonly Regex Name = new Regex(
            @"^(Kamera_(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})(_\d+)?)\.(mp4|avi|mkv)(\.part)?$", RegexOptions.IgnoreCase);
        private static readonly string[] Preference = { ".mp4", ".mkv", ".avi" };

        private sealed class Candidate
        {
            public string BaseName, Path;
            public bool Recording;
            public DateTime NameUtc;
            public ClipSpan Span;
        }

        // Finds the clip by the time spans noted while recording; for older clips the span is
        // estimated from the file name and the clip length.
        public static ClipMatch Find(CameraConfig camera, EventStore events, DateTime utc, string ffmpeg)
        {
            if (camera == null || String.IsNullOrWhiteSpace(camera.Folder) || !Directory.Exists(camera.Folder)) return null;
            Dictionary<string, ClipSpan> spans = events == null ? new Dictionary<string, ClipSpan>()
                : events.Clips().GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Candidate> clips = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.EnumerateFiles(camera.Folder, "Kamera_*"))
            {
                Match match = Name.Match(System.IO.Path.GetFileName(path));
                DateTime local;
                if (!match.Success || !DateTime.TryParseExact(match.Groups[2].Value, "yyyy-MM-dd_HH-mm-ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out local)) continue;
                string baseName = match.Groups[1].Value;
                Candidate c;
                if (!clips.TryGetValue(baseName, out c))
                    clips[baseName] = c = new Candidate { BaseName = baseName, NameUtc = ActivityLog.LocalToUtc(local) };
                if (match.Groups[5].Success)
                {
                    // ".avi.part" / ".mkv.part" is a clip being recorded, ".mp4.part" a running conversion.
                    if (!match.Groups[4].Value.Equals("mp4", StringComparison.OrdinalIgnoreCase)) c.Recording = true;
                    continue;
                }
                string extension = "." + match.Groups[4].Value.ToLowerInvariant();
                if (c.Path == null || Array.IndexOf(Preference, extension) <
                    Array.IndexOf(Preference, System.IO.Path.GetExtension(c.Path).ToLowerInvariant()))
                    c.Path = path;
            }
            foreach (Candidate c in clips.Values)
            {
                ClipSpan span;
                if (spans.TryGetValue(c.BaseName, out span)) c.Span = span;
            }

            // 1. A finished clip with a noted time span that contains the event.
            Candidate hit = clips.Values.Where(c => c.Path != null && !c.Recording && c.Span != null &&
                utc >= c.Span.StartUtc.AddSeconds(-2) && utc <= c.Span.EndUtc.AddSeconds(2))
                .OrderByDescending(c => c.Span.StartUtc).FirstOrDefault();
            if (hit != null) return new ClipMatch { Path = hit.Path, StartUtc = hit.Span.StartUtc };

            // 2. A clip that is still being recorded and began before the event.
            double longest = Math.Max(1, camera.SegmentMinutes) * 60 + 60;
            if (clips.Values.Any(c => c.Recording && c.NameUtc <= utc.AddSeconds(30) && (utc - c.NameUtc).TotalSeconds <= longest))
                return new ClipMatch { InProgress = true };

            // 3. Older clips without a noted span: start from the name (minus the pre-roll of
            //    AVI recordings), end from the length of the file.
            foreach (Candidate c in clips.Values.Where(c => c.Path != null && !c.Recording && c.Span == null &&
                c.NameUtc <= utc.AddSeconds(5) && (utc - c.NameUtc).TotalSeconds <= longest + 300)
                .OrderByDescending(c => c.NameUtc))
            {
                // Only MJPEG recordings (AVI) contain the pre-roll before the time in the name.
                bool mjpeg = camera.SourceType != "USB" && camera.SourceType != "FFmpeg" &&
                    !(camera.SourceType == DoorBird.SourceType && camera.DoorBirdUseRtsp) &&
                    !String.Equals(System.IO.Path.GetExtension(c.Path), ".mkv", StringComparison.OrdinalIgnoreCase);
                DateTime start = c.NameUtc.AddSeconds(mjpeg && camera.MotionOnly ? -Math.Max(0, camera.PrerollSeconds) : 0);
                double length = ClipCutter.Probe(ffmpeg, c.Path);
                if (length <= 0) length = Math.Max(1, camera.SegmentMinutes) * 60;
                if (utc >= start.AddSeconds(-2) && utc <= start.AddSeconds(length + 2))
                    return new ClipMatch { Path = c.Path, StartUtc = start, Estimated = true };
            }

            // 4. The recording started only shortly after the event was detected.
            Candidate late = clips.Values.Where(c => c.Path != null && !c.Recording)
                .Select(c => new { Clip = c, Start = c.Span != null ? c.Span.StartUtc : c.NameUtc })
                .Where(x => x.Start > utc && (x.Start - utc).TotalSeconds <= 30)
                .OrderBy(x => x.Start).Select(x => x.Clip).FirstOrDefault();
            if (late != null)
                return new ClipMatch { Path = late.Path, StartUtc = late.Span != null ? late.Span.StartUtc : late.NameUtc, Estimated = late.Span == null };
            return null;
        }

        // Short video of one event: from five seconds before until five seconds after it,
        // cut exactly (re-encoded), so it starts with the event and not at the last key frame.
        public static string Excerpt(string ffmpeg, ClipMatch clip, EventRecord r, string folder)
        {
            if (clip == null || clip.Path == null) return null;
            Directory.CreateDirectory(folder);
            foreach (string old in Directory.GetFiles(folder, "*.mp4"))
                try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > TimeSpan.FromDays(2)) File.Delete(old); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            string target = System.IO.Path.Combine(folder, AppPaths.SafeId(r.Id) + ".mp4");
            if (File.Exists(target) && new FileInfo(target).Length > 1024 &&
                File.GetLastWriteTimeUtc(target) > File.GetLastWriteTimeUtc(clip.Path)) return target;
            double from = Math.Max(0, clip.Offset(r.TimeUtc) - 5);
            ClipCutter.Cut(ffmpeg, clip.Path, from, ExcerptSeconds(r), target);
            return File.Exists(target) ? target : null;
        }

        public static double ExcerptSeconds(EventRecord r)
        {
            return Math.Min(180, Math.Max(15, r.DurationSeconds + 10));
        }

        public static void Open(IWin32Window owner, string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(owner, "Datei konnte nicht geöffnet werden: " + ex.Message); }
        }
    }

    internal static class ClipCutter
    {
        // Length of a clip in seconds, 0 when unknown.
        public static double Probe(string ffmpeg, string path)
        {
            if (String.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg) || !File.Exists(path)) return 0;
            try
            {
                string output = Run(ffmpeg, "-hide_banner -nostdin -i " + FfmpegReader.Quote(path), 30000, false);
                Match match = Regex.Match(output, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
                if (!match.Success) return 0;
                return Int32.Parse(match.Groups[1].Value) * 3600 + Int32.Parse(match.Groups[2].Value) * 60 +
                    Double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            catch (IOException) { return 0; }
            catch (System.ComponentModel.Win32Exception) { return 0; }
        }

        // Exact cut: seeking before the input and re-encoding starts the video at the given
        // second; a copied stream would start at the previous key frame, often far earlier.
        public static void Cut(string ffmpeg, string source, double offset, double duration, string target)
        {
            if (String.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg)) throw new FileNotFoundException("FFmpeg fehlt im Programmordner.");
            string temporary = target + ".part";
            try
            {
                Run(ffmpeg, "-hide_banner -nostdin -loglevel error -ss " + offset.ToString("0.###", CultureInfo.InvariantCulture) +
                    " -i " + FfmpegReader.Quote(source) + " -t " + duration.ToString("0.###", CultureInfo.InvariantCulture) +
                    " -map 0:v:0 -map 0:a:0? -vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" -c:v libx264 -preset veryfast -crf 24" +
                    " -pix_fmt yuv420p -threads 2 -c:a aac -b:a 96k -movflags +faststart -f mp4 -y " +
                    FfmpegReader.Quote(temporary), 300000, true);
                if (File.Exists(temporary) && new FileInfo(temporary).Length > 1024)
                {
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(temporary, target);
                }
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
            }
        }

        public static string Run(string ffmpeg, string arguments, int timeout, bool requireSuccess)
        {
            ProcessStartInfo start = new ProcessStartInfo(ffmpeg, arguments) { UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardError = true };
            StringBuilder errors = new StringBuilder();
            using (Process process = new Process { StartInfo = start })
            {
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e) { FfmpegReader.Collect(errors, e.Data); };
                process.Start();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(timeout))
                {
                    try { process.Kill(); }
                    catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
                    throw new IOException("FFmpeg hat zu lange gebraucht.");
                }
                process.WaitForExit();
                string text;
                lock (errors) text = errors.ToString();
                if (requireSuccess && process.ExitCode != 0) throw new IOException("FFmpeg: " + text.Trim());
                return text;
            }
        }
    }
}
