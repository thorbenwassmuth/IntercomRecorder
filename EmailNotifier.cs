using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Threading.Tasks;

namespace IntercomRecorder
{
    internal sealed class EmailNotifier
    {
        private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
        private readonly EmailConfig settings;
        private readonly Action<string> status;
        private readonly Dictionary<string, DateTime> sent = new Dictionary<string, DateTime>();
        private readonly object gate = new object();

        public EmailNotifier(EmailConfig settings, Action<string> status)
        {
            this.settings = settings;
            this.status = status;
        }

        public EmailConfig Settings { get { return settings; } }

        public void Notify(CameraConfig camera, CameraEvent evt)
        {
            if (!settings.Enabled) return;
            bool selected;
            string variant = "";
            if (evt.Kind == EventKinds.Motion) selected = camera.EmailOnMotion;
            else if (evt.Kind == EventKinds.Person) selected = camera.EmailOnPerson;
            else if (evt.Kind == EventKinds.Vehicle && !evt.Identified) selected = camera.EmailOnVehicle;
            else if (evt.Kind == EventKinds.Vehicle)
            {
                // Known or unknown is only reported after the vehicle was checked.
                selected = evt.Known ? camera.EmailOnKnownVehicle : camera.EmailOnUnknownVehicle;
                variant = evt.Known ? "|bekannt" : "|unbekannt";
            }
            else selected = false;
            if (!selected || !Allowed(camera.Id + "|" + evt.Kind + variant)) return;
            string kind = evt.Kind == EventKinds.Vehicle && evt.Identified
                ? (evt.Known ? "Bekanntes Fahrzeug" : "Unbekanntes Fahrzeug") : evt.Kind;
            string body = "Kamera: " + evt.CameraName + "\r\nZeit: " +
                evt.Time.ToString("yyyy-MM-dd HH:mm:ss") + "\r\nEreignis: " + kind +
                (String.IsNullOrEmpty(evt.VehicleName) ? "" : "\r\nFahrzeug: " + evt.VehicleName) +
                (String.IsNullOrEmpty(evt.Plate) ? "" : "\r\nGelesenes Kennzeichen: " + evt.Plate);
            SendMail("Kamera: " + kind + " – " + evt.CameraName, body, evt.CameraName + " – " + kind);
        }

        public void NotifyDoorbell(CameraConfig camera, DateTime local, byte[] jpeg)
        {
            if (!settings.Enabled || !Allowed(camera.Id + "|Klingel", 1)) return;
            List<ActivityImage> images = new List<ActivityImage>();
            if (jpeg != null && jpeg.Length > 0)
                images.Add(new ActivityImage { TimeUtc = local.ToUniversalTime(), Jpeg = jpeg });
            SendMail("Es hat geklingelt – " + camera.Name, "Kamera: " + camera.Name + "\r\nZeit: " +
                local.ToString("yyyy-MM-dd HH:mm:ss") + "\r\nEreignis: Klingel" +
                (images.Count == 0 ? "\r\nKein Bild verfügbar (Videoverbindung unterbrochen)." : ""),
                camera.Name + " – Klingel", images);
        }

        public void NotifyHighActivity(CameraConfig camera, ActivityAlert alert,
            IList<ActivityImage> images)
        {
            if (!settings.Enabled || !camera.EmailOnHighActivity || alert == null) return;
            string body = "Kamera: " + camera.Name + "\r\nZeit: " +
                alert.TimeLocal.ToString("yyyy-MM-dd HH:mm:ss") +
                "\r\nAktuelles Fenster (" + alert.WindowMinutes + " min): " +
                alert.TimeLocal.AddMinutes(-alert.WindowMinutes).ToString("HH:mm") +
                "–" + alert.TimeLocal.ToString("HH:mm") +
                "\r\nBewegungen aktuell: " + alert.CurrentCount +
                "\r\nDurchschnitt im gleichen Zeitfenster (" + alert.ComparisonDays + " " +
                alert.DayGroup + "): " + alert.Baseline.ToString("0.0", German) +
                "\r\nErhöhung: " + alert.IncreasePercent.ToString("0", German) + " %" +
                "\r\nBewegungsbilder im Anhang: " + (images == null ? 0 : images.Count);
            SendMail("Erhöhte Aktivität – " + camera.Name, body,
                camera.Name + " – erhöhte Aktivität", images);
        }

        public void NotifyLongDwell(CameraConfig camera, DwellSummary summary, IList<ActivityImage> images)
        {
            if (!settings.Enabled || !camera.EmailOnLongDwell) return;
            string body = "Kamera: " + camera.Name + "\r\nZeit: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                "\r\nØ Verweildauer von Personen in den letzten " + summary.WindowHours + " Stunden: " +
                Seconds(summary.CurrentAverage) + " (" + summary.CurrentCount + " Aufenthalte)" +
                "\r\nØ Verweildauer davor (bis 28 Tage): " + Seconds(summary.BaselineAverage) +
                " (" + summary.BaselineCount + " Aufenthalte)" +
                "\r\nÜberschreitung: " + summary.DeviationPercent.ToString("0", German) + " % (Schwelle " +
                camera.DwellThresholdPercent + " %)" +
                "\r\nIm Anhang die längsten Aufenthalte im aktuellen Zeitraum.";
            SendMail("Längere Verweildauer – " + camera.Name, body, camera.Name + " – Verweildauer", images);
        }

        public void NotifyOffline(CameraConfig camera, DateTime sinceLocal, string reason)
        {
            if (!settings.Enabled || settings.OfflineAlertMinutes <= 0) return;
            SendMail("Kamera ausgefallen – " + camera.Name, "Kamera: " + camera.Name +
                "\r\nKein Videobild seit: " + sinceLocal.ToString("yyyy-MM-dd HH:mm:ss") +
                (String.IsNullOrEmpty(reason) ? "" : "\r\nGrund: " + reason) +
                "\r\nDie Anwendung versucht weiterhin, die Verbindung wiederherzustellen.",
                camera.Name + " – ausgefallen");
        }

        public void NotifyOnline(CameraConfig camera, TimeSpan outage)
        {
            if (!settings.Enabled || settings.OfflineAlertMinutes <= 0) return;
            SendMail("Kamera wieder verbunden – " + camera.Name, "Kamera: " + camera.Name +
                "\r\nWieder verbunden: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                "\r\nAusfall: " + (outage.TotalHours >= 1 ? ((int)outage.TotalHours) + " h " + outage.Minutes + " min"
                    : Math.Max(1, (int)Math.Round(outage.TotalMinutes)) + " min"),
                camera.Name + " – wieder verbunden");
        }

        // Sent with the failure messages (same switch as the camera failure e-mail).
        public void NotifyRestart(string note)
        {
            if (!settings.Enabled || settings.OfflineAlertMinutes <= 0) return;
            SendMail("Kamera-Aufzeichnung neu gestartet", "Die Kamera-Aufzeichnung wurde nach einem Absturz automatisch neu gestartet " +
                "und überwacht wieder.\r\nZeit: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                (String.IsNullOrEmpty(note) ? "" : "\r\n\r\nGrund laut Wächter:\r\n" + note) +
                "\r\n\r\nEinzelheiten stehen im Protokoll app.log.", "Neustart nach Absturz");
        }

        internal static string Seconds(double value)
        {
            if (value >= 60) return ((int)(value / 60)) + " min " + ((int)Math.Round(value % 60)) + " s";
            return value.ToString("0.0", German) + " s";
        }

        // Pause per camera and event kind; minutes default to the configured pause.
        private bool Allowed(string key, int minimumMinutes = 0)
        {
            lock (gate)
            {
                DateTime last;
                double pause = minimumMinutes > 0 ? Math.Min(minimumMinutes, settings.CooldownMinutes) : settings.CooldownMinutes;
                if (sent.TryGetValue(key, out last) && (DateTime.UtcNow - last).TotalMinutes < pause) return false;
                sent[key] = DateTime.UtcNow;
                return true;
            }
        }

        private void SendMail(string subject, string body, string description,
            IList<ActivityImage> images = null)
        {
            Task.Run(delegate
            {
                try
                {
                    Send(settings, subject, body, images);
                    status("E-Mail gesendet: " + description);
                }
                catch (Exception ex)
                {
                    status("E-Mail konnte nicht gesendet werden: " + ex.Message);
                }
            });
        }

        // Sends synchronously; used by the background sender and by the test button.
        public static void Send(EmailConfig settings, string subject, string body,
            IList<ActivityImage> images = null)
        {
            using (MailMessage mail = new MailMessage(settings.Sender, settings.Recipient))
            using (SmtpClient client = new SmtpClient(
                settings.Provider == "Google" ? "smtp.gmail.com" : settings.Host,
                settings.Provider == "Google" ? 587 : settings.Port))
            {
                mail.Subject = subject;
                mail.SubjectEncoding = Encoding.UTF8;
                mail.BodyEncoding = Encoding.UTF8;
                mail.Body = body;
                if (images != null)
                    for (int index = 0; index < images.Count; index++)
                    {
                        ActivityImage item = images[index];
                        if (item == null || item.Jpeg == null || item.Jpeg.Length == 0) continue;
                        string name = "Bild_" + item.TimeUtc.ToLocalTime()
                            .ToString("yyyy-MM-dd_HH-mm-ss") + "_" +
                            (index + 1).ToString("00") + ".jpg";
                        mail.Attachments.Add(new Attachment(
                            new MemoryStream(item.Jpeg, false), name, "image/jpeg"));
                    }
                client.EnableSsl = settings.Provider == "Google" || settings.UseTls;
                client.Timeout = images != null && images.Count > 0 ? 120000 : 20000;
                if (!String.IsNullOrEmpty(settings.Username))
                    client.Credentials = new NetworkCredential(settings.Username, settings.Password);
                client.Send(mail);
            }
        }
    }
}
