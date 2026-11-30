using static SharpAgent.Core.VoiceRecorder;

namespace SharpAgent.Core;

static class SpeechPlayback
{
    [DllImport("winmm.dll")] static extern int waveOutOpen(out nint device, int deviceId, ref WaveFormat format, nint callback, nint instance, int flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(nint device, nint header, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(nint device, nint header, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(nint device, nint header, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(nint device);
    [DllImport("winmm.dll")] static extern int waveOutClose(nint device);

    internal static void Play(short[] pcm, int rate, CancellationToken ct, TalkAudio? capture, Action? started)
    {
        ct.ThrowIfCancellationRequested();
        using var signal = new AutoResetEvent(false);
        var format = new WaveFormat
            { FormatTag = 1, Channels = 1, SamplesPerSecond = rate, AverageBytesPerSecond = rate * 2, BlockAlign = 2, BitsPerSample = 16 };
        Check(waveOutOpen(out var device, WaveMapper, ref format, signal.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent));
        nint header = 0;
        GCHandle pinned = default;
        bool prepared = false;
        try
        {
            pinned = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            header = Marshal.AllocHGlobal(HeaderSize);
            Marshal.StructureToPtr(new WaveHeader { Data = pinned.AddrOfPinnedObject(), BufferLength = pcm.Length * sizeof(short) }, header, false);
            Check(waveOutPrepareHeader(device, header, HeaderSize));
            prepared = true;
            started?.Invoke();
            capture?.BeginPlayback(pcm, rate);
            ct.ThrowIfCancellationRequested();
            Check(waveOutWrite(device, header, HeaderSize));
            WaitHandle[] events = [signal, ct.WaitHandle];
            while ((Marshal.ReadInt32(header, FlagsOffset) & HeaderDone) == 0)
                if (WaitHandle.WaitAny(events) == 1) ct.ThrowIfCancellationRequested();
        }
        finally
        {
            if (prepared)
            {
                if ((Marshal.ReadInt32(header, FlagsOffset) & HeaderDone) == 0) waveOutReset(device);
                waveOutUnprepareHeader(device, header, HeaderSize);
                capture?.EndPlayback();
            }
            waveOutClose(device);
            Marshal.FreeHGlobal(header);
            if (pinned.IsAllocated) pinned.Free();
        }
    }

    static void Check(int result)
    {
        if (result != 0) throw new IOException($"Не удалось воспроизвести звук. Код Windows: {result}.");
    }
}
