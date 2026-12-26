using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace IntercomRecorder
{
    // Records a source stream with its audio track. A second camera connection is
    // opened when motion begins; the preview connection remains active.
    internal sealed class AvClipRecorder
    {
        private readonly string finalPath;
        private readonly string temporaryPath;
        private readonly Process process;
        private readonly RecorderOptions options;
        private readonly StringBuilder errors = new StringBuilder();
        private bool closed;

        public string FinalPath { get { return finalPath; } }
        public long BytesWritten
        {
            get { return File.Exists(temporaryPath) ? new FileInfo(temporaryPath).Length : 0; }
        }
        public bool HasExited { get { return process.HasExited; } }

        public AvClipRecorder(string path, RecorderOptions options)
        {
            finalPath = path;
            temporaryPath = path + ".part";
            this.options = options;
            if (!File.Exists(options.FfmpegPath))
                throw new FileNotFoundException("FFmpeg fehlt. ffmpeg.exe muss im Programmordner liegen.");
            StringBuilder args = new StringBuilder("-hide_banner -nostats -loglevel error ");
            args.Append(FfmpegReader.InputArguments(options));
            args.Append(" -map 0:v:0 -map 0:a:0? -c:v copy -c:a aac -b:a 128k");
            args.Append(" -f matroska -y ").Append(FfmpegReader.Quote(temporaryPath));
            ProcessStartInfo start = new ProcessStartInfo(options.FfmpegPath, args.ToString());
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            start.RedirectStandardInput = true;
            start.RedirectStandardError = true;
            process = new Process();
            process.StartInfo = start;
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
            { FfmpegReader.Collect(errors, e.Data); };
            process.Start();
            process.BeginErrorReadLine();
        }

        // Returns a warning when the clip ended irregularly but its recorded part was kept.
        // Matroska stays readable when cut off, so a recording interrupted by a camera
        // failure is kept instead of deleted.
        public string Close(bool fast)
        {
            if (closed) return null;
            closed = true;
            string warning = null;
            bool hasData = false;
            try
            {
                if (!process.HasExited)
                {
                    try { process.StandardInput.WriteLine("q"); process.StandardInput.Flush(); }
                    catch (IOException) { }
                    if (!process.WaitForExit(fast ? 2500 : 7000))
                        try { process.Kill(); }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { } // process was ending already
                }
                process.WaitForExit();
                long length = File.Exists(temporaryPath) ? new FileInfo(temporaryPath).Length : 0;
                if (length < 1024)
                {
                    string detail;
                    lock (errors) detail = FfmpegReader.Sanitize(errors.ToString(), options);
                    throw new IOException("Die Videoquelle lieferte keinen Clip" +
                        (detail.Length > 0 ? ": " + detail : "."));
                }
                hasData = true;
                if (process.ExitCode != 0)
                    warning = "Die Aufnahme endete unerwartet; der bisher aufgenommene Teil wurde gespeichert.";
                File.Move(temporaryPath, finalPath);
            }
            finally
            {
                process.Dispose();
                // An unfinished file with data is kept; the next start repairs it.
                if (!hasData && !File.Exists(finalPath))
                    try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
                    catch (IOException) { }
            }
            return warning;
        }
    }
}
