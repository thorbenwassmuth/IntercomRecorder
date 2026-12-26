using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;

namespace IntercomRecorder
{
    internal static class ImageTools
    {
        private static readonly ImageCodecInfo jpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(codec => codec.FormatID == ImageFormat.Jpeg.Guid);

        // Copies the pixels of a 24-bit area row by row into a compact array (width * 3 bytes
        // per row). Never reads beyond the locked area, whatever the image stride is.
        public static byte[] CopyPixels(Bitmap bitmap, Rectangle area)
        {
            int rowBytes = area.Width * 3;
            byte[] pixels = new byte[rowBytes * area.Height];
            BitmapData data = bitmap.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                for (int row = 0; row < area.Height; row++)
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, row * rowBytes, rowBytes);
            }
            finally { bitmap.UnlockBits(data); }
            return pixels;
        }

        public static float IoU(RectangleF a, RectangleF b)
        {
            RectangleF overlap = RectangleF.Intersect(a, b);
            if (overlap.Width <= 0 || overlap.Height <= 0) return 0;
            float shared = overlap.Width * overlap.Height;
            return shared / (a.Width * a.Height + b.Width * b.Height - shared);
        }

        // Share of a that lies inside b.
        public static float Containment(RectangleF a, RectangleF b)
        {
            RectangleF overlap = RectangleF.Intersect(a, b);
            if (overlap.Width <= 0 || overlap.Height <= 0 || a.Width <= 0 || a.Height <= 0) return 0;
            return overlap.Width * overlap.Height / (a.Width * a.Height);
        }

        public static byte[] Jpeg(Bitmap image, long quality)
        {
            using (MemoryStream output = new MemoryStream())
            {
                if (jpegCodec == null) image.Save(output, ImageFormat.Jpeg);
                else using (EncoderParameters parameters = new EncoderParameters(1))
                {
                    parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                    image.Save(output, jpegCodec, parameters);
                }
                return output.ToArray();
            }
        }

        // Square crop around a box with a relative margin, scaled to side x side.
        public static byte[] CropJpeg(Bitmap image, RectangleF box, float margin, int side)
        {
            float size = Math.Max(box.Width, box.Height) * (1 + 2 * margin);
            RectangleF square = new RectangleF(box.X + box.Width / 2 - size / 2,
                box.Y + box.Height / 2 - size / 2, size, size);
            using (Bitmap crop = new Bitmap(side, side, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(crop))
                {
                    g.Clear(Color.FromArgb(40, 44, 50));
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(image, new RectangleF(0, 0, side, side), square, GraphicsUnit.Pixel);
                }
                return Jpeg(crop, 85);
            }
        }

        // Event thumbnail: whole frame, at most maxWidth wide, object marked with a frame.
        public static byte[] Thumbnail(Bitmap image, RectangleF? box, Color marker, int maxWidth)
        {
            float scale = Math.Min(1f, maxWidth / (float)image.Width);
            int width = Math.Max(1, (int)Math.Round(image.Width * scale));
            int height = Math.Max(1, (int)Math.Round(image.Height * scale));
            using (Bitmap small = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(image, 0, 0, width, height);
                    if (box.HasValue)
                        using (Pen pen = new Pen(marker, 2))
                            g.DrawRectangle(pen, box.Value.X * scale, box.Value.Y * scale,
                                box.Value.Width * scale, box.Value.Height * scale);
                }
                return Jpeg(small, 78);
            }
        }

        public static Bitmap ScaledCopy(Bitmap image, int maxWidth)
        {
            float scale = Math.Min(1f, maxWidth / (float)image.Width);
            int width = Math.Max(1, (int)Math.Round(image.Width * scale));
            int height = Math.Max(1, (int)Math.Round(image.Height * scale));
            Bitmap copy = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(copy))
            {
                g.InterpolationMode = scale < 1f ? InterpolationMode.Bilinear : InterpolationMode.NearestNeighbor;
                g.DrawImage(image, 0, 0, width, height);
            }
            return copy;
        }

        public static Bitmap Load(byte[] jpeg)
        {
            if (jpeg == null || jpeg.Length == 0) return null;
            try
            {
                using (MemoryStream input = new MemoryStream(jpeg, false))
                using (Bitmap decoded = new Bitmap(input))
                    return new Bitmap(decoded);
            }
            catch (ArgumentException) { return null; }
        }

        public static Bitmap LoadFile(string path)
        {
            try { return File.Exists(path) ? Load(File.ReadAllBytes(path)) : null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        // Draws an image letterboxed into the target rectangle.
        public static void DrawFitted(Graphics g, Image image, Rectangle target)
        {
            if (image == null || target.Width <= 0 || target.Height <= 0) return;
            float scale = Math.Min(target.Width / (float)image.Width, target.Height / (float)image.Height);
            float width = image.Width * scale, height = image.Height * scale;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(image, target.X + (target.Width - width) / 2,
                target.Y + (target.Height - height) / 2, width, height);
        }
    }
}
