using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace IntercomRecorder
{
    // Opens a DirectShow device once and shares its MPEG-TS output with the
    // existing preview and clip readers over loopback HTTP.
    internal sealed class UsbCameraRelay : IDisposable
    {
        private sealed class Viewer
        {
            public readonly TcpClient Socket;
            // About 8 MB: several seconds of video, so a briefly busy reader (clip change,
            // busy computer) is not disconnected.
            public readonly BlockingCollection<byte[]> Queue =
                new BlockingCollection<byte[]>(256);
            public Viewer(TcpClient socket) { Socket = socket; }
            public void Close()
            {
                if (!Queue.IsAddingCompleted) Queue.CompleteAdding();
                Socket.Close();
            }
        }

        private readonly RecorderOptions options;
        private readonly string inputOverride;
        private readonly Action<string> report;
        private readonly object viewersGate = new object();
        private readonly List<Viewer> viewers = new List<Viewer>();
        private readonly StringBuilder errors = new StringBuilder();
        private TcpListener listener;
        private Process process;
        private Thread acceptThread;
        private Thread pumpThread;
        private volatile bool stopped;
        private string path;
        public Uri Url { get; private set; }

        // FFmpeg input that replaces the DirectShow device in tests (e.g. a looped video file).
        internal static string TestInput { get; set; }

        public UsbCameraRelay(RecorderOptions options, Action<string> report)
            : this(options, report, TestInput) { }

        internal UsbCameraRelay(RecorderOptions options, Action<string> report,
            string inputOverride)
        { this.options = options; this.report = report; this.inputOverride = inputOverride; }

        public bool HasExited
        {
            get
            {
                Process active = process;
                try { return stopped || active == null || active.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public string ErrorSummary
        {
            get { lock (errors) return errors.Length == 0 ?
                "Kamera oder Mikrofon konnte nicht geöffnet werden." : errors.ToString().Trim(); }
        }

        internal static string DeviceInput(RecorderOptions options)
        {
            if (String.IsNullOrWhiteSpace(options.UsbVideoId))
                throw new ArgumentException("Bitte eine USB-Kamera auswählen.");
            string device = "video=" + options.UsbVideoId;
            if (!String.IsNullOrWhiteSpace(options.UsbAudioId))
                device += ":audio=" + options.UsbAudioId;
            return "-f dshow -i " + FfmpegReader.Quote(device);
        }

        public void Start()
        {
            if (!File.Exists(options.FfmpegPath))
                throw new FileNotFoundException("FFmpeg fehlt im Programmordner.");
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            path = "/" + Guid.NewGuid().ToString("N");
            Url = new Uri("http://127.0.0.1:" + port + path);
            acceptThread = new Thread(AcceptLoop) { IsBackground = true,
                Name = "USB-Kamera-Verteiler" };
            acceptThread.Start();
            try
            {
                string input = inputOverride ?? DeviceInput(options);
                StringBuilder args = new StringBuilder("-hide_banner -nostats -loglevel error -nostdin -thread_queue_size 512 ");
                args.Append(input);
                args.Append(" -map 0:v:0 -map 0:a:0? -c:v libx264 -preset veryfast");
                args.Append(" -tune zerolatency -pix_fmt yuv420p -g 30");
                args.Append(" -c:a aac -b:a 128k -f mpegts");
                args.Append(" -mpegts_flags +resend_headers -pat_period 0.1 pipe:1");
                ProcessStartInfo start = new ProcessStartInfo(options.FfmpegPath, args.ToString());
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.WindowStyle = ProcessWindowStyle.Hidden;
                start.RedirectStandardOutput = true;
                start.RedirectStandardError = true;
                process = new Process { StartInfo = start };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (errors)
                    {
                        errors.AppendLine(e.Data);
                        if (errors.Length > 1200) errors.Remove(0, errors.Length - 1200);
                    }
                };
                process.Start();
                process.BeginErrorReadLine();
                pumpThread = new Thread(Pump) { IsBackground = true,
                    Name = "USB-Kamera-Datenstrom" };
                pumpThread.Start();
            }
            catch { Stop(); throw; }
        }

        // Every thread of this class catches all errors: an unhandled error in a
        // background thread would end the whole program.
        private void AcceptLoop()
        {
            while (!stopped)
                try
                {
                    TcpClient socket = listener.AcceptTcpClient();
                    Thread client = new Thread(() => Serve(socket)) { IsBackground = true,
                        Name = "USB-Kamera-Zuschauer" };
                    client.Start();
                }
                catch (Exception ex)
                {
                    // Stopping the listener interrupts the waiting call (SocketException,
                    // ObjectDisposedException or InvalidOperationException).
                    if (ex is OutOfMemoryException) throw;
                    if (!stopped) report("USB-Kamera-Verteiler: " + ex.Message);
                    break;
                }
        }

        private void Serve(TcpClient socket)
        {
            Viewer viewer = null;
            try
            {
                socket.ReceiveTimeout = 5000;
                socket.SendTimeout = 5000;
                NetworkStream stream = socket.GetStream();
                byte[] request = new byte[8192];
                int count = 0;
                while (count < request.Length)
                {
                    int b = stream.ReadByte();
                    if (b < 0) return;
                    request[count++] = (byte)b;
                    if (count >= 4 && request[count - 4] == 13 && request[count - 3] == 10 &&
                        request[count - 2] == 13 && request[count - 1] == 10) break;
                }
                string first = Encoding.ASCII.GetString(request, 0, count).Split('\n')[0].TrimEnd('\r');
                if (!first.StartsWith("GET " + path + " ", StringComparison.Ordinal)) return;
                byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" +
                    "Content-Type: video/MP2T\r\nCache-Control: no-store\r\n" +
                    "Connection: close\r\n\r\n");
                stream.Write(header, 0, header.Length);
                viewer = new Viewer(socket);
                lock (viewersGate)
                {
                    if (stopped) return;
                    viewers.Add(viewer);
                }
                foreach (byte[] chunk in viewer.Queue.GetConsumingEnumerable())
                    stream.Write(chunk, 0, chunk.Length);
            }
            catch (Exception ex)
            {
                // A reader that disconnects is normal (camera restart, end of a clip).
                if (ex is OutOfMemoryException) throw;
            }
            finally
            {
                try
                {
                    if (viewer != null)
                    {
                        lock (viewersGate) viewers.Remove(viewer);
                        viewer.Close();
                    }
                    else socket.Close();
                }
                catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
            }
        }

        private void Pump()
        {
            try
            {
                byte[] buffer = new byte[32768];
                Stream source = process.StandardOutput.BaseStream;
                int count;
                while (!stopped && (count = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    byte[] chunk = new byte[count];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, count);
                    lock (viewersGate)
                        for (int i = viewers.Count - 1; i >= 0; i--)
                            if (!viewers[i].Queue.TryAdd(chunk))
                            { viewers[i].Close(); viewers.RemoveAt(i); }
                }
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                if (!stopped) report("USB-Kamera-Datenstrom unterbrochen: " + ex.Message);
            }
            finally { Shutdown(); }
        }

        private void Shutdown()
        {
            stopped = true;
            try { if (listener != null) listener.Stop(); }
            catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
            lock (viewersGate)
            {
                foreach (Viewer viewer in viewers)
                    try { viewer.Close(); }
                    catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
                viewers.Clear();
            }
            Process active = process;
            // Killing a process that is just ending fails with "access denied"
            // (Win32Exception); that must not end the program.
            if (active != null)
                try { if (!active.HasExited) active.Kill(); }
                catch (Exception ex) { if (ex is OutOfMemoryException) throw; }
        }

        public void Stop()
        {
            Shutdown();
            bool acceptEnded = acceptThread == null || Thread.CurrentThread == acceptThread || acceptThread.Join(2000);
            bool pumpEnded = pumpThread == null || Thread.CurrentThread == pumpThread || pumpThread.Join(3000);
            Process active = process;
            // A process still used by the pump thread is not disposed under its feet.
            if (active != null && acceptEnded && pumpEnded)
            {
                process = null;
                active.Dispose();
            }
        }

        public void Dispose() { Stop(); }
    }
}
