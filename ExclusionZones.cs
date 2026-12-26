using System;
using System.Collections.Generic;
using System.Drawing;

namespace IntercomRecorder
{
    // Coordinates are ten-thousandths of the complete camera image, so areas
    // remain aligned when the stream resolution changes.
    public sealed class ExcludedArea
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        public ExcludedArea Copy()
        { return new ExcludedArea { X = X, Y = Y, Width = Width, Height = Height }; }

        public RectangleF ToImageRectangle(int imageWidth, int imageHeight)
        {
            return new RectangleF(X * imageWidth / 10000f,
                Y * imageHeight / 10000f,
                Width * imageWidth / 10000f,
                Height * imageHeight / 10000f);
        }
    }

    internal static class ZoneFilter
    {
        public static bool Contains(List<ExcludedArea> areas, float x, float y)
        {
            if (areas == null) return false;
            foreach (ExcludedArea area in areas)
                if (area != null && area.Width > 0 && area.Height > 0 &&
                    x >= area.X && y >= area.Y &&
                    x < area.X + area.Width && y < area.Y + area.Height)
                    return true;
            return false;
        }

        public static bool[] MakeSampleMask(List<ExcludedArea> areas, int width, int height)
        {
            bool[] mask = new bool[width * height];
            if (areas == null || areas.Count == 0) return mask;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    mask[y * width + x] = Contains(areas,
                        (x + 0.5f) * 10000f / width,
                        (y + 0.5f) * 10000f / height);
            return mask;
        }

        public static bool CoversDetection(List<ExcludedArea> areas,
            RectangleF box, int imageWidth, int imageHeight)
        {
            if (areas == null || areas.Count == 0) return false;
            float cx = (box.Left + box.Width / 2) * 10000f / imageWidth;
            float cy = (box.Top + box.Height / 2) * 10000f / imageHeight;
            if (Contains(areas, cx, cy)) return true;
            float bx1 = box.Left * 10000f / imageWidth;
            float by1 = box.Top * 10000f / imageHeight;
            float bx2 = box.Right * 10000f / imageWidth;
            float by2 = box.Bottom * 10000f / imageHeight;
            float boxArea = Math.Max(1, (bx2 - bx1) * (by2 - by1));
            float covered = 0;
            foreach (ExcludedArea area in areas)
            {
                if (area == null || area.Width <= 0 || area.Height <= 0) continue;
                float width = Math.Max(0, Math.Min(bx2, area.X + area.Width) - Math.Max(bx1, area.X));
                float height = Math.Max(0, Math.Min(by2, area.Y + area.Height) - Math.Max(by1, area.Y));
                covered += width * height;
            }
            return covered >= boxArea * 0.5f;
        }
    }
}
