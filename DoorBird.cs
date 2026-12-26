using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace IntercomRecorder
{
    // DoorBird video door stations over the documented LAN API:
    // video RTSP rtsp://<ip>:554/mpeg/media.amp (with sound) or MJPEG /bha-api/video.cgi,
    // device check /bha-api/info.cgi, doorbell and motion events /bha-api/monitor.cgi.
    // The DoorBird user needs the permissions for live view and for events.
    internal static class DoorBird
    {
        public const string SourceType = "DoorBird";

        // Accepts "192.168.1.20", "doorbird.local:8080", "http://192.168.1.20" or "https://...".
        public static Uri BaseUri(string address)
        {
            string text = (address ?? "").Trim();
            if (text.Length == 0) return null;
            if (!text.Contains("://")) text = "http://" + text;
            Uri parsed;
            if (!Uri.TryCreate(text, UriKind.Absolute, out parsed) ||
                (parsed.Scheme != "http" && parsed.Scheme != "https") ||
                String.IsNullOrEmpty(parsed.Host) || parsed.Host.Contains("<") ||
                !String.IsNullOrEmpty(parsed.UserInfo)) return null;
            return new UriBuilder(parsed.Scheme, parsed.Host, parsed.Port, "/").Uri;
        }

        public static Uri VideoUri(Uri baseUri, bool rtsp)
        {
            if (rtsp) return new UriBuilder("rtsp", baseUri.Host, 554, "/mpeg/media.amp").Uri;
            return new Uri(baseUri, "/bha-api/video.cgi");
        }

        public static Uri MonitorUri(Uri baseUri)
        { return new Uri(baseUri, "/bha-api/monitor.cgi?ring=doorbell,motionsensor"); }

        internal static HttpWebRequest Request(Uri uri, string user, string password, bool allowCertificate)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
            request.AllowAutoRedirect = false;
            request.UserAgent = "IntercomRecorder/1.0";
            request.Proxy = null;
            if (!String.IsNullOrEmpty(user))
                request.Headers[HttpRequestHeader.Authorization] = "Basic " +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + (password ?? "")));
            // Applies to this request only; other connections keep the normal certificate check.
            request.ServerCertificateValidationCallback = delegate(object sender,
                System.Security.Cryptography.X509Certificates.X509Certificate certificate,
                System.Security.Cryptography.X509Certificates.X509Chain chain, SslPolicyErrors errors)
            { return errors == SslPolicyErrors.None || allowCertificate; };
            return request;
        }

        // Short description of the device, e.g. "D2101V, Firmware 000150, Build 15870439".
        public static string QueryInfo(Uri baseUri, string user, string password, bool allowCertificate)
        {
            HttpWebRequest request = Request(new Uri(baseUri, "/bha-api/info.cgi"), user, password, allowCertificate);
            request.Timeout = 8000;
            request.ReadWriteTimeout = 8000;
            string text;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                text = reader.ReadToEnd();
            if (!Regex.IsMatch(text, "\"RETURNCODE\"\\s*:\\s*\"?1"))
                throw new InvalidDataException("Die Adresse antwortet nicht wie eine DoorBird.");
            List<string> parts = new List<string>();
            foreach (string field in new[] { "DEVICE-TYPE", "FIRMWARE", "BUILD_NUMBER" })
            {
                Match match = Regex.Match(text, "\"" + field + "\"\\s*:\\s*\"([^\"]*)\"");
                if (match.Success && match.Groups[1].Value.Length > 0)
                    parts.Add((field == "FIRMWARE" ? "Firmware " : field == "BUILD_NUMBER" ? "Build " : "") +
                        match.Groups[1].Value);
            }
            return parts.Count == 0 ? "DoorBird erreichbar" : String.Join(", ", parts);
        }
    }

    // Keeps the DoorBird event stream open and reports doorbell presses and motion sensor
    // alarms (changes from L to H). Reconnects automatically after interruptions.
    internal sealed class DoorBirdMonitor : IDisposable
    {
        public const string DoorbellEvent = "doorbell";
        public const string MotionEvent = "motionsensor";
        private readonly Uri uri;
        private readonly string user, password;
        private readonly bool allowCertificate, doorbell, motion;
        private readonly Action<string> onEvent;
        private readonly Action<string> report;
        private readonly ManualResetEvent stopSignal = new ManualResetEvent(false);
        private volatile HttpWebRequest current;
        private Thread thread;

        public DoorBirdMonitor(Uri baseUri, string user, string password, bool allowCertificate,
            bool doorbell, bool motion, Action<string> onEvent, Action<string> report)
        {
            uri = DoorBird.MonitorUri(baseUri);
            this.user = user;
            this.password = password;
            this.allowCertificate = allowCertificate;
            this.doorbell = doorbell;
            this.motion = motion;
            this.onEvent = onEvent;
            this.report = report;
        }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "DoorBird-Ereignisse" };
            thread.Start();
        }

        public void Stop()
        {
            stopSignal.Set();
            HttpWebRequest request = current;
            if (request != null) request.Abort();
            if (thread != null && Thread.CurrentThread != thread) thread.Join(3000);
        }

        public void Dispose() { Stop(); }

        private void Run()
        {
            Dictionary<string, char> states = new Dictionary<string, char> {
                { DoorbellEvent, 'L' }, { MotionEvent, 'L' } };
            int failures = 0;
            bool problemReported = false;
            while (!stopSignal.WaitOne(0))
            {
                string problem = null;
                bool connected = false;
                try
                {
                    HttpWebRequest request = DoorBird.Request(uri, user, password, allowCertificate);
                    request.Timeout = 10000;
                    // The stream may stay silent for a long time; reconnect quietly after 5 minutes.
                    request.ReadWriteTimeout = 5 * 60 * 1000;
                    current = request;
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.ASCII))
                    {
                        connected = true;
                        if (problemReported) report("DoorBird-Klingelmeldungen wieder verbunden.");
                        problemReported = false;
                        string line;
                        while (!stopSignal.WaitOne(0) && (line = reader.ReadLine()) != null)
                        {
                            Match match = Regex.Match(line, "(doorbell|motionsensor):(H|L)");
                            if (!match.Success) continue;
                            string name = match.Groups[1].Value;
                            char value = match.Groups[2].Value[0];
                            char previous = states[name];
                            states[name] = value;
                            if (value != 'H' || previous == 'H') continue;
                            if ((name == DoorbellEvent && doorbell) || (name == MotionEvent && motion))
                                try { onEvent(name); }
                                catch (Exception ex) { report("DoorBird-Ereignis konnte nicht verarbeitet werden: " + ex.Message); }
                        }
                    }
                }
                catch (WebException ex)
                {
                    HttpWebResponse response = ex.Response as HttpWebResponse;
                    problem = response != null && response.StatusCode == HttpStatusCode.Unauthorized
                        ? "Anmeldung abgelehnt; der DoorBird-Benutzer braucht die Berechtigung für Ereignisse."
                        : ex.Message;
                }
                catch (Exception ex)
                {
                    // Any other error must not end the program (this is a background thread).
                    if (ex is OutOfMemoryException) throw;
                    problem = ex.Message;
                }
                finally { current = null; }
                if (stopSignal.WaitOne(0)) break;
                // After a working connection (idle timeout, stream ended) reconnect quietly.
                if (connected) failures = 0;
                failures++;
                if (!connected && problem != null && failures >= 2 && !problemReported)
                {
                    problemReported = true;
                    report("DoorBird-Klingelmeldungen unterbrochen: " + problem);
                }
                stopSignal.WaitOne(Math.Min(60, 1 << Math.Min(6, failures)) * 1000);
            }
        }
    }
}
