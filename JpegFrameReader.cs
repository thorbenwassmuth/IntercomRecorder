using System;
using System.IO;

namespace IntercomRecorder
{
    internal static class JpegFrameReader
    {
        public static void Read(Stream input, Func<bool> stopped, Action<byte[]> onFrame)
        {
            using (MemoryStream image = new MemoryStream(200000))
            {
                byte[] buffer = new byte[32768];
                bool inImage = false;
                int previous = -1;
                int count;
                while (!stopped() && (count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < count && !stopped(); i++)
                    {
                        int current = buffer[i];
                        if (!inImage)
                        {
                            if (previous == 0xff && current == 0xd8)
                            {
                                image.SetLength(0);
                                image.WriteByte(0xff);
                                image.WriteByte(0xd8);
                                inImage = true;
                            }
                        }
                        else
                        {
                            image.WriteByte((byte)current);
                            if (image.Length > 6000000)
                                throw new InvalidDataException("Ein Videobild ist größer als 6 MB.");
                            if (previous == 0xff && current == 0xd9)
                            {
                                onFrame(image.ToArray());
                                image.SetLength(0);
                                inImage = false;
                            }
                        }
                        previous = current;
                    }
                }
            }
        }
    }
}
