using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace IntercomRecorder
{
    internal sealed class TrackStart
    {
        public string Kind;
        public DateTime Utc;
        public byte[] Thumbnail;
    }

    internal sealed class TimedFrame
    {
        public DateTime Utc;
        public byte[] Jpeg;
    }

    // Pictures of an event for the archive: the detection frame, the object, the face
    // and a few frames spread over the whole event.
    internal sealed class EventPictures
    {
        public byte[] Detection;
        public byte[] Crop;
        public byte[] Face;
        public List<TimedFrame> Frames = new List<TimedFrame>();

        // Keeps at most 16 frames; when full, every second frame is dropped and the
        // interval doubles, so the frames stay spread over the whole event.
        public double Interval = 2;
        private DateTime last;

        public bool Due(DateTime utc) { return Frames.Count == 0 || (utc - last).TotalSeconds >= Interval; }

        public void Add(DateTime utc, byte[] jpeg)
        {
            if (jpeg == null) return;
            last = utc;
            Frames.Add(new TimedFrame { Utc = utc, Jpeg = jpeg });
            if (Frames.Count <= 16) return;
            for (int i = Frames.Count - 2; i > 0; i -= 2) Frames.RemoveAt(i);
            Interval *= 2;
        }
    }

    // Positions relative to the image size (0..1), so they are independent of the resolution.
    internal sealed class TrackMotion
    {
        public RectangleF FirstBox, ParkStartBox, ParkEndBox, LastBox;
        public DateTime FirstUtc, LastUtc;
        public DateTime? ParkStartUtc, ParkEndUtc;
        public bool EndedAtEdge;
        public bool EndedBySessionStop;
    }

    internal sealed class TrackReport
    {
        public string EventId;
        public string Kind;
        public DateTime FirstUtc, LastUtc;
        public double DurationSeconds;
        public string IdentityId;
        public string Plate;
        public bool Final;
        // Identification was attempted (the object was visible long enough).
        public bool Checked;
        // Set once, on the first report after the identification.
        public bool JustIdentified;
        public TrackMotion Motion;
        // Only on the final report.
        public EventPictures Pictures;
        // What was recognised, on the report after the identification.
        public EventFeatures Features;
    }

    internal sealed class StartedObject
    {
        public string Kind;
    }

    // Follows persons and vehicles between the AI checks. One track is one event: it
    // yields the dwell time, the best face or vehicle view for identification and,
    // for vehicles, whether they parked and left again. Whether a person or vehicle
    // is known is only checked after it was visible for the configured time.
    internal sealed class ObjectTracker
    {
        private const double CheckSeconds = 0.85;
        private const double ParkSeconds = 20;
        private const double IdentifyLatestSeconds = 30;
        // A first sighting waits this long for a second one (about two missed checks).
        private const double UnconfirmedSeconds = 2.6;

        private sealed class Track
        {
            public string Kind;
            public RectangleF Box;
            public DateTime FirstUtc, LastUtc, StationarySince;
            public string EventId;
            public PointF Anchor;
            public RectangleF FirstBox, LastBox, StillBox, ParkStartBox, ParkEndBox;
            public DateTime? ParkStart, ParkEnd;
            public bool ParkReported;
            // Course in pixels per second between the last two sightings.
            public PointF Velocity;
            public bool HasVelocity;
            // A vehicle starts to leave after a longer stop (becomes an event of its own).
            public bool Leaving;
            public bool FeaturesPending;
            public int Hits = 1;
            public bool Confirmed;
            public bool Identified, Checked, IdentifiedReported;
            public string IdentityId;
            public string Plate = "";
            public Dictionary<string, int> PlateVotes = new Dictionary<string, int>();
            public int PlateReads;
            public FaceSample BestFace;
            // The best three face views; combined they recognise a person more reliably than one.
            public List<FaceSample> Faces = new List<FaceSample>();
            public int FaceAttempts;
            public VehicleLook BestLook;
            public float BestLookArea;
            public int LookAttempts;
            public byte[] BestCrop;
            public float BestCropQuality;
            public string Fingerprint;
            public EventFeatures Features;
            public EventPictures Pictures = new EventPictures();

            public double VisibleSeconds { get { return (LastUtc - FirstUtc).TotalSeconds + CheckSeconds; } }
        }

        private readonly RecorderOptions options;
        private readonly Action<string> report;
        private readonly List<Track> tracks = new List<Track>();
        private int width = 1, height = 1;
        private bool errorReported;

        public ObjectTracker(RecorderOptions options, Action<string> report)
        {
            this.options = options;
            this.report = report;
        }

        private double Delay
        {
            get { return Math.Max(0, Math.Min(60, options.Camera == null ? 3 : options.Camera.IdentifyDelaySeconds)); }
        }

        // A detection that started or kept the recording belonged to a person or vehicle that
        // is already an event (set by Update).
        public bool FollowedTrigger { get; private set; }

        public List<StartedObject> Update(Bitmap image, List<Detection> candidates,
            List<Detection> triggering, DateTime utc)
        {
            width = image.Width; height = image.Height;
            List<StartedObject> started = new List<StartedObject>();
            List<Detection> free = new List<Detection>(candidates);
            FollowedTrigger = false;

            // Greedy assignment of detections to existing tracks of the same kind.
            List<Tuple<float, Track, Detection>> pairs = new List<Tuple<float, Track, Detection>>();
            foreach (Track track in tracks)
                foreach (Detection d in free)
                {
                    if (d.Kind != track.Kind) continue;
                    float cost = MatchCost(track, d, utc);
                    if (!Single.IsNaN(cost)) pairs.Add(Tuple.Create(cost, track, d));
                }
            HashSet<Track> matched = new HashSet<Track>();
            foreach (Tuple<float, Track, Detection> pair in pairs.OrderBy(p => p.Item1))
            {
                if (matched.Contains(pair.Item2) || !free.Contains(pair.Item3)) continue;
                matched.Add(pair.Item2);
                free.Remove(pair.Item3);
                Follow(pair.Item2, pair.Item3, utc);
                // An object counts as an event once it was seen in two checks (a single miss
                // in between is allowed); single misdetections of the AI model are dropped.
                if (!pair.Item2.Confirmed && ++pair.Item2.Hits >= 2)
                {
                    Confirm(image, pair.Item2, utc);
                    started.Add(new StartedObject { Kind = pair.Item2.Kind });
                }
                else if (pair.Item2.Confirmed && triggering.Contains(pair.Item3)) FollowedTrigger = true;
            }

            foreach (Detection d in triggering)
                if (free.Contains(d))
                {
                    free.Remove(d);
                    Begin(d, utc);
                }

            foreach (Track track in tracks.ToList())
            {
                if (!track.Confirmed)
                {
                    if (!matched.Contains(track) && (utc - track.LastUtc).TotalSeconds > UnconfirmedSeconds) tracks.Remove(track);
                    continue;
                }
                if (track.Leaving)
                {
                    Split(image, track, utc);
                    continue;
                }
                if (matched.Contains(track))
                {
                    Work(image, track, utc);
                    if (options.KeepEventPictures && track.Pictures.Due(utc))
                        Guard(delegate { track.Pictures.Add(utc, ImageTools.Thumbnail(image, track.Box, Marker(track.Kind), 480)); });
                }
                double timeout = track.Kind == EventKinds.Person ? 6 : 12;
                if ((utc - track.LastUtc).TotalSeconds > timeout) Finish(track, false);
                else if (!track.Identified && track.VisibleSeconds >= Delay &&
                    (ReadyEarly(track) || (utc - track.FirstUtc).TotalSeconds >= Delay + IdentifyLatestSeconds))
                    Identify(track, false);
            }
            return started;
        }

        // How well a detection continues a track (lower is better); NaN when it cannot be the
        // same object.
        // The search area follows the course of the object and grows with the time since it
        // was last seen, so fast cars and objects the AI missed once are still recognised.
        private static float MatchCost(Track track, Detection d, DateTime utc)
        {
            float iou = ImageTools.IoU(track.Box, d.Box);
            float size = Math.Max(track.Box.Width, track.Box.Height);
            double seconds = Math.Max(0, (utc - track.LastUtc).TotalSeconds);
            float scale = (float)Math.Max(1, seconds / CheckSeconds);
            PointF last = Center(track.Box), center = Center(d.Box);
            float distance = Distance(last, center);
            if (track.HasVelocity)
            {
                PointF predicted = new PointF(last.X + track.Velocity.X * (float)seconds, last.Y + track.Velocity.Y * (float)seconds);
                distance = Math.Min(distance, Distance(predicted, center));
            }
            // With only one sighting the course is unknown, so the object may be further away.
            float limit = (track.HasVelocity ? 1.2f : 2.5f) * size * scale;
            float ratio = d.Box.Width * d.Box.Height / Math.Max(1f, track.Box.Width * track.Box.Height);
            if (iou < 0.2f && (distance > limit || ratio < 0.3f || ratio > 3.3f)) return Single.NaN;
            // Identical boxes may give an overlap slightly above 1 through rounding.
            return Math.Max(0, 1 - iou) + distance / Math.Max(1f, limit);
        }

        // A vehicle that stands still for a while: shifts of its box (detection jitter,
        // light, shadows) do not start recordings. Leaving does, once it moves further.
        public bool IsParked(string kind, RectangleF box)
        {
            if (kind != EventKinds.Vehicle) return false;
            RectangleF norm = Normalize(box);
            float tolerance = Math.Max(0.015f, 0.12f * Math.Max(norm.Width, norm.Height));
            return tracks.Any(t => t.Confirmed && t.Kind == kind && t.ParkStart.HasValue && !t.ParkEnd.HasValue && !t.Leaving &&
                ImageTools.IoU(t.Box, box) >= 0.5f && Distance(Center(norm), t.Anchor) <= tolerance);
        }

        // When the recording of the arrival had already ended (stop longer than the post-roll),
        // the departure is an event of its own, so that its recording has its own entry: the
        // arrival event ends with the stop (without a departure), and a new event of the same
        // vehicle begins.
        private double LongStopSeconds { get { return Math.Max(ParkSeconds, options.PostrollSeconds + 5); } }

        private void Split(Bitmap image, Track parked, DateTime utc)
        {
            parked.Leaving = false;
            RectangleF still = parked.StillBox;
            Finish(parked, false);
            RectangleF norm = Normalize(parked.Box);
            Track leaving = new Track { Kind = parked.Kind, Box = parked.Box, FirstUtc = utc, LastUtc = utc, StationarySince = utc,
                Anchor = Center(norm), FirstBox = still, LastBox = norm, StillBox = norm, Hits = 2,
                Identified = parked.Identified, Checked = parked.Checked, IdentifiedReported = parked.IdentifiedReported,
                IdentityId = parked.IdentityId, Plate = parked.Plate, PlateVotes = parked.PlateVotes, PlateReads = parked.PlateReads,
                BestFace = parked.BestFace, Faces = parked.Faces, FaceAttempts = parked.FaceAttempts,
                BestLook = parked.BestLook, BestLookArea = parked.BestLookArea, LookAttempts = parked.LookAttempts,
                BestCrop = parked.BestCrop, BestCropQuality = parked.BestCropQuality, Fingerprint = parked.Fingerprint,
                Features = parked.Features, FeaturesPending = parked.Features != null };
            tracks.Add(leaving);
            Confirm(image, leaving, utc);
            if (leaving.Identified) Report(leaving, false, false);
        }

        public void FinishAll(bool sessionStop)
        {
            foreach (Track track in tracks.ToList())
                if (track.Confirmed) Finish(track, sessionStop);
            tracks.Clear();
        }

        private void Begin(Detection d, DateTime utc)
        {
            RectangleF norm = Normalize(d.Box);
            tracks.Add(new Track { Kind = d.Kind, Box = d.Box, FirstUtc = utc, LastUtc = utc,
                StationarySince = utc, Anchor = Center(norm), FirstBox = norm, LastBox = norm, StillBox = norm });
        }

        private static Color Marker(string kind)
        { return kind == EventKinds.Person ? Color.FromArgb(255, 196, 0) : Color.FromArgb(0, 200, 255); }

        private void Confirm(Bitmap image, Track track, DateTime utc)
        {
            track.Confirmed = true;
            if (options.KeepEventPictures)
                Guard(delegate
                {
                    track.Pictures.Detection = ImageTools.Thumbnail(image, track.Box, Marker(track.Kind), 1280);
                    track.Pictures.Crop = ImageTools.CropJpeg(image, track.Box, 0.12f, 400);
                });
            if (options.TrackStarted == null) return;
            byte[] thumbnail = null;
            Guard(delegate { thumbnail = ImageTools.Thumbnail(image, track.Box, Marker(track.Kind), 480); });
            track.EventId = options.TrackStarted(new TrackStart { Kind = track.Kind, Utc = track.FirstUtc, Thumbnail = thumbnail });
            if (options.KeepEventPictures) track.Pictures.Add(utc, thumbnail);
        }

        private void Follow(Track track, Detection d, DateTime utc)
        {
            double seconds = (utc - track.LastUtc).TotalSeconds;
            if (seconds > 0.05)
            {
                PointF from = Center(track.Box), to = Center(d.Box);
                track.Velocity = new PointF((to.X - from.X) / (float)seconds, (to.Y - from.Y) / (float)seconds);
                track.HasVelocity = true;
            }
            track.Box = d.Box;
            track.LastUtc = utc;
            RectangleF norm = Normalize(d.Box);
            PointF center = Center(norm);
            float tolerance = Math.Max(0.015f, 0.12f * Math.Max(norm.Width, norm.Height));
            if (Distance(center, track.Anchor) > tolerance)
            {
                track.Anchor = center;
                track.StationarySince = utc;
                if (track.ParkStart.HasValue && !track.ParkEnd.HasValue)
                {
                    if (track.Confirmed && track.Kind == EventKinds.Vehicle &&
                        (utc - track.ParkStart.Value).TotalSeconds >= LongStopSeconds)
                        track.Leaving = true;
                    else
                    {
                        track.ParkEnd = utc;
                        track.ParkEndBox = track.StillBox;
                    }
                }
            }
            else
            {
                track.StillBox = norm;
                if ((utc - track.StationarySince).TotalSeconds >= ParkSeconds)
                {
                    if (!track.ParkStart.HasValue)
                    {
                        track.ParkStart = track.StationarySince;
                        track.ParkStartBox = norm;
                    }
                    else if (track.ParkEnd.HasValue) track.ParkEnd = null; // parked again after manoeuvring
                }
            }
            track.LastBox = norm;
            if (track.Kind == EventKinds.Vehicle && track.ParkStart.HasValue && !track.ParkReported &&
                track.Identified)
            {
                // Report the arrival while the vehicle is still parked.
                track.ParkReported = true;
                Report(track, false, false);
            }
        }

        // Identification work after the waiting time: at most one face search, or one
        // plate reading and appearance step, per AI check.
        private void Work(Bitmap image, Track track, DateTime utc)
        {
            if (track.Identified || track.VisibleSeconds < Delay) return;
            Guard(delegate
            {
                if (track.Kind == EventKinds.Person)
                {
                    if (options.Faces == null || !options.Camera.AutoLearn || track.FaceAttempts >= 25 ||
                        (track.BestFace != null && track.BestFace.Quality >= 0.75f)) return;
                    track.FaceAttempts++;
                    FaceSample face = options.Faces.Find(image, track.Box);
                    if (face == null) return;
                    track.Faces.Add(face);
                    track.Faces = track.Faces.OrderByDescending(f => f.Quality).Take(3).ToList();
                    if (track.BestFace == null || face.Quality > track.BestFace.Quality) track.BestFace = face;
                }
                else
                {
                    if (track.PlateReads < 6 && !PlateConfirmed(track)) ReadPlate(image, track);
                    float area = track.Box.Width * track.Box.Height;
                    if (track.LookAttempts < 4 && area >= track.BestLookArea * 1.2f) LearnLook(image, track);
                }
            });
        }

        private static bool ReadyEarly(Track track)
        {
            if (track.Kind == EventKinds.Person)
                return track.BestFace != null && (track.BestFace.Quality >= 0.75f || track.FaceAttempts >= 8);
            return track.LookAttempts >= 1 && (PlateConfirmed(track) || track.PlateReads >= 3);
        }

        private void ReadPlate(Bitmap image, Track track)
        {
            if (options.Vehicles == null) return;
            track.PlateReads++;
            string plate = VehicleRecognition.NormalizePlate(options.Vehicles.ReadPlate(image, track.Box));
            if (!VehicleRecognition.IsPlausiblePlate(plate)) return;
            int votes;
            track.PlateVotes.TryGetValue(plate, out votes);
            track.PlateVotes[plate] = votes + 1;
        }

        private static bool PlateConfirmed(Track track)
        { return track.PlateVotes.Values.Any(v => v >= 2); }

        // A plate counts when it was read the same way twice, or once in the German format.
        // Single readings of the text recognition are otherwise too often wrong.
        private static string BestPlate(Track track)
        {
            if (track.PlateVotes.Count == 0) return "";
            KeyValuePair<string, int> best = track.PlateVotes.OrderByDescending(v => v.Value)
                .ThenByDescending(v => v.Key.Length).First();
            return best.Value >= 2 || VehicleRecognition.IsGermanPlate(best.Key) ? best.Key : "";
        }

        private void LearnLook(Bitmap image, Track track)
        {
            track.LookAttempts++;
            track.BestLookArea = track.Box.Width * track.Box.Height;
            track.BestCrop = ImageTools.CropJpeg(image, track.Box, 0.06f, 160);
            float edge = TouchesEdge(Normalize(track.Box)) ? 0.5f : 1f;
            track.BestCropQuality = edge * Math.Min(1f, track.Box.Width / 400f);
            if (track.Fingerprint == null) track.Fingerprint = VehicleRecognition.Fingerprint(image, track.Box);
            if (options.Appearance == null) return;
            VehicleLook look = options.Appearance.Encode(image, track.Box);
            if (look != null) track.BestLook = look;
        }

        private void Identify(Track track, bool final)
        {
            track.Identified = true;
            track.Checked = track.VisibleSeconds >= Delay;
            if (!track.Checked) return;
            Guard(delegate
            {
                if (track.Kind == EventKinds.Person)
                {
                    FaceSample face = Combined(track);
                    if (face != null)
                        track.Features = new EventFeatures { Face = face.Embedding, Crop = face.CropJpeg, Quality = face.Quality };
                    if (face != null && options.Identities != null && options.Camera.AutoLearn)
                        track.IdentityId = options.Identities.MatchPerson(face, track.FirstUtc);
                }
                else
                {
                    track.Plate = BestPlate(track);
                    if (track.BestLook != null || track.Plate.Length > 0)
                        track.Features = new EventFeatures { Look = track.BestLook, Plate = track.Plate, Crop = track.BestCrop,
                            Quality = track.BestCropQuality };
                    if (track.BestLook == null && track.Plate.Length == 0 && track.Fingerprint == null) return;
                    KnownVehicle configured = VehicleRecognition.Match(options.Camera.KnownVehicles,
                        track.Plate, track.Fingerprint, track.BestLook);
                    if (options.Identities != null && (options.Camera.AutoLearn || configured != null) &&
                        (track.BestLook != null || track.Plate.Length > 0 || configured != null))
                        track.IdentityId = options.Identities.MatchVehicle(track.Plate, track.BestLook,
                            track.BestCrop, track.BestCropQuality, track.FirstUtc, configured);
                }
            });
            if (!final)
            {
                if (track.ParkStart.HasValue) track.ParkReported = true;
                Report(track, false, false);
            }
        }

        // Mean of the best face views that resemble the best one (a misdetected face is left
        // out); picture and quality of the best view.
        private static FaceSample Combined(Track track) { return Combined(track.BestFace, track.Faces); }

        internal static FaceSample Combined(FaceSample best, List<FaceSample> faces)
        {
            if (best == null) return null;
            List<float[]> similar = faces.Where(f => f != best && Vectors.Dot(f.Embedding, best.Embedding) >= 0.5f)
                .Select(f => f.Embedding).ToList();
            if (similar.Count == 0) return best;
            similar.Add(best.Embedding);
            float[] mean = new float[best.Embedding.Length];
            foreach (float[] e in similar)
                for (int i = 0; i < mean.Length; i++) mean[i] += e[i];
            return new FaceSample { Embedding = Vectors.Normalize(mean), Quality = best.Quality, CropJpeg = best.CropJpeg,
                Box = best.Box, Landmarks = best.Landmarks };
        }

        private void Finish(Track track, bool sessionStop)
        {
            tracks.Remove(track);
            if (!track.Identified) Identify(track, true);
            Report(track, true, sessionStop);
        }

        private void Report(Track track, bool final, bool sessionStop)
        {
            if (options.TrackReported == null || track.EventId == null) return;
            bool justIdentified = track.Checked && !track.IdentifiedReported;
            if (track.Checked) track.IdentifiedReported = true;
            // A departure after a longer stop carries the features learned during the arrival.
            bool features = justIdentified || track.FeaturesPending;
            track.FeaturesPending = false;
            TrackReport result = new TrackReport {
                EventId = track.EventId, Kind = track.Kind, FirstUtc = track.FirstUtc, LastUtc = track.LastUtc,
                DurationSeconds = final ? Math.Round(track.VisibleSeconds, 1) : 0,
                IdentityId = track.IdentityId, Plate = track.Plate, Final = final,
                Checked = track.Checked, JustIdentified = justIdentified, Features = features ? track.Features : null,
                Motion = new TrackMotion { FirstBox = track.FirstBox, ParkStartBox = track.ParkStartBox,
                    ParkEndBox = track.ParkEndBox, LastBox = track.LastBox, FirstUtc = track.FirstUtc,
                    LastUtc = track.LastUtc, ParkStartUtc = track.ParkStart,
                    ParkEndUtc = final ? track.ParkEnd : null,
                    EndedAtEdge = final && TouchesEdge(track.LastBox), EndedBySessionStop = sessionStop } };
            if (final && options.KeepEventPictures)
            {
                if (track.BestFace != null) track.Pictures.Face = track.BestFace.CropJpeg;
                if (track.Kind == EventKinds.Vehicle && track.BestCrop != null &&
                    track.BestCropQuality >= 0.5f) track.Pictures.Crop = track.BestCrop;
                result.Pictures = track.Pictures;
            }
            Guard(delegate { options.TrackReported(result); });
        }

        // Errors in the optional recognition steps must not stop the recording.
        private void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                if (!(ex is OnnxRuntimeException) && !(ex is ArgumentException) && !(ex is ExternalException) &&
                    !(ex is InvalidOperationException) && !(ex is System.IO.IOException)) throw;
                if (!errorReported)
                {
                    errorReported = true;
                    report("Erkennung von Personen/Fahrzeugen eingeschränkt: " + ex.Message);
                }
            }
        }

        private RectangleF Normalize(RectangleF box)
        { return new RectangleF(box.X / width, box.Y / height, box.Width / width, box.Height / height); }

        private static PointF Center(RectangleF r) { return new PointF(r.X + r.Width / 2, r.Y + r.Height / 2); }

        private static float Distance(PointF a, PointF b)
        { return (float)Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)); }

        private static bool TouchesEdge(RectangleF norm)
        { return norm.Left < 0.02f || norm.Top < 0.02f || norm.Right > 0.98f || norm.Bottom > 0.98f; }
    }
}
