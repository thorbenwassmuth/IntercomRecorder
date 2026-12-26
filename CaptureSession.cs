using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;

namespace IntercomRecorder
{
    internal sealed class RecorderOptions
    {
        public Uri Url;
        public string Username;
        public string Password;
        public bool AllowCameraCertificate;
        public string Folder;
        public bool MotionOnly;
        public int SensitivityPercent;
        public int FramesPerSecond;
        public int SegmentMinutes;
        public int ReconnectSeconds;
        public int PrerollSeconds;
        public int PostrollSeconds;
        public bool UseFfmpeg;
        public bool UseUsb;
        public string UsbVideoId;
        public string UsbAudioId;
        public string FfmpegPath;
        public string DetectionMode;
        public int AiConfidencePercent;
        public AiDetector Ai;
        public VehicleRecognition Vehicles;
        public FaceRecognizer Faces;
        public AppearanceEncoder Appearance;
        public IdentityStore Identities;
        public CameraConfig Camera;
        public Action<CameraEvent> Event;
        public Action<byte[], DateTime> MotionImage;
        public Action<byte[], DateTime> Activity;
        public Action<DateTime> ActivityHeartbeat;
        public Func<bool> PreviewWanted;
        public Func<TrackStart, string> TrackStarted;
        public Action<TrackReport> TrackReported;
        public Func<DateTime, byte[], string> MotionEventStarted;
        public Action<string, double, EventPictures> MotionEventEnded;
        // Collect pictures over the course of each event for the event archive.
        public bool KeepEventPictures;
        public Action<DateTime, byte[]> Doorbell;
        // Each finished clip: file name without extension, time of the first and the last picture.
        public Action<string, DateTime, DateTime> ClipRecorded;
        public Uri DoorBirdBase;
        public bool DoorBirdRing;
        public bool DoorBirdMotion;
        // Set when Windows shuts down: clips are closed quickly, MP4 conversion waits for the next start.
        public volatile bool FastStop;
    }

    internal sealed class CameraEvent
    {
        public string CameraName;
        public string Kind;
        public string VehicleName;
        public string Plate;
        public DateTime Time;
        // True when known/unknown was checked for this event (vehicles visible long enough).
        public bool Identified;
        public bool Known;
    }

    // All times in this class are UTC. Local time is used only for file names and
    // messages, so a change to or from daylight saving time does not stop the analysis.
    internal sealed class CaptureSession : IDisposable
    {
        private const int SampleWidth = 64, SampleHeight = 36;
        private readonly RecorderOptions options;
        private readonly Queue<byte[]> preroll = new Queue<byte[]>();
        private readonly bool[] ignoredSamples;
        private readonly Action<string> report;
        private readonly Action<Bitmap> preview;
        private readonly Action<string, byte[]> finalizeClip;
        private readonly ObjectTracker tracker;
        private AviWriter writer;
        private AvClipRecorder avWriter;
        private DateTime segmentStarted;
        // First and last picture of the current clip (the pre-roll lies before segmentStarted).
        private DateTime segmentContentStart, segmentLastFrame;
        private DateTime firstFrameTime;
        private DateTime lastFrameTime;
        private DateTime lastImageCheck;
        private DateTime baselineTime;
        private DateTime keepRecordingUntil;
        private DateTime avRetryAfter;
        private byte[] previousSample;
        private byte[] baseline;
        private long lastSlot = -1;
        private int width;
        private int height;
        private bool hasFrame;
        private bool movementActive;
        private DateTime lastAiCheck;
        private List<Detection> previousDetections;
        private byte[] pendingCover;
        private byte[] lastMotionCover;
        private byte[] segmentCover;
        private bool segmentHasMotionCover;
        private DateTime lastMotionImageTime;
        private DateTime lastActivityMovementUtc;
        private DateTime lastActivityHeartbeatUtc;
        private string motionEventId;
        private DateTime motionEventStart;
        private DateTime lastPixelMovement;
        private bool aiErrorReported;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> signals =
            new System.Collections.Concurrent.ConcurrentQueue<string>();

        // Called from the DoorBird event thread; handled with the next video frame.
        public void Signal(string kind) { signals.Enqueue(kind); }

        public CaptureSession(RecorderOptions options, Action<string> report,
            Action<Bitmap> preview, Action<string, byte[]> finalizeClip)
        {
            this.options = options;
            ignoredSamples = ZoneFilter.MakeSampleMask(
                options.Camera == null ? null : options.Camera.ExcludedAreas, SampleWidth, SampleHeight);
            this.report = report;
            this.preview = preview;
            this.finalizeClip = finalizeClip;
            if (options.Ai != null && options.DetectionMode != "Pixelbewegung")
                tracker = new ObjectTracker(options, report);
        }

        public void OnFrame(byte[] jpeg, DateTime utcNow)
        {
            // Time never runs backwards inside a session, even after a clock correction.
            if (utcNow < lastFrameTime) utcNow = lastFrameTime;
            lastFrameTime = utcNow;
            DateTime now = utcNow;
            if (!hasFrame)
            {
                hasFrame = true;
                firstFrameTime = now;
                report("Verbunden – Videobilder empfangen.");
            }

            if ((now - lastImageCheck).TotalMilliseconds >= 170 || width == 0)
            {
                lastImageCheck = now;
                CheckImage(jpeg, now);
            }
            string signal;
            while (signals.TryDequeue(out signal)) HandleSignal(signal, jpeg, now);

            long slot = (long)Math.Floor((now - firstFrameTime).TotalSeconds * options.FramesPerSecond);
            if (slot < 0) slot = 0;
            if (lastSlot < 0)
            {
                StoreSample(jpeg, now);
                previousSample = jpeg;
                lastSlot = slot;
                return;
            }
            if (slot <= lastSlot) return;

            if (slot - lastSlot > options.FramesPerSecond * 2)
            {
                CloseSegment();
                preroll.Clear();
                StoreSample(jpeg, now);
            }
            else
            {
                for (long s = lastSlot + 1; s < slot; s++)
                    StoreSample(previousSample, now);
                StoreSample(jpeg, now);
            }
            previousSample = jpeg;
            lastSlot = slot;
        }

        // Doorbell press or motion sensor of a DoorBird: record like a detected movement.
        private void HandleSignal(string signal, byte[] jpeg, DateTime now)
        {
            bool doorbell = signal == DoorBirdMonitor.DoorbellEvent;
            DateTime until = now.AddSeconds(doorbell ? Math.Max(30, options.PostrollSeconds) : options.PostrollSeconds);
            if (until > keepRecordingUntil) keepRecordingUntil = until;
            if (writer == null && avWriter == null && pendingCover == null) pendingCover = jpeg;
            // The motion sensor starts a recording like a movement, so it needs an event too;
            // a doorbell press is an event of its own.
            using (Bitmap image = ImageTools.Load(jpeg)) PhaseTrigger(EventKinds.Motion, now, image, null);
            if (doorbell) phaseCovered = true;
            if (doorbell)
            {
                report("Es hat geklingelt – Aufnahme läuft.");
                if (options.Doorbell != null) options.Doorbell(now, jpeg);
            }
            else report("Bewegungsmelder der DoorBird – Aufnahme läuft.");
        }

        private bool Wanted(string kind)
        {
            if (options.DetectionMode == "Personen") return kind == EventKinds.Person;
            if (options.DetectionMode == "Fahrzeuge") return kind == EventKinds.Vehicle;
            return kind == EventKinds.Person || kind == EventKinds.Vehicle;
        }

        private void CheckImage(byte[] jpeg, DateTime now)
        {
            try
            {
                using (MemoryStream bytes = new MemoryStream(jpeg, false))
                using (Bitmap image = new Bitmap(bytes))
                {
                    if (options.ActivityHeartbeat != null &&
                        (now - lastActivityHeartbeatUtc).TotalSeconds >= 30)
                    {
                        lastActivityHeartbeatUtc = now;
                        options.ActivityHeartbeat(now);
                    }
                    if (width == 0)
                    {
                        width = image.Width;
                        height = image.Height;
                    }
                    if (image.Width != width || image.Height != height)
                    {
                        CloseSegment();
                        preroll.Clear();
                        width = image.Width;
                        height = image.Height;
                        baseline = null;
                    }

                    // The preview is only prepared while the window shows it, and only at tile size.
                    if (options.PreviewWanted == null || options.PreviewWanted())
                        preview(ImageTools.ScaledCopy(image, 960));

                    byte[] gray = Downscale(image);
                    bool pixelMoving = false;
                    if (baseline != null)
                    {
                        int changed = 0;
                        int inspected = 0;
                        for (int i = 0; i < gray.Length; i++)
                            if (!ignoredSamples[i])
                            {
                                inspected++;
                                if (Math.Abs(gray[i] - baseline[i]) >= 28) changed++;
                            }
                        pixelMoving = inspected > 0 &&
                            changed * 100 >= inspected * options.SensitivityPercent;
                    }
                    bool moving = movementActive;
                    if (tracker == null)
                    {
                        moving = pixelMoving;
                        if (moving && !movementActive)
                            RaiseEvent(EventKinds.Motion, "", "", now);
                        TrackMotionEvent(moving, jpeg, image, now);
                    }
                    else if ((now - lastAiCheck).TotalMilliseconds >= 850)
                    {
                        lastAiCheck = now;
                        moving = AnalyseObjects(image, gray, now);
                    }
                    if (moving)
                    {
                        if (!movementActive && options.Activity != null &&
                            (now - lastActivityMovementUtc).TotalSeconds >= 3)
                            options.Activity(jpeg, now);
                        lastActivityMovementUtc = now;
                        keepRecordingUntil = now.AddSeconds(options.PostrollSeconds);
                        if (!movementActive)
                        {
                            report(options.MotionOnly ? "Bewegung erkannt – Aufnahme läuft." :
                                "Bewegung erkannt.");
                            if (!options.MotionOnly && (writer != null || avWriter != null) &&
                                !segmentHasMotionCover)
                            {
                                segmentCover = jpeg;
                                segmentHasMotionCover = true;
                            }
                            if (options.MotionImage != null &&
                                (now < lastMotionImageTime ||
                                 (now - lastMotionImageTime).TotalSeconds >=
                                    options.Camera.MotionImageCooldownSeconds))
                            {
                                options.MotionImage(jpeg, now.ToLocalTime());
                                lastMotionImageTime = now;
                            }
                        }
                        lastMotionCover = jpeg;
                        if (writer == null && avWriter == null && pendingCover == null)
                            pendingCover = lastMotionCover;
                    }
                    movementActive = moving;
                    if (baseline == null || (now - baselineTime).TotalMilliseconds >= 900)
                    {
                        baseline = gray;
                        baselineTime = now;
                    }
                    PhaseCheck(now, image, false);
                }
            }
            catch (ArgumentException)
            {
                // Ignore a damaged JPEG frame; the next frame may still be usable.
            }
            catch (ExternalException)
            {
                // GDI+ reports some damaged frames only while drawing them.
            }
        }

        private bool AnalyseObjects(Bitmap image, byte[] gray, DateTime now)
        {
            float requiredScore = Math.Max(0.2f, options.AiConfidencePercent / 100f);
            List<Detection> current;
            try
            {
                // Keep lower-scoring detections for tracking so a briefly lost,
                // stationary object is not mistaken for a newly arrived one.
                current = options.Ai.Detect(image, Math.Max(0.2f, requiredScore - 0.20f));
            }
            catch (OnnxRuntimeException ex)
            {
                if (!aiErrorReported) report("KI-Erkennung fehlgeschlagen: " + ex.Message);
                aiErrorReported = true;
                return false;
            }
            List<Detection> relevant = new List<Detection>();
            List<Detection> triggering = new List<Detection>();
            List<Detection> vehicles = current.Where(d => d.Kind == EventKinds.Vehicle).ToList();
            foreach (Detection detected in current)
            {
                if (!Wanted(detected.Kind)) continue;
                // The model often reports parts of a car (or its driver) as a person;
                // a "person" lying almost completely inside a vehicle is ignored.
                if (detected.Kind == EventKinds.Person && vehicles.Any(v => v.Score >= detected.Score * 0.8f &&
                    ImageTools.Containment(detected.Box, v.Box) >= 0.7f)) continue;
                if (ZoneFilter.CoversDetection(options.Camera.ExcludedAreas,
                    detected.Box, image.Width, image.Height)) continue;
                relevant.Add(detected);
                if (detected.Score < Math.Max(0.2f, options.AiConfidencePercent / 100f)) continue;
                // A parked vehicle does not start recordings by small shifts of its box.
                if (tracker.IsParked(detected.Kind, detected.Box)) continue;
                if (!ObjectMoved(detected, previousDetections, image.Width, image.Height)) continue;
                if (!HasLocalMotion(gray, baseline, detected.Box,
                    image.Width, image.Height, ignoredSamples)) continue;
                triggering.Add(detected);
            }
            previousDetections = current;
            if (triggering.Count > 0)
            {
                Detection first = triggering.OrderByDescending(d => d.Score).First();
                PhaseTrigger(first.Kind, now, image, first.Box);
            }
            // Each newly followed person or vehicle is one event; while it stays in the
            // picture it does not raise further events.
            List<StartedObject> started = tracker.Update(image, relevant, triggering, now);
            foreach (StartedObject s in started)
                RaiseEvent(s.Kind, "", "", now);
            if (phaseActive && (started.Count > 0 || tracker.FollowedTrigger)) phaseCovered = true;
            return triggering.Count > 0;
        }

        // ---- recording phases -------------------------------------------------------
        // Every recording started by the AI or the DoorBird motion sensor appears as an event.
        // When no person or vehicle could be followed for it (seen only once, e.g. passing very
        // quickly or hardly visible), an event is created when the recording phase ends.

        private bool phaseActive, phaseCovered;
        private DateTime phaseStart, phaseLast;
        private string phaseKind;
        private byte[] phaseThumbnail;
        private EventPictures phasePictures;

        private void PhaseTrigger(string kind, DateTime now, Bitmap image, RectangleF? box)
        {
            phaseLast = now;
            if (phaseActive) return;
            phaseActive = true;
            phaseCovered = false;
            phaseStart = now;
            phaseKind = kind;
            phaseThumbnail = null;
            phasePictures = options.KeepEventPictures ? new EventPictures() : null;
            if (image == null) return;
            Color marker = kind == EventKinds.Person ? Color.FromArgb(255, 196, 0) :
                kind == EventKinds.Vehicle ? Color.FromArgb(0, 200, 255) : Color.Empty;
            try
            {
                phaseThumbnail = ImageTools.Thumbnail(image, box, marker, 480);
                if (phasePictures != null)
                {
                    phasePictures.Detection = ImageTools.Thumbnail(image, box, marker, 1280);
                    if (box.HasValue) phasePictures.Crop = ImageTools.CropJpeg(image, box.Value, 0.12f, 400);
                    phasePictures.Add(now, phaseThumbnail);
                }
            }
            catch (ExternalException) { }
            catch (ArgumentException) { }
        }

        // Called with every checked picture; ends the phase once the recording is over.
        private void PhaseCheck(DateTime now, Bitmap image, bool stopping)
        {
            if (!phaseActive) return;
            if (!stopping)
            {
                if (image != null && phasePictures != null && phasePictures.Due(now))
                    try { phasePictures.Add(now, ImageTools.Thumbnail(image, null, Color.Empty, 480)); }
                    catch (ExternalException) { }
                // A first sighting may still be confirmed by the next checks.
                if (now <= keepRecordingUntil || (now - phaseLast).TotalSeconds < 3) return;
            }
            phaseActive = false;
            if (phaseCovered) return;
            double seconds = Math.Round((phaseLast - phaseStart).TotalSeconds + 0.85, 1);
            if (phaseKind == EventKinds.Motion)
            {
                if (options.MotionEventStarted == null) return;
                string id = options.MotionEventStarted(phaseStart, phaseThumbnail);
                if (!String.IsNullOrEmpty(id) && options.MotionEventEnded != null)
                    options.MotionEventEnded(id, seconds, phasePictures);
                return;
            }
            if (options.TrackStarted == null) return;
            string eventId = options.TrackStarted(new TrackStart { Kind = phaseKind, Utc = phaseStart, Thumbnail = phaseThumbnail });
            if (eventId != null && options.TrackReported != null)
                options.TrackReported(new TrackReport { EventId = eventId, Kind = phaseKind, FirstUtc = phaseStart,
                    LastUtc = phaseLast, DurationSeconds = seconds, Final = true, Pictures = phasePictures });
        }

        // Without AI, a motion event lasts until three seconds without pixel movement.
        private void TrackMotionEvent(bool moving, byte[] jpeg, Bitmap image, DateTime now)
        {
            if (moving)
            {
                lastPixelMovement = now;
                if (motionEventId == null && options.MotionEventStarted != null)
                {
                    motionEventStart = now;
                    byte[] thumbnail = null;
                    motionPictures = options.KeepEventPictures ? new EventPictures() : null;
                    try
                    {
                        thumbnail = ImageTools.Thumbnail(image, null, Color.Empty, 480);
                        if (motionPictures != null)
                            motionPictures.Detection = ImageTools.Thumbnail(image, null, Color.Empty, 1280);
                    }
                    catch (ExternalException) { }
                    motionEventId = options.MotionEventStarted(now, thumbnail) ?? "";
                }
            }
            else if (motionEventId != null && (now - lastPixelMovement).TotalSeconds >= 3)
                EndMotionEvent();
            // A motion event covers a recording started meanwhile by the DoorBird motion sensor.
            if (motionEventId != null && phaseActive) phaseCovered = true;
            if (motionEventId != null && motionPictures != null && motionPictures.Due(now))
                try { motionPictures.Add(now, ImageTools.Thumbnail(image, null, Color.Empty, 480)); }
                catch (ExternalException) { }
        }

        private EventPictures motionPictures;

        private void EndMotionEvent()
        {
            if (motionEventId == null) return;
            string id = motionEventId;
            EventPictures pictures = motionPictures;
            motionEventId = null;
            motionPictures = null;
            if (id.Length > 0 && options.MotionEventEnded != null)
                options.MotionEventEnded(id, Math.Round((lastPixelMovement - motionEventStart).TotalSeconds + 0.2, 1), pictures);
        }

        private static bool ObjectMoved(Detection current, List<Detection> previous,
            int width, int height)
        {
            if (previous == null) return false;
            float x = current.Box.X + current.Box.Width / 2;
            float y = current.Box.Y + current.Box.Height / 2;
            float nearest = Single.MaxValue;
            foreach (Detection old in previous)
            {
                if (old.Kind != current.Kind) continue;
                float dx = x - (old.Box.X + old.Box.Width / 2);
                float dy = y - (old.Box.Y + old.Box.Height / 2);
                float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                if (distance < nearest) nearest = distance;
            }
            if (nearest == Single.MaxValue) return true;
            return nearest >= Math.Max(8, Math.Min(width, height) * 0.025f);
        }

        private static bool HasLocalMotion(byte[] current, byte[] previous,
            RectangleF box, int width, int height, bool[] ignored)
        {
            if (previous == null) return false;
            int x1 = Math.Max(0, Math.Min(SampleWidth - 1, (int)(box.Left * SampleWidth / width)));
            int x2 = Math.Max(0, Math.Min(SampleWidth - 1, (int)(box.Right * SampleWidth / width)));
            int y1 = Math.Max(0, Math.Min(SampleHeight - 1, (int)(box.Top * SampleHeight / height)));
            int y2 = Math.Max(0, Math.Min(SampleHeight - 1, (int)(box.Bottom * SampleHeight / height)));
            if (x2 < x1 || y2 < y1) return false;
            int changed = 0;
            int area = 0;
            for (int y = y1; y <= y2; y++)
                for (int x = x1; x <= x2; x++)
                {
                    int index = y * SampleWidth + x;
                    if (ignored[index]) continue;
                    area++;
                    if (Math.Abs(current[index] - previous[index]) >= 28) changed++;
                }
            return area > 0 && changed >= Math.Max(2, (int)Math.Ceiling(area * 0.04));
        }

        private void RaiseEvent(string kind, string vehicleName, string plate, DateTime utc)
        {
            if (options.Event != null)
                options.Event(new CameraEvent { CameraName = options.Camera.Name,
                    Kind = kind, VehicleName = vehicleName, Plate = plate, Time = utc.ToLocalTime() });
        }

        private static byte[] Downscale(Bitmap source)
        {
            using (Bitmap small = new Bitmap(SampleWidth, SampleHeight, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.Low;
                    g.DrawImage(source, 0, 0, SampleWidth, SampleHeight);
                }
                byte[] pixels = ImageTools.CopyPixels(small, new Rectangle(0, 0, SampleWidth, SampleHeight));
                byte[] gray = new byte[SampleWidth * SampleHeight];
                for (int y = 0; y < SampleHeight; y++)
                    for (int x = 0; x < SampleWidth; x++)
                    {
                        int p = (y * SampleWidth + x) * 3;
                        gray[y * SampleWidth + x] = (byte)((77 * pixels[p + 2] + 150 * pixels[p + 1] + 29 * pixels[p]) >> 8);
                    }
                return gray;
            }
        }

        private void StoreSample(byte[] jpeg, DateTime now)
        {
            bool wanted = !options.MotionOnly || now <= keepRecordingUntil;
            if (!wanted && (writer != null || avWriter != null)) CloseSegment();
            if (!wanted)
            {
                pendingCover = null;
                lastMotionCover = null;
            }
            bool written = false;
            if (wanted && width > 0)
            {
                if (avWriter != null && avWriter.HasExited)
                {
                    // Keep what was recorded so far and reconnect the recording shortly.
                    report("Die Aufnahmeverbindung wurde unterbrochen; der bisherige Clip wird gesichert.");
                    CloseSegment();
                    avRetryAfter = now.AddSeconds(5);
                }
                long bytes = writer != null ? writer.BytesWritten : avWriter != null ? avWriter.BytesWritten : 0;
                if ((writer != null || avWriter != null) &&
                    ((now - segmentStarted).TotalMinutes >= options.SegmentMinutes || bytes > 1750000000L))
                    CloseSegment();
                if (writer == null && avWriter == null && now >= avRetryAfter) StartSegment(now, jpeg);
                if (writer != null) { writer.AddFrame(jpeg); written = true; }
                if (writer != null || avWriter != null) segmentLastFrame = now;
            }

            // The pre-roll holds only frames that are not yet in a clip, so a new clip
            // never repeats the end of the previous one.
            if (options.MotionOnly && !options.UseFfmpeg && !written)
            {
                preroll.Enqueue(jpeg);
                while (preroll.Count > options.FramesPerSecond * options.PrerollSeconds)
                    preroll.Dequeue();
            }
        }

        private void StartSegment(DateTime now, byte[] currentFrame)
        {
            Directory.CreateDirectory(options.Folder);
            string stamp = now.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss");
            string extension = options.UseFfmpeg ? ".mkv" : ".avi";
            string path = Path.Combine(options.Folder, "Kamera_" + stamp + extension);
            for (int n = 2; File.Exists(path) || File.Exists(path + ".part") ||
                File.Exists(Path.ChangeExtension(path, ".mp4")) ||
                File.Exists(Path.ChangeExtension(path, ".mp4") + ".part"); n++)
                path = Path.Combine(options.Folder, "Kamera_" + stamp + "_" + n + extension);
            if (options.UseFfmpeg)
            {
                try { avWriter = new AvClipRecorder(path, options); }
                catch (Exception ex)
                {
                    if (ex is OutOfMemoryException) throw;
                    report("Aufnahme konnte nicht gestartet werden: " + ex.Message + " Neuer Versuch in 30 Sekunden.");
                    avRetryAfter = now.AddSeconds(30);
                    return;
                }
            }
            segmentContentStart = now;
            if (!options.UseFfmpeg)
            {
                writer = new AviWriter(path, width, height, options.FramesPerSecond);
                // Every stored frame stands for 1/fps seconds, so the pre-roll begins that much earlier.
                segmentContentStart = now.AddSeconds(-preroll.Count / (double)Math.Max(1, options.FramesPerSecond));
                foreach (byte[] frame in preroll) writer.AddFrame(frame);
                preroll.Clear();
            }
            segmentCover = options.MotionOnly
                ? pendingCover ?? lastMotionCover ?? currentFrame : currentFrame;
            segmentHasMotionCover = options.MotionOnly;
            pendingCover = null;
            segmentStarted = now;
            report("Aufnahme: " + Path.GetFileName(path));
        }

        public void CloseSegment()
        {
            if (writer != null)
            {
                AviWriter finished = writer;
                writer = null;
                string path = finished.FinalPath;
                try { finished.Close(); }
                catch (Exception ex)
                {
                    if (ex is OutOfMemoryException) throw;
                    report("Clip konnte nicht abgeschlossen werden: " + ex.Message);
                }
                NoteClip(path);
                if (File.Exists(path)) finalizeClip(path, segmentCover);
            }
            if (avWriter != null)
            {
                // FFmpeg needs up to several seconds to finish a clip. That happens in the
                // background, so the analysis of new frames continues meanwhile.
                AvClipRecorder finished = avWriter;
                avWriter = null;
                NoteClip(finished.FinalPath);
                byte[] cover = segmentCover;
                bool fast = options.FastStop;
                lock (closing)
                    closing.Add(Task.Run(delegate
                    {
                        string path = finished.FinalPath;
                        try
                        {
                            string warning = finished.Close(fast);
                            if (warning != null) report(warning);
                        }
                        catch (Exception ex)
                        {
                            if (ex is OutOfMemoryException) throw;
                            report("Clip konnte nicht abgeschlossen werden: " + ex.Message);
                        }
                        if (File.Exists(path)) finalizeClip(path, cover);
                    }));
            }
            segmentCover = null;
            segmentHasMotionCover = false;
        }

        private void NoteClip(string path)
        {
            if (options.ClipRecorded == null || String.IsNullOrEmpty(path)) return;
            DateTime end = segmentLastFrame < segmentContentStart ? segmentContentStart : segmentLastFrame;
            try { options.ClipRecorded(Path.GetFileNameWithoutExtension(path), segmentContentStart, end); }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                report("Clipzeiten konnten nicht vermerkt werden: " + ex.Message);
            }
        }

        private readonly List<Task> closing = new List<Task>();

        private void WaitForClosingClips()
        {
            Task[] pending;
            lock (closing) { pending = closing.ToArray(); closing.Clear(); }
            try { Task.WaitAll(pending, 20000); }
            catch (AggregateException ex) { report("Clip konnte nicht abgeschlossen werden: " + ex.GetBaseException().Message); }
        }

        public void Dispose()
        {
            try
            {
                if (tracker != null) tracker.FinishAll(true);
                EndMotionEvent();
                PhaseCheck(lastFrameTime, null, true);
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                report("Ereignisse konnten nicht abgeschlossen werden: " + ex.Message);
            }
            CloseSegment();
            WaitForClosingClips();
        }
    }
}
