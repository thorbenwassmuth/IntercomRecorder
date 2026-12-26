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

namespace IntercomRecorder
{
    internal sealed class FaceSample
    {
        public float[] Embedding;
        public float Quality;
        public byte[] CropJpeg;
        public RectangleF Box;
        public float[] Landmarks;
    }

    // Face detection with YuNet and a 128-value SFace embedding of the aligned face.
    // Both models come from the OpenCV model zoo; the decoding follows OpenCV's
    // FaceDetectorYN and FaceRecognizerSF implementations.
    internal sealed class FaceRecognizer : IDisposable
    {
        public const string DetectorFile = "face_detection_yunet_2023mar.onnx";
        public const string EmbedderFile = "face_recognition_sface_2021dec.onnx";
        private const int Side = 640;
        private static readonly int[] Strides = { 8, 16, 32 };
        private static readonly float[] Reference = {
            38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f,
            41.5493f, 92.3655f, 70.7299f, 92.2041f };
        private readonly InferenceSession detector;
        private readonly InferenceSession embedder;
        private readonly object gate = new object();

        private FaceRecognizer(string folder)
        {
            using (SessionOptions options = new SessionOptions())
            {
                options.IntraOpNumThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 2));
                options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
                detector = new InferenceSession(Path.Combine(folder, DetectorFile), options);
                embedder = new InferenceSession(Path.Combine(folder, EmbedderFile), options);
            }
        }

        public static FaceRecognizer TryLoad(string folder, Action<string> report)
        {
            if (!File.Exists(Path.Combine(folder, DetectorFile)) ||
                !File.Exists(Path.Combine(folder, EmbedderFile))) return null;
            try { return new FaceRecognizer(folder); }
            catch (Exception ex)
            {
                if (report != null) report("Gesichtsmodell konnte nicht geladen werden: " + ex.Message);
                return null;
            }
        }

        // Searches the whole person box: at a door camera it often shows only head and
        // shoulders, so a fixed head area would cut the face.
        public FaceSample Find(Bitmap image, RectangleF person)
        {
            RectangleF area = RectangleF.Inflate(person, person.Width * 0.1f, person.Height * 0.05f);
            Rectangle region = Rectangle.Intersect(Rectangle.Round(area),
                new Rectangle(0, 0, image.Width, image.Height));
            if (region.Width < 32 || region.Height < 32) return null;
            return FindInRegion(image, region);
        }

        internal FaceSample FindInRegion(Bitmap image, Rectangle region)
        {
            float scale = Math.Min(3f, Math.Min(Side / (float)region.Width, Side / (float)region.Height));
            int width = Math.Max(1, (int)(region.Width * scale));
            int height = Math.Max(1, (int)(region.Height * scale));
            float[] planes = new float[3 * Side * Side];
            using (Bitmap scaled = new Bitmap(Side, Side, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(scaled))
                {
                    g.Clear(Color.Black);
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(image, new Rectangle(0, 0, width, height), region, GraphicsUnit.Pixel);
                }
                CopyPlanes(scaled, planes, true);
            }
            DenseTensor<float> input = new DenseTensor<float>(planes, new[] { 1, 3, Side, Side });

            List<float[]> faces = new List<float[]>();
            lock (gate)
            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> output = detector.Run(
                new[] { NamedOnnxValue.CreateFromTensor("input", input) }))
            {
                Dictionary<string, float[]> values = output.ToDictionary(o => o.Name,
                    o => o.AsTensor<float>().ToArray());
                foreach (int stride in Strides)
                {
                    float[] cls = values["cls_" + stride], obj = values["obj_" + stride];
                    float[] bbox = values["bbox_" + stride], kps = values["kps_" + stride];
                    int cols = Side / stride, rows = Side / stride;
                    for (int r = 0; r < rows; r++)
                        for (int c = 0; c < cols; c++)
                        {
                            int i = r * cols + c;
                            float score = (float)Math.Sqrt(Clamp01(cls[i]) * Clamp01(obj[i]));
                            if (score < 0.7f) continue;
                            float cx = (c + bbox[i * 4]) * stride, cy = (r + bbox[i * 4 + 1]) * stride;
                            float w = (float)Math.Exp(bbox[i * 4 + 2]) * stride;
                            float h = (float)Math.Exp(bbox[i * 4 + 3]) * stride;
                            float[] face = new float[15];
                            face[0] = cx - w / 2; face[1] = cy - h / 2; face[2] = w; face[3] = h;
                            for (int n = 0; n < 5; n++)
                            {
                                face[4 + 2 * n] = (kps[i * 10 + 2 * n] + c) * stride;
                                face[5 + 2 * n] = (kps[i * 10 + 2 * n + 1] + r) * stride;
                            }
                            face[14] = score;
                            faces.Add(face);
                        }
                }
            }
            float[] best = Suppress(faces).Where(f => f[0] < width && f[1] < height)
                .OrderByDescending(f => f[14] * Math.Min(1f, f[2] / 60f)).FirstOrDefault();
            if (best == null) return null;
            float[] landmarks = new float[10];
            for (int n = 0; n < 10; n += 2)
            {
                landmarks[n] = region.X + best[4 + n] / scale;
                landmarks[n + 1] = region.Y + best[5 + n] / scale;
            }
            RectangleF box = new RectangleF(region.X + best[0] / scale, region.Y + best[1] / scale,
                best[2] / scale, best[3] / scale);
            if (box.Width < 28 || box.Height < 28) return null;
            float[] embedding = Embed(image, landmarks);
            if (embedding == null) return null;
            return new FaceSample { Embedding = embedding, Box = box, Landmarks = landmarks,
                Quality = best[14] * Math.Min(1f, box.Width / 100f),
                CropJpeg = ImageTools.CropJpeg(image, box, 0.45f, 128) };
        }

        private float[] Embed(Bitmap image, float[] landmarks)
        {
            float[] plane = Align(image, landmarks);
            if (plane == null) return null;
            DenseTensor<float> input = new DenseTensor<float>(plane, new[] { 1, 3, 112, 112 });
            float[] embedding;
            lock (gate)
            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> output = embedder.Run(
                new[] { NamedOnnxValue.CreateFromTensor("data", input) }))
                embedding = output.First().AsTensor<float>().ToArray();
            return Vectors.Normalize(embedding);
        }

        // Aligned 112 x 112 face as RGB planes with values 0-255.
        internal static float[] Align(Bitmap image, float[] landmarks)
        {
            // Least-squares similarity transform from the landmarks to the reference face.
            float msx = 0, msy = 0, mdx = 0, mdy = 0;
            for (int n = 0; n < 5; n++)
            {
                msx += landmarks[2 * n]; msy += landmarks[2 * n + 1];
                mdx += Reference[2 * n]; mdy += Reference[2 * n + 1];
            }
            msx /= 5; msy /= 5; mdx /= 5; mdy /= 5;
            double sxx = 0, numA = 0, numB = 0;
            for (int n = 0; n < 5; n++)
            {
                double sx = landmarks[2 * n] - msx, sy = landmarks[2 * n + 1] - msy;
                double dx = Reference[2 * n] - mdx, dy = Reference[2 * n + 1] - mdy;
                sxx += sx * sx + sy * sy;
                numA += sx * dx + sy * dy;
                numB += sx * dy - sy * dx;
            }
            if (sxx < 1e-6) return null;
            double a = numA / sxx, b = numB / sxx;
            double tx = mdx - (a * msx - b * msy), ty = mdy - (b * msx + a * msy);
            double det = a * a + b * b;
            if (det < 1e-9) return null;

            // Source area needed for the 112 x 112 output.
            double minX = Double.MaxValue, minY = Double.MaxValue, maxX = Double.MinValue, maxY = Double.MinValue;
            foreach (double[] corner in new[] { new double[] { 0, 0 }, new double[] { 112, 0 },
                new double[] { 0, 112 }, new double[] { 112, 112 } })
            {
                double ux = corner[0] - tx, uy = corner[1] - ty;
                double sx = (a * ux + b * uy) / det, sy = (-b * ux + a * uy) / det;
                minX = Math.Min(minX, sx); minY = Math.Min(minY, sy);
                maxX = Math.Max(maxX, sx); maxY = Math.Max(maxY, sy);
            }
            Rectangle source = Rectangle.Intersect(Rectangle.FromLTRB((int)Math.Floor(minX) - 1,
                (int)Math.Floor(minY) - 1, (int)Math.Ceiling(maxX) + 2, (int)Math.Ceiling(maxY) + 2),
                new Rectangle(0, 0, image.Width, image.Height));
            if (source.Width < 2 || source.Height < 2) return null;
            // For a part of the image, Stride is the row length of the whole image. Copying
            // Stride x Height bytes would read past the end of the image memory when the area
            // reaches the bottom edge (access violation). So exactly the area is copied, row by row.
            int stride = source.Width * 3;
            byte[] pixels = ImageTools.CopyPixels(image, source);

            float[] plane = new float[3 * 112 * 112];
            for (int v = 0; v < 112; v++)
                for (int u = 0; u < 112; u++)
                {
                    double ux = u - tx, uy = v - ty;
                    double x = (a * ux + b * uy) / det - source.X;
                    double y = (-b * ux + a * uy) / det - source.Y;
                    float red = 0, green = 0, blue = 0;
                    int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
                    if (x0 >= 0 && y0 >= 0 && x0 + 1 < source.Width && y0 + 1 < source.Height)
                    {
                        float fx = (float)(x - x0), fy = (float)(y - y0);
                        int p00 = y0 * stride + x0 * 3, p10 = p00 + 3, p01 = p00 + stride, p11 = p01 + 3;
                        blue = Mix(pixels[p00], pixels[p10], pixels[p01], pixels[p11], fx, fy);
                        green = Mix(pixels[p00 + 1], pixels[p10 + 1], pixels[p01 + 1], pixels[p11 + 1], fx, fy);
                        red = Mix(pixels[p00 + 2], pixels[p10 + 2], pixels[p01 + 2], pixels[p11 + 2], fx, fy);
                    }
                    int index = v * 112 + u;
                    plane[index] = red; plane[112 * 112 + index] = green; plane[2 * 112 * 112 + index] = blue;
                }
            return plane;
        }

        private static float Mix(byte a, byte b, byte c, byte d, float fx, float fy)
        { return (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy; }

        private static float Clamp01(float value) { return Math.Max(0f, Math.Min(1f, value)); }

        private static List<float[]> Suppress(List<float[]> faces)
        {
            List<float[]> kept = new List<float[]>();
            foreach (float[] face in faces.OrderByDescending(f => f[14]))
                if (!kept.Any(k => ImageTools.IoU(new RectangleF(k[0], k[1], k[2], k[3]),
                    new RectangleF(face[0], face[1], face[2], face[3])) > 0.3f)) kept.Add(face);
            return kept;
        }

        // Copies a 24-bit bitmap into NCHW planes, BGR order when bgr is true.
        internal static void CopyPlanes(Bitmap bitmap, float[] target, bool bgr)
        {
            int w = bitmap.Width, h = bitmap.Height, plane = w * h;
            byte[] pixels = ImageTools.CopyPixels(bitmap, new Rectangle(0, 0, w, h));
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x, p = i * 3;
                    target[i] = bgr ? pixels[p] : pixels[p + 2];
                    target[plane + i] = pixels[p + 1];
                    target[2 * plane + i] = bgr ? pixels[p + 2] : pixels[p];
                }
        }

        public void Dispose()
        {
            detector.Dispose();
            embedder.Dispose();
        }
    }

    internal static class Vectors
    {
        public static float[] Normalize(float[] values)
        {
            double sum = 0;
            foreach (float v in values) sum += v * v;
            if (sum <= 0) return null;
            float inverse = (float)(1.0 / Math.Sqrt(sum));
            float[] result = new float[values.Length];
            for (int i = 0; i < values.Length; i++) result[i] = values[i] * inverse;
            return result;
        }

        public static float Dot(float[] a, float[] b, int start = 0, int count = -1)
        {
            if (a == null || b == null || a.Length != b.Length) return 0;
            if (count < 0) count = a.Length - start;
            float sum = 0;
            for (int i = start; i < start + count; i++) sum += a[i] * b[i];
            return sum;
        }

        public static string ToBase64(float[] values)
        {
            byte[] bytes = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            return Convert.ToBase64String(bytes);
        }

        public static float[] FromBase64(string text)
        {
            byte[] bytes = Convert.FromBase64String(text);
            if (bytes.Length % 4 != 0) throw new FormatException("Ungültiger Merkmalsvektor.");
            float[] values = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
            return values;
        }
    }
}
