using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace IntercomRecorder
{
    internal sealed class FfmpegReader : IFrameReader
    {
        private readonly RecorderOptions options;
        private readonly StringBuilder errors = new StringBuilder();
        private volatile bool stopped;
        private Process process;

        public FfmpegReader(RecorderOptions options) { this.options = options; }

        public void Stop()
        {
            stopped = true;
            Process active = process;
            if (active != null)
            {
                try { if (!active.HasExited) active.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }

        internal static string Quote(string value)
        {
            // CommandLineToArgvW-style escaping. ProcessStartInfo does not invoke a shell.
            StringBuilder result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"')
                {
                    result.Append('\\', slashes * 2 + 1);
                    result.Append('"');
                    slashes = 0;
                    continue;
                }
                result.Append('\\', slashes);
                slashes = 0;
                result.Append(c);
            }
            result.Append('\\', slashes * 2);
            result.Append('"');
            return result.ToString();
        }

        internal static string InputArguments(RecorderOptions options)
        {
            string input = options.Url.AbsoluteUri;
            if (options.Url.IsFile) input = options.Url.LocalPath;
            StringBuilder args = new StringBuilder();
            if (options.AllowCameraCertificate &&
                (options.Url.Scheme == "https" || options.Url.Scheme == "rtsps"))
                args.Append("-tls_verify 0 ");
            if (!String.IsNullOrEmpty(options.Username))
            {
                UriBuilder address = new UriBuilder(options.Url);
                address.UserName = options.Username;
                address.Password = options.Password ?? "";
                input = address.Uri.AbsoluteUri;
            }
            // Without a timeout FFmpeg waits forever when a camera disappears without
            // closing the connection (power or Wi-Fi loss). Values are microseconds.
            if (options.Url.Scheme == "rtsp" || options.Url.Scheme == "rtsps")
                args.Append("-rtsp_transport tcp -timeout 10000000 ");
            else if (options.Url.Scheme == "http" || options.Url.Scheme == "https")
                args.Append("-rw_timeout 10000000 ");
            args.Append("-i ").Append(Quote(input));
            return args.ToString();
        }

        // FFmpeg messages may contain the stream address with user name and password.
        internal static string Sanitize(string text, RecorderOptions options)
        {
            if (String.IsNullOrEmpty(text)) return "";
            string result = Regex.Replace(text, @"://[^/\s@]+@", "://***@");
            string password = options == null ? null : options.Password;
            if (!String.IsNullOrEmpty(password))
            {
                result = result.Replace(password, "***");
                result = result.Replace(Uri.EscapeDataString(password), "***");
            }
            return result.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        internal static void Collect(StringBuilder target, string line)
        {
            if (line == null) return;
            lock (target)
            {
                target.AppendLine(line);
                if (target.Length > 1200) target.Remove(0, target.Length - 1200);
            }
        }

        public void ReadFrames(Action<byte[]> onFrame)
        {
            if (!File.Exists(options.FfmpegPath))
                throw new FileNotFoundException("FFmpeg fehlt. ffmpeg.exe muss im Programmordner liegen.");

            StringBuilder args = new StringBuilder("-hide_banner -nostats -loglevel error -nostdin ");
            args.Append(InputArguments(options));
            args.Append(" -an -sn -dn -vf fps=").Append(options.FramesPerSecond);
            args.Append(" -c:v mjpeg -q:v 4 -f image2pipe pipe:1");

            ProcessStartInfo start = new ProcessStartInfo(options.FfmpegPath, args.ToString());
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            process = new Process();
            process.StartInfo = start;
            try
            {
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e) { Collect(errors, e.Data); };
                process.Start();
                process.BeginErrorReadLine();
                using (Stream output = process.StandardOutput.BaseStream)
                    JpegFrameReader.Read(output, delegate { return stopped; }, onFrame);
                if (!stopped)
                {
                    process.WaitForExit(3000);
                    if (process.HasExited && process.ExitCode != 0)
                    {
                        string detail;
                        lock (errors) detail = Sanitize(errors.ToString(), options);
                        throw new IOException("FFmpeg konnte den Stream nicht lesen (Code " + process.ExitCode + ")" +
                            (detail.Length > 0 ? ": " + detail : "."));
                    }
                }
            }
            finally
            {
                Stop();
                process.Dispose();
                process = null;
            }
        }
    }
}
