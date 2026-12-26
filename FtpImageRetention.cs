using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace IntercomRecorder
{
    internal static class FtpImageRetention
    {
        private static readonly object gate = new object();
        private static readonly HashSet<string> running = new HashSet<string>();

        public static void Schedule(CameraConfig camera, Action<string> report)
        {
            if (!camera.FtpEnabled || !camera.FtpDeleteOldImages || camera.RetentionDays <= 0)
                return;
            string key = camera.Id ?? "Kamera";
            lock (gate) if (!running.Add(key)) return;
            Task.Run(delegate
            {
                try { Clean(camera, report); }
                catch (Exception ex) { report("FTP-Aufbewahrung fehlgeschlagen: " + ex.Message); }
                finally { lock (gate) running.Remove(key); }
            });
        }

        internal static int Clean(CameraConfig camera, Action<string> report)
        {
            if (!camera.FtpEnabled || !camera.FtpDeleteOldImages || camera.RetentionDays <= 0)
                return 0;
            FtpImageStore store = new FtpImageStore(camera);
            string cameraId = FtpImageStore.CameraId(camera);
            DateTime cutoff = DateTime.Now.AddDays(-camera.RetentionDays);
            int deleted = 0, failed = 0;
            foreach (string name in store.ListNames())
            {
                DateTime imageTime;
                if (!FtpImageStore.TryImageTime(name, cameraId, out imageTime) ||
                    imageTime >= cutoff) continue;
                try { store.Delete(name); deleted++; }
                catch (Exception) { failed++; }
            }
            if (deleted > 0 || failed > 0)
                report("FTP-Aufbewahrung: " + deleted + " alte Bilder gelöscht" +
                    (failed > 0 ? ", " + failed + " konnten nicht gelöscht werden." : "."));
            return deleted;
        }
    }
}
