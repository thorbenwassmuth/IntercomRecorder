using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace IntercomRecorder
{
    // Small guard process: starts the actual program and starts it again after a crash or
    // when it stops responding. A regular end (Beenden, Windows shutdown) ends the guard too.
    internal static class Supervisor
    {
        public const string SupervisedArgument = "--supervised";
        public const string RecoveredArgument = "--recovered";
        public const string MutexName = @"Local\ThorbenWassmuth.IntercomRecorder.Supervisor";
        public const string ShowEventName = @"Local\ThorbenWassmuth.IntercomRecorder.Show";
        internal static int[] DelaysSeconds = { 5, 15, 30, 60, 120, 300, 600 };
        private static readonly TimeSpan StableRun = TimeSpan.FromMinutes(30);
        internal static TimeSpan HeartbeatGrace = TimeSpan.FromMinutes(2);
        internal static TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(3);

        public static string HeartbeatPath { get { return Path.Combine(AppPaths.DataRoot, "lebenszeichen.txt"); } }
        public static string RecoveryPath { get { return Path.Combine(AppPaths.DataRoot, "neustart.txt"); } }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
        private const int ShuttingDown = 0x2000;

        public static int Run(string[] args, string program = null)
        {
            bool background = args.Contains("--background");
            bool createdNew;
            using (Mutex single = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (!background) SignalShow();
                    return 0;
                }
                program = program ?? Process.GetCurrentProcess().MainModule.FileName;
                int attempt = 0;
                bool hidden = background;
                while (true)
                {
                    DateTime started = DateTime.UtcNow;
                    ProcessStartInfo start = new ProcessStartInfo(program,
                        SupervisedArgument + (hidden ? " --background" : "") + (attempt > 0 ? " " + RecoveredArgument : ""))
                    { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program) };
                    int code;
                    int processId;
                    string hang = null;
                    try
                    {
                        using (Process child = Process.Start(start))
                        {
                            processId = child.Id;
                            hang = Watch(child, started);
                            child.WaitForExit();
                            code = child.ExitCode;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write("Programm konnte nicht gestartet werden: " + ex.Message);
                        code = -1;
                        processId = 0;
                    }
                    if (code == 0 && hang == null) return 0;
                    if (GetSystemMetrics(ShuttingDown) != 0) return 0;
                    if (DateTime.UtcNow - started >= StableRun) attempt = 0;
                    int delay = DelaysSeconds[Math.Min(attempt, DelaysSeconds.Length - 1)];
                    attempt++;
                    string reason = hang ?? "Code 0x" + code.ToString("X8") + Explain(code);
                    string details = CrashDetails(started, processId);
                    AppLog.Write("Das Programm wurde unerwartet beendet (" + reason + "). Neustart in " + delay +
                        " Sekunden (Versuch " + attempt + ")." + (details.Length > 0 ? " Windows meldet: " + details : ""));
                    try
                    {
                        Directory.CreateDirectory(AppPaths.DataRoot);
                        File.WriteAllText(RecoveryPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n" + reason +
                            (details.Length > 0 ? "\n" + details : ""), Encoding.UTF8);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    Thread.Sleep(delay * 1000);
                    if (GetSystemMetrics(ShuttingDown) != 0) return 0;
                    // After a crash the program runs in the background and starts monitoring.
                    hidden = true;
                }
            }
        }

        // Waits while the program runs. Returns a reason when it stopped responding and was ended.
        private static string Watch(Process child, DateTime started)
        {
            while (!child.WaitForExit(15000))
            {
                if (DateTime.UtcNow - started < HeartbeatGrace) continue;
                DateTime beat;
                try { beat = File.Exists(HeartbeatPath) ? File.GetLastWriteTimeUtc(HeartbeatPath) : started; }
                catch (IOException) { continue; }
                if (beat < started) beat = started;
                if (DateTime.UtcNow - beat < HeartbeatTimeout) continue;
                try { child.Kill(); }
                catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
                return "reagierte seit " + (HeartbeatTimeout.TotalMinutes >= 1 ? (int)HeartbeatTimeout.TotalMinutes + " Minuten"
                    : (int)HeartbeatTimeout.TotalSeconds + " Sekunden") + " nicht mehr";
            }
            return null;
        }

        private static string Explain(int code)
        {
            switch ((uint)code)
            {
                case 0xE0434352: return ", unbehandelter .NET-Fehler";
                case 0xC0000005: return ", Speicherzugriffsfehler";
                case 0xC00000FD: return ", Stapelüberlauf";
                case 0xC0000409: return ", Speicherfehler (Stack-Puffer)";
                case 0xC0000374: return ", beschädigter Speicher (Heap)";
                case 1: return ", beendet (z. B. Task-Manager)";
                default: return "";
            }
        }

        // Crash entries of Windows (Application Error 1000, .NET Runtime 1026) of this process.
        internal static string CrashDetails(DateTime sinceUtc, int processId)
        {
            if (processId == 0) return "";
            try
            {
                string query = "*[System[(EventID=1000 or EventID=1026) and TimeCreated[@SystemTime>='" +
                    sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + "']]]";
                string hexId = "0x" + processId.ToString("x");
                List<string> found = new List<string>();
                using (EventLogReader reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query)))
                {
                    System.Diagnostics.Eventing.Reader.EventRecord record;
                    while ((record = reader.ReadEvent()) != null)
                        using (record)
                        {
                            string text;
                            try { text = record.FormatDescription() ?? ""; }
                            catch (EventLogException) { text = ""; }
                            // Application Error names the process id in the text; .NET Runtime writes the entry from the process itself.
                            bool same = record.ProcessId == processId ||
                                text.IndexOf(hexId + " ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                text.EndsWith(hexId, StringComparison.OrdinalIgnoreCase) ||
                                Regex.IsMatch(text, @"0x0*" + processId.ToString("x") + @"\b", RegexOptions.IgnoreCase);
                            if (!same) continue;
                            text = Regex.Replace(text.Replace("\r", " ").Replace("\n", " "), @"\s{2,}", " ").Trim();
                            found.Add(text.Length > 900 ? text.Substring(0, 900) + " …" : text);
                        }
                }
                string all = String.Join(" | ", found);
                return all.Length > 2000 ? all.Substring(0, 2000) + " …" : all;
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                return "";
            }
        }

        public static void SignalShow()
        {
            try
            {
                EventWaitHandle show;
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out show))
                    using (show) show.Set();
            }
            catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
        }

        // Read once by the restarted program; returns null when there was no crash.
        public static string TakeRecoveryNote()
        {
            try
            {
                if (!File.Exists(RecoveryPath)) return null;
                string text = File.ReadAllText(RecoveryPath, Encoding.UTF8);
                File.Delete(RecoveryPath);
                return text;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public static void Beat()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllText(HeartbeatPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
