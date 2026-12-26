using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace IntercomRecorder
{
    // Runs when a camera starts: repairs clips left unfinished by a crash or a forced
    // shutdown and continues MP4 conversions that were still waiting. Files written in
    // the last two minutes are left alone, because another camera may use the folder.
    internal static class ClipRecovery
    {
        private static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(2);

        public static int Run(string folder, ClipFinalizer finalizer, Action<string> report)
        {
            if (String.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
            DateTime now = DateTime.UtcNow;
            int recovered = 0;
            HashSet<string> queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in Directory.GetFiles(folder, "Kamera_*.part"))
            {
                if (!Old(part, now)) continue;
                string original = part.Substring(0, part.Length - 5);
                string extension = Path.GetExtension(original).ToLowerInvariant();
                try
                {
                    if (extension == ".mp4") { File.Delete(part); continue; } // interrupted conversion
                    if (File.Exists(original)) continue;
                    if (extension == ".avi") AviWriter.Repair(part, original);
                    else if (extension == ".mkv")
                    {
                        if (new FileInfo(part).Length < 1024) { File.Delete(part); continue; }
                        File.Move(part, original);
                    }
                    else continue;
                    finalizer.Enqueue(original, null);
                    queued.Add(original);
                    recovered++;
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException) &&
                        !(ex is InvalidDataException)) throw;
                    report("Unfertiger Clip konnte nicht wiederhergestellt werden: " +
                        Path.GetFileName(part) + " (" + ex.Message + ")");
                }
            }
            foreach (string marker in Directory.GetFiles(folder, "Kamera_*" + ClipFinalizer.MarkerExtension))
            {
                if (!Old(marker, now)) continue;
                string original = marker.Substring(0, marker.Length - ClipFinalizer.MarkerExtension.Length);
                try
                {
                    if (!File.Exists(original)) { File.Delete(marker); continue; }
                    if (queued.Contains(original)) continue;
                    finalizer.Enqueue(original, null);
                    recovered++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            Regex cover = new Regex(@"^Kamera_.*\.(avi|mkv)\.[0-9a-f]{32}\.jpg$", RegexOptions.IgnoreCase);
            foreach (string leftover in Directory.GetFiles(folder, "Kamera_*.jpg")
                .Where(path => cover.IsMatch(Path.GetFileName(path))))
                try { if (now - File.GetLastWriteTimeUtc(leftover) > TimeSpan.FromHours(1)) File.Delete(leftover); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            if (recovered > 0)
                report(recovered == 1 ? "Ein unfertiger Clip wurde wiederhergestellt bzw. nachbearbeitet." :
                    recovered + " unfertige Clips wurden wiederhergestellt bzw. nachbearbeitet.");
            return recovered;
        }

        private static bool Old(string path, DateTime now)
        {
            try { return now - File.GetLastWriteTimeUtc(path) >= MinimumAge; }
            catch (IOException) { return false; }
        }
    }
}
