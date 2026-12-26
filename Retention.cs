using System;
using System.IO;

namespace IntercomRecorder
{
    internal static class Retention
    {
        public static int Clean(CameraConfig camera, DateTime utcNow)
        {
            if (camera.RetentionDays <= 0) return 0;
            DateTime cutoff = utcNow.AddDays(-camera.RetentionDays);
            int deleted = 0;
            if (Directory.Exists(camera.Folder))
                foreach (string pattern in new string[] { "Kamera_*.mp4", "Kamera_*.avi", "Kamera_*.mkv", "Intercom_*.avi" })
                    deleted += DeleteOlder(camera.Folder, pattern, cutoff);
            if (!String.IsNullOrWhiteSpace(camera.MotionImageFolder) &&
                Directory.Exists(camera.MotionImageFolder))
            {
                Guid parsedId;
                string id = Guid.TryParse(camera.Id, out parsedId)
                    ? parsedId.ToString("N").Substring(0, 8) : "Kamera";
                deleted += DeleteOlder(camera.MotionImageFolder, "Bewegung_" + id + "_*.jpg", cutoff);
            }
            return deleted;
        }

        private static int DeleteOlder(string folder, string pattern, DateTime cutoff)
        {
            int deleted = 0;
            foreach (string path in Directory.GetFiles(folder, pattern, SearchOption.TopDirectoryOnly))
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                    { File.Delete(path); deleted++; }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            return deleted;
        }
    }
}
