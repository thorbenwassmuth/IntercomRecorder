using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace IntercomRecorder
{
    internal sealed class Detection
    {
        public int ClassId;
        public float Score;
        public RectangleF Box;
        public string Kind
        {
            get
            {
                if (ClassId == 1) return "Person";
                if (ClassId == 3 || ClassId == 4 || ClassId == 6 || ClassId == 8) return "Fahrzeug";
                return "Anderes";
            }
        }
    }

    internal sealed class AiDetector : IDisposable
    {
        private readonly InferenceSession session;
        private readonly object gate = new object();

        public AiDetector(string modelPath)
        {
            SessionOptions options = new SessionOptions();
            options.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
            session = new InferenceSession(modelPath, options);
            options.Dispose();
        }

        // The model sees every image at 300 x 300. In wide images a distant person then
        // becomes very small, so two overlapping square halves are checked as well.
        public List<Detection> Detect(Bitmap source, float minimumScore)
        {
            List<Detection> all = DetectArea(source, new Rectangle(0, 0, source.Width, source.Height), minimumScore);
            if (source.Width < source.Height * 1.4f) return all;
            int side = source.Height;
            foreach (Rectangle tile in new[] { new Rectangle(0, 0, side, side),
                new Rectangle(source.Width - side, 0, side, side) })
                foreach (Detection d in DetectArea(source, tile, minimumScore))
                {
                    // Objects cut by the inner tile edge are covered by the other half or the whole image.
                    bool innerEdge = tile.X == 0 ? d.Box.Right >= tile.Right - side * 0.02f
                        : d.Box.Left <= tile.Left + side * 0.02f;
                    if (!innerEdge) all.Add(d);
                }
            List<Detection> kept = new List<Detection>();
            foreach (Detection d in all.OrderByDescending(d => d.Score))
                if (!kept.Any(k => k.Kind == d.Kind && (ImageTools.IoU(k.Box, d.Box) > 0.45f ||
                    ImageTools.Containment(d.Box, k.Box) > 0.7f || ImageTools.Containment(k.Box, d.Box) > 0.7f)))
                    kept.Add(d);
            return kept;
        }

        private List<Detection> DetectArea(Bitmap source, Rectangle area, float minimumScore)
        {
            const int side = 300;
            DenseTensor<byte> input = new DenseTensor<byte>(new int[] { 1, side, side, 3 });
            using (Bitmap small = new Bitmap(side, side, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(source, new Rectangle(0, 0, side, side), area, GraphicsUnit.Pixel);
                }
                byte[] pixels = ImageTools.CopyPixels(small, new Rectangle(0, 0, side, side));
                for (int y = 0; y < side; y++)
                    for (int x = 0; x < side; x++)
                    {
                        int p = (y * side + x) * 3;
                        input[0, y, x, 0] = pixels[p + 2];
                        input[0, y, x, 1] = pixels[p + 1];
                        input[0, y, x, 2] = pixels[p];
                    }
            }

            List<NamedOnnxValue> inputs = new List<NamedOnnxValue>();
            inputs.Add(NamedOnnxValue.CreateFromTensor("inputs", input));
            List<Detection> detections = new List<Detection>();
            lock (gate)
            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> output = session.Run(inputs))
            {
                float[] count = output.First(x => x.Name == "num_detections").AsTensor<float>().ToArray();
                float[] boxes = output.First(x => x.Name == "detection_boxes").AsTensor<float>().ToArray();
                float[] scores = output.First(x => x.Name == "detection_scores").AsTensor<float>().ToArray();
                float[] classes = output.First(x => x.Name == "detection_classes").AsTensor<float>().ToArray();
                int n = Math.Min((int)count[0], scores.Length);
                for (int i = 0; i < n; i++)
                {
                    if (scores[i] < minimumScore) continue;
                    int kind = (int)Math.Round(classes[i]);
                    if (kind != 1 && kind != 3 && kind != 4 && kind != 6 && kind != 8) continue;
                    float top = Math.Max(0, boxes[i * 4]);
                    float left = Math.Max(0, boxes[i * 4 + 1]);
                    float bottom = Math.Min(1, boxes[i * 4 + 2]);
                    float right = Math.Min(1, boxes[i * 4 + 3]);
                    if (right <= left || bottom <= top) continue;
                    detections.Add(new Detection {
                        ClassId = kind, Score = scores[i],
                        Box = new RectangleF(area.X + left * area.Width, area.Y + top * area.Height,
                            (right - left) * area.Width, (bottom - top) * area.Height)
                    });
                }
            }
            return detections;
        }

        public void Dispose() { session.Dispose(); }
    }
}
