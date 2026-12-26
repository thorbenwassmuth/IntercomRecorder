using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace IntercomRecorder
{
    internal static class IdentityKinds
    {
        public const string Person = "Person";
        public const string Vehicle = "Fahrzeug";
    }

    internal sealed class IdentityInfo
    {
        public string Id;
        public string Kind;
        public string Name;
        public bool Known;
        public string Plate;
        public DateTime FirstSeenUtc;
        public DateTime LastSeenUtc;
        public int TotalCount;
        public bool IsPerson { get { return Kind == IdentityKinds.Person; } }
    }

    // Automatically learned persons (face features) and vehicles (plate and appearance).
    // Shared by all cameras. An identity counts as known once the user names it or when
    // it belongs to a vehicle entered in the camera settings.
    internal sealed class IdentityStore
    {
        public const int UnknownRetentionDays = 28;
        internal static float FaceMatchThreshold = 0.40f;
        internal static float FaceLearnThreshold = 0.45f;
        // Small or blurred faces: they may match a person, but no new person is created from them.
        internal static float FaceCreateQuality = 0.30f;
        private const int UnknownSamples = 4, KnownSamples = 12, ConfirmedSamples = 24;

        private sealed class Entry
        {
            public string Id, Kind, Name, Plate = "";
            public bool Known;
            public DateTime First, Last;
            public int Total;
            public float Quality;
            // Learned automatically (limited, the oldest go first) ...
            public List<float[]> Faces = new List<float[]>();
            public List<VehicleLook> Looks = new List<VehicleLook>();
            // ... and confirmed by the user, which the automatic learning never removes.
            public List<float[]> ConfirmedFaces = new List<float[]>();
            public List<VehicleLook> ConfirmedLooks = new List<VehicleLook>();
            // The picture was chosen by an assignment of the user.
            public bool SampleConfirmed;

            public IEnumerable<float[]> AllFaces { get { return ConfirmedFaces.Concat(Faces); } }
            public IEnumerable<VehicleLook> AllLooks { get { return ConfirmedLooks.Concat(Looks); } }
        }

        private readonly object gate = new object();
        private readonly object fileGate = new object();
        private readonly string folder;
        private readonly string filePath;
        private readonly Action<string> report;
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
        private readonly Dictionary<string, string> aliases = new Dictionary<string, string>();
        private readonly Timer saveTimer;
        private int personCounter, vehicleCounter;
        private bool dirty;

        public IdentityStore(Action<string> report, string root = null)
        {
            this.report = report;
            folder = Path.Combine(root ?? AppPaths.DataRoot, "identities");
            filePath = Path.Combine(folder, "identities.txt");
            // An error in a timer callback would end the program; it is reported instead.
            saveTimer = new Timer(delegate
            {
                try { Flush(); }
                catch (Exception ex)
                {
                    if (ex is OutOfMemoryException) throw;
                    Report("Angelernte Personen und Fahrzeuge konnten nicht gespeichert werden: " + ex.Message);
                }
            }, null, Timeout.Infinite, Timeout.Infinite);
            Load();
        }

        public event Action Changed;

        // ---- matching -------------------------------------------------------

        public string MatchPerson(FaceSample face, DateTime utc)
        {
            if (face == null || face.Embedding == null) return null;
            Entry target = null;
            lock (gate)
            {
                float best = 0;
                foreach (Entry entry in entries.Values)
                {
                    if (entry.Kind != IdentityKinds.Person) continue;
                    float similarity = BestFace(entry, face.Embedding);
                    if (similarity > best) { best = similarity; target = entry; }
                }
                bool poor = face.Quality < FaceCreateQuality;
                if (target == null || best < (poor ? FaceLearnThreshold : FaceMatchThreshold))
                {
                    // A poor face neither creates a person nor is assigned uncertainly.
                    if (poor) return null;
                    target = Create(IdentityKinds.Person, null, false, "", utc);
                    target.Faces.Add(face.Embedding);
                }
                else
                {
                    Touch(target, utc);
                    // Only confident matches of good faces extend the stored faces, so that a
                    // borderline match cannot gradually drift to another person.
                    if (!poor && best >= FaceLearnThreshold && BestFace(target, face.Embedding) < 0.85f)
                        AddLimited(target.Faces, face.Embedding, target.Known);
                }
                UpdateSample(target, face.CropJpeg, face.Quality);
                MarkDirty();
            }
            RaiseChanged();
            return target.Id;
        }

        public string MatchVehicle(string plate, VehicleLook look, byte[] crop, float quality,
            DateTime utc, KnownVehicle configured)
        {
            string normalized = VehicleRecognition.IsPlausiblePlate(plate)
                ? VehicleRecognition.NormalizePlate(plate) : "";
            Entry target;
            lock (gate)
            {
                target = FindVehicle(normalized, look, configured);
                if (target == null)
                {
                    target = Create(IdentityKinds.Vehicle, configured == null ? null : configured.Name,
                        configured != null, normalized, utc);
                    if (configured != null && String.IsNullOrEmpty(target.Plate) &&
                        VehicleRecognition.IsPlausiblePlate(configured.Plate))
                        target.Plate = VehicleRecognition.NormalizePlate(configured.Plate);
                }
                else
                {
                    Touch(target, utc);
                    if (configured != null && !target.Known)
                    { target.Known = true; target.Name = configured.Name; }
                    if (target.Plate.Length == 0 && normalized.Length > 0) target.Plate = normalized;
                }
                if (look != null && target.AllLooks.All(l => VehicleLook.Similarity(l, look) < 0.95f))
                    AddLimited(target.Looks, look, target.Known);
                UpdateSample(target, crop, quality);
                MarkDirty();
            }
            RaiseChanged();
            return target.Id;
        }

        private Entry FindVehicle(string plate, VehicleLook look, KnownVehicle configured)
        {
            List<Entry> vehicles = entries.Values.Where(e => e.Kind == IdentityKinds.Vehicle).ToList();
            if (configured != null)
            {
                Entry named = vehicles.FirstOrDefault(e => e.Known &&
                    String.Equals(e.Name, configured.Name, StringComparison.OrdinalIgnoreCase));
                if (named != null) return named;
                string configuredPlate = VehicleRecognition.NormalizePlate(configured.Plate);
                if (configuredPlate.Length >= 4)
                {
                    Entry byPlate = vehicles.FirstOrDefault(e => e.Plate == configuredPlate);
                    if (byPlate != null) return byPlate;
                }
            }
            if (plate.Length >= 5)
            {
                Entry byPlate = vehicles.FirstOrDefault(e => e.Plate == plate);
                if (byPlate != null) return byPlate;
            }
            if (look == null) return null;
            Entry best = null;
            float bestScore = 0;
            foreach (Entry entry in vehicles)
            {
                // Two different plates mean two different vehicles, however similar they look.
                if (plate.Length >= 5 && entry.Plate.Length >= 5 && entry.Plate != plate) continue;
                foreach (VehicleLook known in entry.AllLooks)
                {
                    if (!VehicleLook.Matches(known, look)) continue;
                    float score = VehicleLook.Similarity(known, look);
                    if (score > bestScore) { bestScore = score; best = entry; }
                }
            }
            return best;
        }

        private static float BestFace(Entry entry, float[] embedding)
        {
            float best = 0;
            foreach (float[] face in entry.AllFaces) best = Math.Max(best, Vectors.Dot(face, embedding));
            return best;
        }

        private static void AddLimited<T>(List<T> list, T item, bool known)
        {
            list.Add(item);
            int limit = known ? KnownSamples : UnknownSamples;
            // The first sample stays: it is usually the one the identity was created from.
            while (list.Count > limit) list.RemoveAt(1);
        }

        private static void AddConfirmed<T>(List<T> list, T item)
        {
            list.Add(item);
            while (list.Count > ConfirmedSamples) list.RemoveAt(0);
        }

        private Entry Create(string kind, string name, bool known, string plate, DateTime utc)
        {
            int number = kind == IdentityKinds.Person ? ++personCounter : ++vehicleCounter;
            Entry entry = new Entry {
                Id = (kind == IdentityKinds.Person ? "P" : "F") + Guid.NewGuid().ToString("N").Substring(0, 11),
                Kind = kind, Known = known, Plate = plate ?? "",
                Name = String.IsNullOrWhiteSpace(name) ? kind + " " + number : Clean(name),
                First = utc, Last = utc, Total = 1 };
            entries[entry.Id] = entry;
            return entry;
        }

        private static void Touch(Entry entry, DateTime utc)
        {
            entry.Total++;
            if (utc > entry.Last) entry.Last = utc;
            if (utc < entry.First) entry.First = utc;
        }

        private void UpdateSample(Entry entry, byte[] jpeg, float quality)
        {
            // A picture chosen through an assignment is not replaced automatically.
            if (entry.SampleConfirmed) return;
            WriteSample(entry, jpeg, quality, false);
        }

        private void WriteSample(Entry entry, byte[] jpeg, float quality, bool always)
        {
            if (jpeg == null || jpeg.Length == 0) return;
            string path = SamplePath(entry.Id);
            if (!always && quality <= entry.Quality && File.Exists(path)) return;
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(path + ".part", jpeg);
                if (File.Exists(path)) File.Delete(path);
                File.Move(path + ".part", path);
                entry.Quality = quality;
            }
            catch (IOException ex) { Report("Bild der Identität konnte nicht gespeichert werden: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Report("Bild der Identität konnte nicht gespeichert werden: " + ex.Message); }
        }

        // ---- queries and changes from the user interface ------------------

        public List<IdentityInfo> List()
        {
            lock (gate) return entries.Values.Select(Info).ToList();
        }

        public string Resolve(string id)
        {
            if (String.IsNullOrEmpty(id)) return null;
            lock (gate)
            {
                for (int depth = 0; depth < 20 && id != null; depth++)
                {
                    if (entries.ContainsKey(id)) return id;
                    string next;
                    id = aliases.TryGetValue(id, out next) ? next : null;
                }
                return null;
            }
        }

        public IdentityInfo Get(string id)
        {
            string resolved = Resolve(id);
            if (resolved == null) return null;
            lock (gate)
            {
                Entry entry;
                return entries.TryGetValue(resolved, out entry) ? Info(entry) : null;
            }
        }

        public byte[] Sample(string id)
        {
            string resolved = Resolve(id);
            if (resolved == null) return null;
            try { return File.Exists(SamplePath(resolved)) ? File.ReadAllBytes(SamplePath(resolved)) : null; }
            catch (IOException) { return null; }
        }

        public void Rename(string id, string name)
        {
            if (String.IsNullOrWhiteSpace(name)) throw new ArgumentException("Bitte einen Namen eingeben.");
            Change(id, entry => { entry.Name = Clean(name); entry.Known = true; });
        }

        public void SetKnown(string id, bool known)
        {
            Change(id, entry => entry.Known = known);
        }

        public void SetPlate(string id, string plate)
        {
            Change(id, entry => entry.Plate = VehicleRecognition.NormalizePlate(plate));
        }

        // Moves everything learned about source into target; events of source then count for target.
        public void Merge(string targetId, string sourceId)
        {
            string target = Resolve(targetId), source = Resolve(sourceId);
            if (target == null || source == null || target == source) return;
            lock (gate)
            {
                Entry into = entries[target], from = entries[source];
                if (into.Kind != from.Kind)
                    throw new InvalidOperationException("Personen und Fahrzeuge können nicht zusammengeführt werden.");
                foreach (float[] face in from.Faces) AddLimited(into.Faces, face, true);
                foreach (VehicleLook look in from.Looks) AddLimited(into.Looks, look, true);
                foreach (float[] face in from.ConfirmedFaces) AddConfirmed(into.ConfirmedFaces, face);
                foreach (VehicleLook look in from.ConfirmedLooks) AddConfirmed(into.ConfirmedLooks, look);
                into.Total += from.Total;
                if (from.First < into.First) into.First = from.First;
                if (from.Last > into.Last) into.Last = from.Last;
                if (into.Plate.Length == 0) into.Plate = from.Plate;
                into.Known |= from.Known;
                bool better = (from.SampleConfirmed && !into.SampleConfirmed) ||
                    (from.SampleConfirmed == into.SampleConfirmed && from.Quality > into.Quality);
                if ((better || !File.Exists(SamplePath(target))) && File.Exists(SamplePath(source)))
                {
                    try
                    {
                        File.Copy(SamplePath(source), SamplePath(target), true);
                        into.Quality = from.Quality;
                        into.SampleConfirmed |= from.SampleConfirmed;
                    }
                    catch (IOException) { }
                }
                entries.Remove(source);
                aliases[source] = target;
                DeleteSample(source);
                MarkDirty();
            }
            RaiseChanged();
        }

        // ---- teaching by the user ---------------------------------------------

        public string FindByName(string kind, string name)
        {
            string clean = Clean(name);
            if (clean.Length == 0) return null;
            lock (gate)
            {
                Entry match = entries.Values.FirstOrDefault(e => e.Kind == kind &&
                    String.Equals(e.Name, clean, StringComparison.CurrentCultureIgnoreCase));
                return match == null ? null : match.Id;
            }
        }

        // A new, named person or vehicle (without counting a sighting yet).
        public string CreateNamed(string kind, string name, DateTime utc)
        {
            if (String.IsNullOrWhiteSpace(name)) throw new ArgumentException("Bitte einen Namen eingeben.");
            Entry entry;
            lock (gate)
            {
                entry = Create(kind == IdentityKinds.Person ? IdentityKinds.Person : IdentityKinds.Vehicle, name, true, "", utc);
                entry.Total = 0;
                MarkDirty();
            }
            RaiseChanged();
            return entry.Id;
        }

        // An event belongs to this identity: it counts as a sighting (unless it was counted
        // already), and features confirmed by the user are kept, so the recognition finds
        // this person or vehicle again.
        public void Teach(string id, EventFeatures features, DateTime utc, bool countSighting)
        {
            string resolved = Resolve(id);
            if (resolved == null) return;
            lock (gate)
            {
                Entry e = entries[resolved];
                if (countSighting) Touch(e, utc);
                else
                {
                    if (utc > e.Last) e.Last = utc;
                    if (utc < e.First) e.First = utc;
                }
                if (features != null)
                {
                    if (e.Kind == IdentityKinds.Person && features.Face != null &&
                        e.ConfirmedFaces.All(f => Vectors.Dot(f, features.Face) < 0.995f))
                        AddConfirmed(e.ConfirmedFaces, features.Face);
                    if (e.Kind == IdentityKinds.Vehicle && features.Look != null &&
                        e.ConfirmedLooks.All(l => VehicleLook.Similarity(l, features.Look) < 0.995f))
                        AddConfirmed(e.ConfirmedLooks, features.Look);
                    string plate = VehicleRecognition.IsPlausiblePlate(features.Plate) ? VehicleRecognition.NormalizePlate(features.Plate) : "";
                    if (e.Kind == IdentityKinds.Vehicle && e.Plate.Length == 0 && plate.Length >= 4) e.Plate = plate;
                    if (features.Crop != null && features.Crop.Length > 0 &&
                        (!e.SampleConfirmed || features.Quality > e.Quality || !File.Exists(SamplePath(e.Id))))
                    {
                        WriteSample(e, features.Crop, features.Quality, true);
                        e.SampleConfirmed = true;
                    }
                }
                MarkDirty();
            }
            RaiseChanged();
        }

        // The event does not show this identity: it no longer counts, and what was learned
        // from it is removed again.
        public void Unlearn(string id, EventFeatures features)
        {
            string resolved = Resolve(id);
            if (resolved == null) return;
            lock (gate)
            {
                Entry e = entries[resolved];
                e.Total = Math.Max(0, e.Total - 1);
                if (features != null && features.Face != null)
                {
                    e.Faces.RemoveAll(f => Vectors.Dot(f, features.Face) >= 0.97f);
                    e.ConfirmedFaces.RemoveAll(f => Vectors.Dot(f, features.Face) >= 0.97f);
                }
                if (features != null && features.Look != null)
                {
                    e.Looks.RemoveAll(l => VehicleLook.Similarity(l, features.Look) >= 0.97f);
                    e.ConfirmedLooks.RemoveAll(l => VehicleLook.Similarity(l, features.Look) >= 0.97f);
                }
                MarkDirty();
            }
            RaiseChanged();
        }

        public bool HasFeatures(string id)
        {
            string resolved = Resolve(id);
            if (resolved == null) return false;
            lock (gate)
            {
                Entry e = entries[resolved];
                return e.Faces.Count + e.ConfirmedFaces.Count + e.Looks.Count + e.ConfirmedLooks.Count > 0;
            }
        }

        // How well an event fits each person or vehicle (0..1); nothing is changed.
        // For vehicles a score from VehicleLook.AppearanceThreshold on means "matches".
        public List<KeyValuePair<IdentityInfo, float>> Rank(string kind, EventFeatures features)
        {
            lock (gate)
                return entries.Values.Where(e => e.Kind == kind)
                    .Select(e => new KeyValuePair<IdentityInfo, float>(Info(e), Score(e, features)))
                    .OrderByDescending(p => p.Value).ToList();
        }

        // The person or vehicle the recognition would choose for these features, without
        // creating or learning anything; null below the threshold for a certain match.
        // knownOnly: only named entries (an automatically learned entry contains the event's
        // own features and would always fit best).
        public string BestMatch(string kind, EventFeatures features, bool knownOnly, out float score)
        {
            score = 0;
            if (features == null) return null;
            lock (gate)
            {
                Entry best = null;
                foreach (Entry e in entries.Values.Where(x => x.Kind == kind && (!knownOnly || x.Known)))
                {
                    float s = Score(e, features);
                    if (s > score) { score = s; best = e; }
                }
                float threshold = kind == IdentityKinds.Person ? FaceLearnThreshold : VehicleLook.AppearanceThreshold;
                return best != null && score >= threshold ? best.Id : null;
            }
        }

        private static float Score(Entry e, EventFeatures f)
        {
            if (f == null) return 0;
            if (e.Kind == IdentityKinds.Person) return f.Face == null ? 0 : BestFace(e, f.Face);
            string plate = VehicleRecognition.IsPlausiblePlate(f.Plate) ? VehicleRecognition.NormalizePlate(f.Plate) : "";
            if (plate.Length >= 5 && e.Plate == plate) return 1f;
            if (plate.Length >= 5 && e.Plate.Length >= 5) return 0f; // different plates: different vehicles
            if (f.Look == null) return 0;
            float best = 0;
            foreach (VehicleLook known in e.AllLooks)
            {
                float s = VehicleLook.Similarity(known, f.Look);
                // Similar shape but another colour stays below the threshold.
                if (!VehicleLook.Matches(known, f.Look)) s = Math.Min(s, VehicleLook.AppearanceThreshold - 0.01f);
                best = Math.Max(best, s);
            }
            return best;
        }

        public void Delete(string id)
        {
            string resolved = Resolve(id);
            if (resolved == null) return;
            lock (gate)
            {
                entries.Remove(resolved);
                foreach (string alias in aliases.Where(a => a.Value == resolved).Select(a => a.Key).ToList())
                    aliases.Remove(alias);
                DeleteSample(resolved);
                MarkDirty();
            }
            RaiseChanged();
        }

        // Unnamed identities that were not seen for four weeks are forgotten.
        public void Prune(DateTime utcNow)
        {
            bool changed = false;
            lock (gate)
            {
                DateTime cutoff = utcNow.AddDays(-UnknownRetentionDays);
                foreach (Entry entry in entries.Values.Where(e => !e.Known && e.Last < cutoff).ToList())
                {
                    entries.Remove(entry.Id);
                    DeleteSample(entry.Id);
                    changed = true;
                }
                foreach (string alias in aliases.Keys.ToList())
                    if (!entries.ContainsKey(aliases[alias]) && !aliases.ContainsKey(aliases[alias]))
                    { aliases.Remove(alias); changed = true; }
                if (changed) MarkDirty();
            }
            if (changed) RaiseChanged();
        }

        private void Change(string id, Action<Entry> change)
        {
            string resolved = Resolve(id);
            if (resolved == null) return;
            lock (gate)
            {
                change(entries[resolved]);
                MarkDirty();
            }
            RaiseChanged();
        }

        private void RaiseChanged()
        {
            Action handler = Changed;
            if (handler != null) try { handler(); } catch (Exception) { }
        }

        private static IdentityInfo Info(Entry e)
        {
            return new IdentityInfo { Id = e.Id, Kind = e.Kind, Name = e.Name, Known = e.Known,
                Plate = e.Plate, FirstSeenUtc = e.First, LastSeenUtc = e.Last, TotalCount = e.Total };
        }

        private static string Clean(string text)
        { return (text ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim(); }

        private string SamplePath(string id) { return Path.Combine(folder, AppPaths.SafeId(id) + ".jpg"); }

        private void DeleteSample(string id)
        {
            try { if (File.Exists(SamplePath(id))) File.Delete(SamplePath(id)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void Report(string message) { if (report != null) report(message); }

        // ---- persistence --------------------------------------------------

        private void MarkDirty()
        {
            dirty = true;
            saveTimer.Change(2000, Timeout.Infinite);
        }

        public void Flush()
        {
            string text;
            lock (gate)
            {
                if (!dirty) return;
                dirty = false;
                StringBuilder lines = new StringBuilder();
                lines.Append("V\t1\n");
                lines.Append("C\t").Append(personCounter).Append('\t').Append(vehicleCounter).Append('\n');
                foreach (Entry e in entries.Values)
                {
                    lines.Append("I\t").Append(e.Id).Append('\t').Append(e.Kind).Append('\t')
                        .Append(e.Known ? "1" : "0").Append('\t').Append(e.First.Ticks).Append('\t')
                        .Append(e.Last.Ticks).Append('\t').Append(e.Total).Append('\t')
                        .Append(e.Quality.ToString("R", CultureInfo.InvariantCulture)).Append('\t')
                        .Append(e.Plate).Append('\t').Append(e.Name).Append('\n');
                    foreach (float[] face in e.Faces)
                        lines.Append("F\t").Append(e.Id).Append('\t').Append(Vectors.ToBase64(face)).Append('\n');
                    foreach (VehicleLook look in e.Looks)
                        lines.Append("L\t").Append(e.Id).Append('\t').Append(look.Serialize()).Append('\n');
                    foreach (float[] face in e.ConfirmedFaces)
                        lines.Append("G\t").Append(e.Id).Append('\t').Append(Vectors.ToBase64(face)).Append('\n');
                    foreach (VehicleLook look in e.ConfirmedLooks)
                        lines.Append("M\t").Append(e.Id).Append('\t').Append(look.Serialize()).Append('\n');
                    if (e.SampleConfirmed) lines.Append("S\t").Append(e.Id).Append("\t1\n");
                }
                foreach (KeyValuePair<string, string> alias in aliases)
                    lines.Append("X\t").Append(alias.Key).Append('\t').Append(alias.Value).Append('\n');
                text = lines.ToString();
            }
            lock (fileGate)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    string temporary = filePath + ".new";
                    File.WriteAllText(temporary, text, new UTF8Encoding(false));
                    if (File.Exists(filePath)) File.Replace(temporary, filePath, null);
                    else File.Move(temporary, filePath);
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                    lock (gate) dirty = true;
                    Report("Angelernte Personen und Fahrzeuge konnten nicht gespeichert werden: " + ex.Message);
                }
            }
        }

        private void Load()
        {
            if (!File.Exists(filePath)) return;
            try
            {
                foreach (string line in File.ReadAllLines(filePath, Encoding.UTF8))
                {
                    string[] p = line.Split('\t');
                    if (p.Length == 0) continue;
                    Entry entry;
                    switch (p[0])
                    {
                        case "C":
                            if (p.Length >= 3)
                            {
                                Int32.TryParse(p[1], out personCounter);
                                Int32.TryParse(p[2], out vehicleCounter);
                            }
                            break;
                        case "I":
                            if (p.Length < 10) continue;
                            entry = new Entry { Id = p[1], Kind = p[2] == IdentityKinds.Person ?
                                IdentityKinds.Person : IdentityKinds.Vehicle, Known = p[3] == "1",
                                First = new DateTime(Int64.Parse(p[4]), DateTimeKind.Utc),
                                Last = new DateTime(Int64.Parse(p[5]), DateTimeKind.Utc),
                                Total = Int32.Parse(p[6]),
                                Quality = Single.Parse(p[7], CultureInfo.InvariantCulture),
                                Plate = p[8], Name = String.Join(" ", p.Skip(9)) };
                            entries[entry.Id] = entry;
                            break;
                        case "F":
                            if (p.Length >= 3 && entries.TryGetValue(p[1], out entry))
                            {
                                float[] face = Vectors.FromBase64(p[2]);
                                if (face.Length == 128) entry.Faces.Add(face);
                            }
                            break;
                        case "L":
                            if (p.Length >= 3 && entries.TryGetValue(p[1], out entry))
                            {
                                VehicleLook look = VehicleLook.Parse(p[2]);
                                if (look != null) entry.Looks.Add(look);
                            }
                            break;
                        case "G":
                            if (p.Length >= 3 && entries.TryGetValue(p[1], out entry))
                            {
                                float[] face = Vectors.FromBase64(p[2]);
                                if (face.Length == 128) entry.ConfirmedFaces.Add(face);
                            }
                            break;
                        case "M":
                            if (p.Length >= 3 && entries.TryGetValue(p[1], out entry))
                            {
                                VehicleLook look = VehicleLook.Parse(p[2]);
                                if (look != null) entry.ConfirmedLooks.Add(look);
                            }
                            break;
                        case "S":
                            if (p.Length >= 3 && entries.TryGetValue(p[1], out entry)) entry.SampleConfirmed = p[2] == "1";
                            break;
                        case "X":
                            if (p.Length >= 3) aliases[p[1]] = p[2];
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is FormatException) && !(ex is OverflowException) &&
                    !(ex is ArgumentException) && !(ex is UnauthorizedAccessException)) throw;
                entries.Clear();
                aliases.Clear();
                string damaged = filePath + ".defekt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                try { File.Move(filePath, damaged); }
                catch (IOException) { }
                Report("Die Datei der angelernten Personen und Fahrzeuge war beschädigt und wurde als " +
                    Path.GetFileName(damaged) + " beiseitegelegt: " + ex.Message);
            }
        }
    }
}
