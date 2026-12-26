using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;

namespace IntercomRecorder
{
    internal sealed class ActivityImage
    {
        public DateTime TimeUtc;
        public byte[] Jpeg;
    }

    // The rolling cache is independent of the optional folder for saved motion JPGs.
    // A bounded JPEG size keeps twenty mail attachments within common mail limits.
    internal sealed class ActivityImageStore
    {
        private const int MaxImages = 20;
        private const int MaxBytesPerImage = 450000;
        private readonly object gate = new object();
        private readonly string folder;

        public ActivityImageStore(string cameraId, string root = null)
        {
            string safeId = new string((cameraId ?? "").Where(c =>
                Char.IsLetterOrDigit(c) || c == '-').ToArray());
            if (safeId.Length == 0) throw new ArgumentException("Ungültige Kamera-ID.");
            root = root ?? Path.Combine(AppPaths.DataRoot, "activity-images");
            folder = Path.Combine(root, safeId);
            lock (gate) Trim();
        }

        public void Add(byte[] jpeg, DateTime utcNow)
        {
            byte[] compact = CompactJpeg(jpeg);
            utcNow = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
            string name = utcNow.ToString("yyyyMMdd_HHmmss_fffffff",
                CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N") + ".jpg";
            lock (gate)
            {
                Directory.CreateDirectory(folder);
                string destination = Path.Combine(folder, name);
                string temporary = destination + ".part";
                File.WriteAllBytes(temporary, compact);
                File.Move(temporary, destination);
                Trim();
            }
        }

        public List<ActivityImage> Recent()
        {
            lock (gate)
            {
                if (!Directory.Exists(folder)) return new List<ActivityImage>();
                return OwnedImages()
                    .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                    .Take(MaxImages).Reverse().Select(path => new ActivityImage {
                        TimeUtc = TimeFromName(Path.GetFileName(path)),
                        Jpeg = File.ReadAllBytes(path) }).ToList();
            }
        }

        public void Clear()
        {
            lock (gate)
                if (Directory.Exists(folder))
                {
                    foreach (string path in OwnedImages()) File.Delete(path);
                    foreach (string path in Directory.GetFiles(folder, "*.part")
                        .Where(path => IsOwnedName(Path.GetFileName(path).Replace(".part", ""))))
                        File.Delete(path);
                    if (!Directory.EnumerateFileSystemEntries(folder).Any())
                        Directory.Delete(folder);
                }
        }

        private void Trim()
        {
            if (!Directory.Exists(folder)) return;
            foreach (string stale in OwnedImages()
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(MaxImages))
                File.Delete(stale);
            foreach (string temporary in Directory.GetFiles(folder, "*.part"))
                if (IsOwnedName(Path.GetFileName(temporary).Replace(".part", "")))
                    File.Delete(temporary);
        }

        private IEnumerable<string> OwnedImages()
        {
            return Directory.GetFiles(folder, "*.jpg")
                .Where(path => IsOwnedName(Path.GetFileName(path)));
        }

        private static bool IsOwnedName(string name)
        {
            Guid id;
            return name.Length == 60 && name[23] == '_' &&
                name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name.Substring(24, 32), "N", out id) &&
                TimeFromName(name) != DateTime.MinValue;
        }

        private static DateTime TimeFromName(string name)
        {
            DateTime time;
            return name.Length >= 23 && DateTime.TryParseExact(name.Substring(0, 23),
                "yyyyMMdd_HHmmss_fffffff", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time)
                ? time : DateTime.MinValue;
        }

        private static byte[] CompactJpeg(byte[] jpeg)
        {
            using (MemoryStream input = new MemoryStream(jpeg, false))
            using (Bitmap source = new Bitmap(input))
            {
                ImageCodecInfo encoder = ImageCodecInfo.GetImageEncoders()
                    .FirstOrDefault(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
                if (encoder == null) throw new InvalidOperationException("JPEG-Encoder fehlt.");
                foreach (int longest in new[] { 1280, 960, 640, 480 })
                {
                    double scale = Math.Min(1.0, longest /
                        (double)Math.Max(source.Width, source.Height));
                    int width = Math.Max(1, (int)Math.Round(source.Width * scale));
                    int height = Math.Max(1, (int)Math.Round(source.Height * scale));
                    using (Bitmap scaled = new Bitmap(width, height, PixelFormat.Format24bppRgb))
                    {
                        using (Graphics graphics = Graphics.FromImage(scaled))
                        {
                            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            graphics.DrawImage(source, new Rectangle(0, 0, width, height));
                        }
                        foreach (long quality in new long[] { 78, 60, 45 })
                        {
                            using (MemoryStream output = new MemoryStream())
                            using (EncoderParameters parameters = new EncoderParameters(1))
                            {
                                parameters.Param[0] = new EncoderParameter(
                                    System.Drawing.Imaging.Encoder.Quality, quality);
                                scaled.Save(output, encoder, parameters);
                                if (output.Length <= MaxBytesPerImage) return output.ToArray();
                            }
                        }
                    }
                }
            }
            throw new InvalidDataException("Bewegungsbild konnte nicht für die E-Mail verkleinert werden.");
        }
    }
}
