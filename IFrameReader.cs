using System;

namespace IntercomRecorder
{
    internal interface IFrameReader
    {
        void ReadFrames(Action<byte[]> onFrame);
        void Stop();
    }
}
