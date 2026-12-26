using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace IntercomRecorder
{
    internal sealed class UsbDevice
    {
        public string Name;
        public string Id;
        public bool IsVideo;
        public override string ToString() { return Name; }
    }

    internal static class UsbDeviceEnumerator
    {
        public static List<UsbDevice> List(string ffmpegPath)
        {
            if (!File.Exists(ffmpegPath))
                throw new FileNotFoundException("FFmpeg fehlt im Programmordner.");
            ProcessStartInfo start = new ProcessStartInfo(ffmpegPath,
                "-hide_banner -list_devices true -f dshow -i dummy");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            start.RedirectStandardError = true;
            start.StandardErrorEncoding = Encoding.UTF8;
            StringBuilder output = new StringBuilder();
            using (Process process = new Process())
            {
                process.StartInfo = start;
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.Start();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(10000))
                {
                    process.Kill(); process.WaitForExit();
                    throw new IOException("Die USB-Geräteabfrage hat zu lange gedauert.");
                }
                process.WaitForExit();
            }
            string listing = output.ToString();
            List<UsbDevice> devices = Parse(listing);
            if (!devices.Any(d => d.IsVideo) &&
                listing.IndexOf("Could not enumerate video devices", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("FFmpeg kann keine Windows-Kamera auflisten. Bitte prüfen, ob sie in der Windows-App „Kamera“ funktioniert und ob unter Einstellungen > Datenschutz und Sicherheit > Kamera der Zugriff für Desktop-Apps erlaubt ist.");
            return devices;
        }

        internal static List<UsbDevice> Parse(string listing)
        {
            List<UsbDevice> devices = new List<UsbDevice>();
            bool video = false, section = false;
            List<UsbDevice> last = new List<UsbDevice>();
            foreach (string line in listing.Split(new char[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                string text = Regex.Replace(line, @"^\[[^\]]+\]\s*", "").Trim();
                if (text.Contains("DirectShow video devices"))
                { video = true; section = true; last.Clear(); continue; }
                if (text.Contains("DirectShow audio devices"))
                { video = false; section = true; last.Clear(); continue; }
                Match alternative = Regex.Match(text, "^Alternative name \"(.*)\"$");
                if (alternative.Success && last.Count > 0)
                {
                    foreach (UsbDevice device in last) device.Id = alternative.Groups[1].Value;
                    continue;
                }
                Match name = Regex.Match(text, "^\"(.*)\"(?: \\(([^)]*)\\))?$");
                if (!name.Success) continue;
                string types = name.Groups[2].Value.ToLowerInvariant();
                bool addVideo = types.Contains("video");
                bool addAudio = types.Contains("audio");
                if (!addVideo && !addAudio && section)
                { addVideo = video; addAudio = !video; }
                last.Clear();
                if (addVideo)
                {
                    UsbDevice device = new UsbDevice { Name = name.Groups[1].Value,
                        Id = name.Groups[1].Value, IsVideo = true };
                    devices.Add(device); last.Add(device);
                }
                if (addAudio)
                {
                    UsbDevice device = new UsbDevice { Name = name.Groups[1].Value,
                        Id = name.Groups[1].Value, IsVideo = false };
                    devices.Add(device); last.Add(device);
                }
            }
            return devices;
        }
    }
}
