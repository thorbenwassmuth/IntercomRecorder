using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;

namespace IntercomRecorder
{
    internal sealed class FtpImageStore
    {
        private readonly string host;
        private readonly int port;
        private readonly bool tls;
        private readonly string username;
        private readonly string password;
        private readonly string folder;

        public FtpImageStore(CameraConfig camera)
        {
            host = camera.FtpHost;
            port = camera.FtpPort;
            tls = camera.FtpUseTls;
            username = camera.FtpUsername;
            password = camera.FtpPassword;
            folder = (camera.FtpRemoteFolder ?? "").Trim().Trim('/', '\\').Replace('\\', '/');
            foreach (string part in folder.Split('/'))
                if (part == "." || part == "..")
                    throw new ArgumentException("Der FTP-Zielordner enthält einen ungültigen Pfadteil.");
        }

        private FtpWebRequest Request(string name, string method)
        {
            UriBuilder destination = new UriBuilder("ftp", host, port);
            destination.Path = "/" + (folder.Length == 0 ? "" : folder + "/") + (name ?? "");
            FtpWebRequest request = (FtpWebRequest)WebRequest.Create(destination.Uri);
            request.Method = method;
            request.Credentials = new NetworkCredential(username ?? "", password ?? "");
            request.EnableSsl = tls;
            request.UsePassive = true;
            request.UseBinary = true;
            request.KeepAlive = false;
            request.Proxy = null;
            request.Timeout = 15000;
            request.ReadWriteTimeout = 15000;
            return request;
        }

        public void Upload(string name, byte[] picture, Action<FtpWebRequest> active)
        {
            FtpWebRequest request = Request(name, WebRequestMethods.Ftp.UploadFile);
            request.ContentLength = picture.Length;
            if (active != null) active(request);
            try
            {
                using (Stream stream = request.GetRequestStream())
                    stream.Write(picture, 0, picture.Length);
                using (FtpWebResponse response = (FtpWebResponse)request.GetResponse()) { }
            }
            finally { if (active != null) active(null); }
        }

        public List<string> ListNames()
        {
            FtpWebRequest request = Request(null, WebRequestMethods.Ftp.ListDirectory);
            List<string> names = new List<string>();
            using (FtpWebResponse response = (FtpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream()))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string leaf = line.Trim().Replace('\\', '/');
                    int slash = leaf.LastIndexOf('/');
                    if (slash >= 0) leaf = leaf.Substring(slash + 1);
                    if (leaf.Length > 0) names.Add(leaf);
                }
            }
            return names;
        }

        public void Delete(string name)
        {
            FtpWebRequest request = Request(name, WebRequestMethods.Ftp.DeleteFile);
            using (FtpWebResponse response = (FtpWebResponse)request.GetResponse()) { }
        }

        public static string CameraId(CameraConfig camera)
        {
            Guid parsed;
            return Guid.TryParse(camera.Id, out parsed)
                ? parsed.ToString("N").Substring(0, 8) : "Kamera";
        }

        public static bool TryImageTime(string name, string cameraId, out DateTime time)
        {
            time = DateTime.MinValue;
            string prefix = "Bewegung_" + cameraId + "_";
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                name.Length != prefix.Length + 23 + 1 + 6 + 4 ||
                name[prefix.Length + 23] != '_') return false;
            for (int i = prefix.Length + 24; i < prefix.Length + 30; i++)
                if (!Uri.IsHexDigit(name[i])) return false;
            return DateTime.TryParseExact(name.Substring(prefix.Length, 23),
                "yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out time);
        }
    }
}
