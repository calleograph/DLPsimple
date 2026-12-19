using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class MicrophoneRecorder
{
    private const uint WaveMapper = uint.MaxValue;
    private const uint WhdrDone = 0x1;

    internal sealed record Result(byte[] Pcm, int DurationMs, int SampleRate);

    public static Result? Record(int durationMs, int sampleRate, int maxBytes, CancellationToken token)
    {
        durationMs = Math.Clamp(durationMs, 1000, 60_000);
        sampleRate = Math.Clamp(sampleRate, 8000, 48000);
        maxBytes = Math.Clamp(maxBytes, 65_536, MediaContainer.MaxBytes);
        var available = Math.Max(2, (maxBytes - 44) & ~1);
        var wanted = (int)Math.Min((long)durationMs * sampleRate * 2, available);
        if (wanted < 2)
            return null;
        var actualMs = Math.Max(1, (int)Math.Round(wanted / (sampleRate * 2.0) * 1000));
        if (Environment.GetEnvironmentVariable("DLPSIMPLE_MIC_TEST_TONE") == "1")
            return new Result(MediaContainer.TonePcm(actualMs, sampleRate), actualMs, sampleRate);

        var data = IntPtr.Zero;
        var headerPointer = IntPtr.Zero;
        var handle = IntPtr.Zero;
        var prepared = false;
        try
        {
            var format = new WaveFormatEx
            {
                FormatTag = 1,
                Channels = 1,
                SamplesPerSec = (uint)sampleRate,
                AvgBytesPerSec = (uint)(sampleRate * 2),
                BlockAlign = 2,
                BitsPerSample = 16,
                Size = 0
            };
            if (waveInOpen(out handle, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0 || handle == IntPtr.Zero)
                return null;
            data = Marshal.AllocHGlobal(wanted);
            headerPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHdr>());
            var header = new WaveHdr { lpData = data, dwBufferLength = (uint)wanted };
            Marshal.StructureToPtr(header, headerPointer, false);
            if (waveInPrepareHeader(handle, headerPointer, (uint)Marshal.SizeOf<WaveHdr>()) != 0)
                return null;
            prepared = true;
            if (waveInAddBuffer(handle, headerPointer, (uint)Marshal.SizeOf<WaveHdr>()) != 0 ||
                waveInStart(handle) != 0)
                return null;
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < actualMs + 250 && !token.IsCancellationRequested)
            {
                Thread.Sleep(40);
                var current = Marshal.PtrToStructure<WaveHdr>(headerPointer);
                if ((current.dwFlags & WhdrDone) != 0 || current.dwBytesRecorded >= wanted)
                    break;
            }
            waveInStop(handle);
            waveInReset(handle);
            var completed = Marshal.PtrToStructure<WaveHdr>(headerPointer);
            var recorded = (int)Math.Min(completed.dwBytesRecorded, (uint)wanted) & ~1;
            if (recorded < 2 || token.IsCancellationRequested)
                return null;
            var pcm = new byte[recorded];
            Marshal.Copy(data, pcm, 0, recorded);
            return new Result(pcm, Math.Max(1, (int)Math.Round(recorded / (sampleRate * 2.0) * 1000)), sampleRate);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                if (prepared)
                    waveInUnprepareHeader(handle, headerPointer, (uint)Marshal.SizeOf<WaveHdr>());
                waveInClose(handle);
            }
            if (headerPointer != IntPtr.Zero) Marshal.FreeHGlobal(headerPointer);
            if (data != IntPtr.Zero) Marshal.FreeHGlobal(data);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(out IntPtr handle, uint device, ref WaveFormatEx format,
        IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr handle);
}
