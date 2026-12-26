using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Tesseract;

namespace IntercomRecorder
{
    internal sealed class VehicleRecognition : IDisposable
    {
        private TesseractEngine ocr;
        private readonly object gate = new object();
        public VehicleRecognition(string dataFolder)
        {
            try
            {
                if (File.Exists(Path.Combine(dataFolder, "eng.traineddata")))
                {
                    ocr = new TesseractEngine(dataFolder, "eng", EngineMode.Default);
                    ocr.SetVariable("tessedit_char_whitelist", "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
                }
            }
            catch { ocr = null; }
        }

        public string ReadPlate(Bitmap image, RectangleF vehicleBox)
        {
            if (ocr == null) return "";
            Rectangle box = Rectangle.Intersect(Rectangle.Round(vehicleBox),
                new Rectangle(0, 0, image.Width, image.Height));
            if (box.Width < 110 || box.Height < 55) return "";
            // License plates are usually in the lower part of the vehicle crop.
            Rectangle lower = new Rectangle(box.X, box.Y + box.Height / 2,
                box.Width, box.Height / 2);
            try
            {
                using (Bitmap crop = image.Clone(lower, PixelFormat.Format24bppRgb))
                using (Bitmap large = new Bitmap(Math.Max(600, crop.Width * 2), Math.Max(120, crop.Height * 2)))
                using (Graphics g = Graphics.FromImage(large))
                using (MemoryStream bytes = new MemoryStream())
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(crop, 0, 0, large.Width, large.Height);
                    large.Save(bytes, System.Drawing.Imaging.ImageFormat.Png);
                    lock (gate)
                    using (Pix pix = Pix.LoadFromMemory(bytes.ToArray()))
                    using (Page page = ocr.Process(pix, PageSegMode.SparseText))
                    {
                        string[] parts = page.GetText().ToUpperInvariant()
                            .Split(new char[] { '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        return String.Concat(parts.Where(p => p.Length >= 2 && p.Length <= 10));
                    }
                }
            }
            catch { return ""; }
        }

        public static string NormalizePlate(string value)
        {
            return new string((value ?? "").ToUpperInvariant().Where(Char.IsLetterOrDigit).ToArray());
        }

        // License plates in Germany and most of Europe mix letters and digits.
        public static bool IsPlausiblePlate(string plate)
        {
            string normalized = NormalizePlate(plate);
            return normalized.Length >= 4 && normalized.Length <= 10 &&
                normalized.Any(Char.IsLetter) && normalized.Any(Char.IsDigit);
        }

        // Area code (1-3 letters), 1-2 letters, 1-4 digits, optional E or H; written without separators.
        public static bool IsGermanPlate(string plate)
        {
            string normalized = NormalizePlate(plate);
            return normalized.Length >= 5 &&
                System.Text.RegularExpressions.Regex.IsMatch(normalized, "^[A-ZÄÖÜ]{2,5}[1-9][0-9]{0,3}[EH]?$");
        }

        public static string Fingerprint(Bitmap image, RectangleF vehicleBox)
        {
            Rectangle box = Rectangle.Intersect(Rectangle.Round(vehicleBox),
                new Rectangle(0, 0, image.Width, image.Height));
            if (box.Width < 2 || box.Height < 2) return "";
            using (Bitmap small = new Bitmap(9, 8))
            using (Graphics g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(image, new Rectangle(0, 0, 9, 8), box, GraphicsUnit.Pixel);
                ulong hash = 0;
                int red = 0, green = 0, blue = 0;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        Color a = small.GetPixel(x, y), b = small.GetPixel(x + 1, y);
                        int ag = (77 * a.R + 150 * a.G + 29 * a.B) >> 8;
                        int bg = (77 * b.R + 150 * b.G + 29 * b.B) >> 8;
                        if (ag > bg) hash |= 1UL << (y * 8 + x);
                        red += a.R; green += a.G; blue += a.B;
                    }
                return hash.ToString("X16") + ":" + (red / 64 / 32) + ":" +
                    (green / 64 / 32) + ":" + (blue / 64 / 32);
            }
        }

        // Matches the vehicles entered in the camera settings: plate first, then the
        // learned appearance and finally the simple picture pattern of older settings.
        public static KnownVehicle Match(List<KnownVehicle> vehicles, string plate, string fingerprint,
            VehicleLook look = null)
        {
            if (vehicles == null) return null;
            string normalized = NormalizePlate(plate);
            foreach (KnownVehicle v in vehicles)
                if (normalized.Length >= 5 && NormalizePlate(v.Plate) == normalized) return v;
            if (look != null)
            {
                KnownVehicle bestLook = null;
                float bestScore = 0;
                foreach (KnownVehicle v in vehicles)
                {
                    VehicleLook known = VehicleLook.Parse(v.Appearance);
                    if (known == null || !VehicleLook.Matches(known, look)) continue;
                    float score = VehicleLook.Similarity(known, look);
                    if (score > bestScore) { bestScore = score; bestLook = v; }
                }
                if (bestLook != null) return bestLook;
            }
            string[] candidate = (fingerprint ?? "").Split(':');
            if (candidate.Length != 4) return null;
            ulong hash;
            if (!UInt64.TryParse(candidate[0], System.Globalization.NumberStyles.HexNumber,
                null, out hash)) return null;
            KnownVehicle best = null;
            int bestDistance = 100;
            foreach (KnownVehicle v in vehicles)
            {
                string[] known = (v.Fingerprint ?? "").Split(':');
                if (known.Length != 4 || !CloseColor(known[1], candidate[1]) ||
                    !CloseColor(known[2], candidate[2]) || !CloseColor(known[3], candidate[3])) continue;
                ulong other;
                if (!UInt64.TryParse(known[0], System.Globalization.NumberStyles.HexNumber,
                    null, out other)) continue;
                ulong difference = hash ^ other;
                int distance = 0;
                while (difference != 0) { difference &= difference - 1; distance++; }
                if (distance < bestDistance) { bestDistance = distance; best = v; }
            }
            return bestDistance <= 8 ? best : null;
        }

        // Color buckets of 32 steps; neighbouring buckets are tolerated for lighting changes.
        private static bool CloseColor(string a, string b)
        {
            int x, y;
            return Int32.TryParse(a, out x) && Int32.TryParse(b, out y) && Math.Abs(x - y) <= 1;
        }

        public void Dispose() { if (ocr != null) ocr.Dispose(); }
    }

    // Appearance of a vehicle: DINOv2 image features (shape, type, details) and a
    // coarse color distribution. Comparable across days from a similar viewing angle.
    internal sealed class VehicleLook
    {
        public const int FeatureLength = 768;
        public const int ColorBins = 28;
        // Calibrated on test photos: the same car after scaling, shifting and darkening
        // stayed at 0.88 or higher; different cars of similar shape reached up to 0.74.
        internal static float AppearanceThreshold = 0.80f;
        internal static float ColorThreshold = 0.50f;
        public float[] Features;
        public float[] Colors;

        // The class token separates individual vehicles better than the averaged image
        // parts, which also contain road and background.
        public static float Similarity(VehicleLook a, VehicleLook b)
        {
            if (a == null || b == null) return 0;
            return Vectors.Dot(a.Features, b.Features, 0, 384);
        }

        public static float ColorSimilarity(VehicleLook a, VehicleLook b)
        {
            if (a == null || b == null || a.Colors == null || b.Colors == null ||
                a.Colors.Length != b.Colors.Length) return 0;
            float sum = 0;
            for (int i = 0; i < a.Colors.Length; i++) sum += Math.Min(a.Colors[i], b.Colors[i]);
            return sum;
        }

        public static bool Matches(VehicleLook a, VehicleLook b)
        {
            return Similarity(a, b) >= AppearanceThreshold && ColorSimilarity(a, b) >= ColorThreshold;
        }

        public string Serialize()
        { return Vectors.ToBase64(Features) + "|" + Vectors.ToBase64(Colors); }

        public static VehicleLook Parse(string text)
        {
            if (String.IsNullOrEmpty(text)) return null;
            try
            {
                string[] parts = text.Split('|');
                if (parts.Length != 2) return null;
                VehicleLook look = new VehicleLook { Features = Vectors.FromBase64(parts[0]),
                    Colors = Vectors.FromBase64(parts[1]) };
                return look.Features.Length == FeatureLength && look.Colors.Length == ColorBins ? look : null;
            }
            catch (FormatException) { return null; }
        }

        // 24 hue/brightness bins for colored pixels and 4 brightness bins for gray pixels.
        internal static float[] ColorHistogram(Bitmap image, Rectangle area)
        {
            float[] bins = new float[ColorBins];
            using (Bitmap small = new Bitmap(48, 48, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(image, new Rectangle(0, 0, 48, 48), area, GraphicsUnit.Pixel);
                }
                byte[] pixels = ImageTools.CopyPixels(small, new Rectangle(0, 0, 48, 48));
                int stride = 48 * 3;
                int counted = 0;
                // The central part avoids most of the road and background around the box.
                for (int y = 6; y < 42; y++)
                    for (int x = 6; x < 42; x++)
                    {
                        int p = y * stride + x * 3;
                        float b = pixels[p] / 255f, gr = pixels[p + 1] / 255f, r = pixels[p + 2] / 255f;
                        float max = Math.Max(r, Math.Max(gr, b)), min = Math.Min(r, Math.Min(gr, b));
                        float saturation = max <= 0 ? 0 : (max - min) / max;
                        if (saturation < 0.22f || max < 0.12f)
                            bins[24 + Math.Min(3, (int)(max * 4))]++;
                        else
                        {
                            float hue;
                            float delta = max - min;
                            if (max == r) hue = ((gr - b) / delta + 6) % 6;
                            else if (max == gr) hue = (b - r) / delta + 2;
                            else hue = (r - gr) / delta + 4;
                            int hueBin = Math.Min(11, (int)(hue * 2));
                            bins[hueBin * 2 + (max > 0.55f ? 1 : 0)]++;
                        }
                        counted++;
                    }
                for (int i = 0; i < bins.Length; i++) bins[i] /= counted;
            }
            return bins;
        }
    }

    internal sealed class AppearanceEncoder : IDisposable
    {
        public const string ModelFile = "dinov2_small_quantized.onnx";
        private const int Side = 224;
        private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
        private static readonly float[] Deviation = { 0.229f, 0.224f, 0.225f };
        private readonly InferenceSession session;
        private readonly object gate = new object();

        private AppearanceEncoder(string path)
        {
            using (SessionOptions options = new SessionOptions())
            {
                options.IntraOpNumThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 2));
                options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
                session = new InferenceSession(path, options);
            }
        }

        public static AppearanceEncoder TryLoad(string folder, Action<string> report)
        {
            string path = Path.Combine(folder, ModelFile);
            if (!File.Exists(path)) return null;
            try { return new AppearanceEncoder(path); }
            catch (Exception ex)
            {
                if (report != null) report("Fahrzeug-Aussehensmodell konnte nicht geladen werden: " + ex.Message);
                return null;
            }
        }

        public VehicleLook Encode(Bitmap image, RectangleF box)
        {
            float margin = Math.Max(box.Width, box.Height) * 0.04f;
            Rectangle area = Rectangle.Intersect(Rectangle.Round(RectangleF.Inflate(box, margin, margin)),
                new Rectangle(0, 0, image.Width, image.Height));
            if (area.Width < 24 || area.Height < 24) return null;
            float[] planes = new float[3 * Side * Side];
            using (Bitmap square = new Bitmap(Side, Side, PixelFormat.Format24bppRgb))
            {
                float scale = Math.Min(Side / (float)area.Width, Side / (float)area.Height);
                float width = area.Width * scale, height = area.Height * scale;
                using (Graphics g = Graphics.FromImage(square))
                {
                    g.Clear(Color.FromArgb(124, 116, 104));
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(image, new RectangleF((Side - width) / 2, (Side - height) / 2, width, height),
                        area, GraphicsUnit.Pixel);
                }
                FaceRecognizer.CopyPlanes(square, planes, false);
            }
            int plane = Side * Side;
            for (int c = 0; c < 3; c++)
                for (int i = 0; i < plane; i++)
                    planes[c * plane + i] = (planes[c * plane + i] / 255f - Mean[c]) / Deviation[c];

            float[] tokens;
            DenseTensor<float> input = new DenseTensor<float>(planes, new[] { 1, 3, Side, Side });
            lock (gate)
            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> output = session.Run(
                new[] { NamedOnnxValue.CreateFromTensor("pixel_values", input) }))
                tokens = output.First(o => o.Name == "last_hidden_state").AsTensor<float>().ToArray();
            int dimension = 384, count = tokens.Length / dimension;
            if (count < 2) return null;
            float[] cls = new float[dimension], average = new float[dimension];
            Array.Copy(tokens, cls, dimension);
            for (int t = 1; t < count; t++)
                for (int d = 0; d < dimension; d++) average[d] += tokens[t * dimension + d];
            cls = Vectors.Normalize(cls);
            average = Vectors.Normalize(average);
            if (cls == null || average == null) return null;
            float[] features = new float[VehicleLook.FeatureLength];
            Array.Copy(cls, 0, features, 0, dimension);
            Array.Copy(average, 0, features, dimension, dimension);
            return new VehicleLook { Features = features, Colors = VehicleLook.ColorHistogram(image, area) };
        }

        public void Dispose() { session.Dispose(); }
    }
}
