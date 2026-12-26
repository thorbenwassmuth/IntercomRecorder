using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IntercomRecorder
{
    // Writes an MJPEG AVI without decoding or recompressing the camera's JPEG frames.
    internal sealed class AviWriter : IDisposable
    {
        private struct IndexEntry
        {
            public uint Offset;
            public uint Size;
        }

        private readonly FileStream stream;
        private readonly BinaryWriter writer;
        private readonly List<IndexEntry> index = new List<IndexEntry>();
        private readonly string temporaryPath;
        private readonly string finalPath;
        private readonly long riffSizePosition;
        private readonly long moviSizePosition;
        private readonly long moviFourCcPosition;
        private readonly long aviFrameCountPosition;
        private readonly long streamFrameCountPosition;
        private readonly long aviBufferSizePosition;
        private readonly long streamBufferSizePosition;
        private uint maxFrameSize;
        private bool closed;

        public uint FrameCount { get { return (uint)index.Count; } }
        public long BytesWritten { get { return stream.Length; } }
        public string FinalPath { get { return finalPath; } }

        public AviWriter(string path, int width, int height, int fps)
        {
            if (width < 1 || height < 1 || width > 32767 || height > 32767)
                throw new ArgumentOutOfRangeException("width/height");
            if (fps < 1 || fps > 60)
                throw new ArgumentOutOfRangeException("fps");

            finalPath = path;
            temporaryPath = path + ".part";
            stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            writer = new BinaryWriter(stream, Encoding.ASCII);

            FourCc("RIFF");
            riffSizePosition = stream.Position;
            writer.Write((uint)0);
            FourCc("AVI ");

            FourCc("LIST");
            long hdrlSizePosition = stream.Position;
            writer.Write((uint)0);
            FourCc("hdrl");

            FourCc("avih");
            writer.Write((uint)56);
            writer.Write((uint)(1000000 / fps));
            writer.Write((uint)0); // maximum bytes per second, optional
            writer.Write((uint)0); // padding granularity
            writer.Write((uint)0x10); // AVIF_HASINDEX
            aviFrameCountPosition = stream.Position;
            writer.Write((uint)0);
            writer.Write((uint)0); // initial frames
            writer.Write((uint)1); // streams
            aviBufferSizePosition = stream.Position;
            writer.Write((uint)0);
            writer.Write((uint)width);
            writer.Write((uint)height);
            for (int i = 0; i < 4; i++) writer.Write((uint)0);

            FourCc("LIST");
            long strlSizePosition = stream.Position;
            writer.Write((uint)0);
            FourCc("strl");

            FourCc("strh");
            writer.Write((uint)56);
            FourCc("vids");
            FourCc("MJPG");
            writer.Write((uint)0); // flags
            writer.Write((ushort)0); // priority
            writer.Write((ushort)0); // language
            writer.Write((uint)0); // initial frames
            writer.Write((uint)1); // scale
            writer.Write((uint)fps); // rate
            writer.Write((uint)0); // start
            streamFrameCountPosition = stream.Position;
            writer.Write((uint)0);
            streamBufferSizePosition = stream.Position;
            writer.Write((uint)0);
            writer.Write((uint)0xffffffff); // default quality
            writer.Write((uint)0); // variable-size samples
            writer.Write((short)0);
            writer.Write((short)0);
            writer.Write((short)width);
            writer.Write((short)height);

            FourCc("strf");
            writer.Write((uint)40);
            writer.Write((uint)40); // BITMAPINFOHEADER size
            writer.Write(width);
            writer.Write(height);
            writer.Write((ushort)1); // planes
            writer.Write((ushort)24); // bit depth
            FourCc("MJPG");
            writer.Write((uint)0); // compressed size varies
            writer.Write(0);
            writer.Write(0);
            writer.Write((uint)0);
            writer.Write((uint)0);

            PatchSize(strlSizePosition);
            PatchSize(hdrlSizePosition);

            FourCc("LIST");
            moviSizePosition = stream.Position;
            writer.Write((uint)0);
            moviFourCcPosition = stream.Position;
            FourCc("movi");
        }

        private void FourCc(string value)
        {
            writer.Write(Encoding.ASCII.GetBytes(value));
        }

        private void PatchUInt32(long position, uint value)
        {
            long end = stream.Position;
            stream.Position = position;
            writer.Write(value);
            stream.Position = end;
        }

        private void PatchSize(long sizePosition)
        {
            PatchUInt32(sizePosition, checked((uint)(stream.Position - sizePosition - 4)));
        }

        public void AddFrame(byte[] jpeg)
        {
            if (closed) throw new ObjectDisposedException("AviWriter");
            if (jpeg == null || jpeg.Length < 4 || jpeg[0] != 0xff || jpeg[1] != 0xd8 ||
                jpeg[jpeg.Length - 2] != 0xff || jpeg[jpeg.Length - 1] != 0xd9)
                throw new InvalidDataException("Kein vollständiges JPEG-Bild.");
            if (stream.Position + jpeg.Length + 16L * (index.Count + 1) > 1900000000L)
                throw new IOException("AVI-Segment ist voll.");

            uint offset = checked((uint)(stream.Position - moviFourCcPosition));
            FourCc("00dc");
            writer.Write((uint)jpeg.Length);
            writer.Write(jpeg);
            if ((jpeg.Length & 1) != 0) writer.Write((byte)0);
            index.Add(new IndexEntry { Offset = offset, Size = (uint)jpeg.Length });
            if (jpeg.Length > maxFrameSize) maxFrameSize = (uint)jpeg.Length;
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            try
            {
                PatchSize(moviSizePosition);
                FourCc("idx1");
                writer.Write(checked((uint)(16L * index.Count)));
                foreach (IndexEntry entry in index)
                {
                    FourCc("00dc");
                    writer.Write((uint)0x10); // keyframe
                    writer.Write(entry.Offset);
                    writer.Write(entry.Size);
                }
                PatchUInt32(aviFrameCountPosition, FrameCount);
                PatchUInt32(streamFrameCountPosition, FrameCount);
                PatchUInt32(aviBufferSizePosition, maxFrameSize);
                PatchUInt32(streamBufferSizePosition, maxFrameSize);
                PatchSize(riffSizePosition);
                writer.Flush();
                stream.Flush(true);
            }
            finally
            {
                writer.Dispose();
            }
            if (FrameCount > 0)
                File.Move(temporaryPath, finalPath);
            else
                File.Delete(temporaryPath);
        }

        public void Dispose()
        {
            Close();
        }

        // Fixed header positions of the files written by this class.
        private const int AviFramesOffset = 48, AviBufferOffset = 60, StreamFramesOffset = 140,
            StreamBufferOffset = 144, MoviSizeOffset = 216, MoviFourCcOffset = 220, FirstChunkOffset = 224;

        // Repairs a segment that was never closed (crash, power loss, forced shutdown):
        // keeps every complete frame and adds the index and the frame counts.
        internal static int Repair(string partPath, string finalPath)
        {
            int frames;
            using (FileStream file = new FileStream(partPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                byte[] header = new byte[FirstChunkOffset];
                if (file.Length < FirstChunkOffset || file.Read(header, 0, header.Length) != header.Length ||
                    Text(header, 0) != "RIFF" || Text(header, 8) != "AVI " || Text(header, 24) != "avih" ||
                    Text(header, 100) != "strh" || Text(header, MoviFourCcOffset) != "movi")
                    throw new InvalidDataException("Unbekannter AVI-Aufbau.");
                List<IndexEntry> index = new List<IndexEntry>();
                uint maxFrame = 0;
                long position = FirstChunkOffset;
                byte[] chunk = new byte[10];
                while (position + 10 <= file.Length)
                {
                    file.Position = position;
                    if (file.Read(chunk, 0, 10) != 10 || Text(chunk, 0) != "00dc") break;
                    uint size = BitConverter.ToUInt32(chunk, 4);
                    if (size < 4 || position + 8 + size > file.Length || chunk[8] != 0xff || chunk[9] != 0xd8) break;
                    index.Add(new IndexEntry { Offset = (uint)(position - MoviFourCcOffset), Size = size });
                    if (size > maxFrame) maxFrame = size;
                    position += 8 + size + (size & 1);
                }
                if (index.Count == 0) throw new InvalidDataException("Der Clip enthält kein vollständiges Bild.");
                file.SetLength(position);
                file.Position = position;
                BinaryWriter writer = new BinaryWriter(file, Encoding.ASCII);
                writer.Write(Encoding.ASCII.GetBytes("idx1"));
                writer.Write((uint)(16 * index.Count));
                foreach (IndexEntry entry in index)
                {
                    writer.Write(Encoding.ASCII.GetBytes("00dc"));
                    writer.Write((uint)0x10);
                    writer.Write(entry.Offset);
                    writer.Write(entry.Size);
                }
                long end = file.Position;
                Patch(writer, MoviSizeOffset, (uint)(position - MoviFourCcOffset));
                Patch(writer, AviFramesOffset, (uint)index.Count);
                Patch(writer, StreamFramesOffset, (uint)index.Count);
                Patch(writer, AviBufferOffset, maxFrame);
                Patch(writer, StreamBufferOffset, maxFrame);
                Patch(writer, 4, (uint)(end - 8));
                writer.Flush();
                file.Flush(true);
                frames = index.Count;
            }
            File.Move(partPath, finalPath);
            return frames;
        }

        private static string Text(byte[] data, int offset) { return Encoding.ASCII.GetString(data, offset, 4); }

        private static void Patch(BinaryWriter writer, long position, uint value)
        {
            writer.BaseStream.Position = position;
            writer.Write(value);
        }
    }
}
