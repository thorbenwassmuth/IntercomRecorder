using System;
using System.IO;
using System.Text;

namespace IntercomRecorder
{
    internal static class AppPaths
    {
        internal static string TestRoot { get; set; }

        public static string DataRoot
        {
            get { return TestRoot ?? Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "IntercomRecorder"); }
        }

        public static string ProgramFile(string name)
        { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name); }

        public static string SafeId(string id)
        {
            StringBuilder safe = new StringBuilder();
            foreach (char c in id ?? "")
                if (Char.IsLetterOrDigit(c) || c == '-') safe.Append(c);
            if (safe.Length == 0) throw new ArgumentException("Ungültige Kamera-ID.");
            return safe.ToString();
        }
    }

    // Program-wide log in %LOCALAPPDATA%\IntercomRecorder\app.log with one rotation step.
    internal static class AppLog
    {
        private static readonly object gate = new object();

        public static string PathName { get { return Path.Combine(AppPaths.DataRoot, "app.log"); } }

        public static void Write(string message)
        {
            try
            {
                string path = PathName;
                lock (gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
                    {
                        string old = path + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " +
                        (message ?? "").Replace('\r', ' ').Replace('\n', ' ') + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch (Exception) { }
        }
    }
}
