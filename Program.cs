using System;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("Kamera-Aufzeichnung")]
[assembly: AssemblyProduct("Kamera-Aufzeichnung")]
[assembly: AssemblyCopyright("Copyright © 2026 Thorben Wassmuth")]

namespace IntercomRecorder
{
    internal static class Program
    {
        // Exit codes of the actual program: 0 regular end, 3 start failed (the guard retries).
        private const int StartFailed = 3;

        [STAThread]
        private static int Main(string[] args)
        {
            // Without arguments the guard process starts; it starts the program with --supervised.
            if (!args.Contains(Supervisor.SupervisedArgument) && !args.Contains("--ohne-waechter"))
                return Supervisor.Run(args);
            return RunApplication(args);
        }

        private static int RunApplication(string[] args)
        {
            // Unexpected errors are written to app.log. In background mode nobody would see a dialog.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            { AppLog.Write("Unerwarteter Fehler in der Oberfläche: " + e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            { AppLog.Write("Unerwarteter Fehler, Programm wird beendet: " + e.ExceptionObject); };
            TaskScheduler.UnobservedTaskException += delegate(object sender, UnobservedTaskExceptionEventArgs e)
            {
                AppLog.Write("Unbeachteter Hintergrundfehler: " + e.Exception.GetBaseException().Message);
                e.SetObserved();
            };
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool background = args.Contains("--background");
            bool createdNew;
            using (Mutex singleInstance = new Mutex(true,
                @"Local\ThorbenWassmuth.IntercomRecorder", out createdNew))
            {
                if (!createdNew)
                {
                    if (!background) Supervisor.SignalShow();
                    return 0;
                }
                try
                {
                    Application.Run(new MainForm(args.Contains(Supervisor.RecoveredArgument)));
                    return 0;
                }
                catch (Exception ex)
                {
                    AppLog.Write("Start fehlgeschlagen: " + ex);
                    if (!background)
                        MessageBox.Show("Die Anwendung konnte nicht gestartet werden. Die vorhandenen Einstellungen bleiben erhalten.\r\n\r\n" +
                            ex.Message, "Kamera-Aufzeichnung", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return StartFailed;
                }
            }
        }
    }
}
