using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace IntercomRecorder
{
    internal sealed class MjpegReader : IFrameReader
    {
        private readonly Uri url;
        private readonly string username;
        private readonly string password;
        private readonly bool allowCameraCertificate;
        private HttpWebRequest currentRequest;
        private volatile bool stopped;

        public MjpegReader(Uri url, string username, string password, bool allowCameraCertificate)
        {
            this.url = url;
            this.username = username;
            this.password = password;
            this.allowCameraCertificate = allowCameraCertificate;
        }

        public void Stop()
        {
            stopped = true;
            HttpWebRequest request = currentRequest;
            if (request != null) request.Abort();
        }

        // Set on the camera request only. A process-wide callback would also switch off
        // the certificate check for e-mail (SMTP) and FTPS connections.
        private bool ValidateCertificate(object sender, X509Certificate certificate,
            X509Chain chain, SslPolicyErrors errors)
        {
            return errors == SslPolicyErrors.None || allowCameraCertificate;
        }

        public void ReadFrames(Action<byte[]> onFrame)
        {
            if (stopped) return;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.ServerCertificateValidationCallback = ValidateCertificate;
            currentRequest = request;
            request.Method = "GET";
            request.Timeout = 8000;
            request.ReadWriteTimeout = 10000;
            request.KeepAlive = true;
            request.AllowAutoRedirect = false;
            request.Accept = "multipart/x-mixed-replace, image/jpeg";
            request.UserAgent = "IntercomRecorder/1.0";
            if (!String.IsNullOrEmpty(username))
            {
                string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password));
                request.Headers[HttpRequestHeader.Authorization] = "Basic " + token;
            }

            try
            {
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                {
                    string contentType = response.ContentType ?? "";
                    if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Die Adresse liefert keine Videobilder. Bitte Stream-URL prüfen.");
                    using (System.IO.Stream input = response.GetResponseStream())
                        JpegFrameReader.Read(input, delegate { return stopped; }, onFrame);
                }
            }
            finally
            {
                currentRequest = null;
            }
        }
    }
}
