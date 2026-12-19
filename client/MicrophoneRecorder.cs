using System.Runtime.Versioning;
using NAudio.Wave;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class MicrophoneRecorder
{
    internal sealed record Result(byte[] Pcm, int DurationMs, int SampleRate);

    public static Result? Record(int durationMs, int sampleRate, int maxBytes, CancellationToken token)
    {
        durationMs = Math.Clamp(durationMs, 1000, 60_000);
        sampleRate = Math.Clamp(sampleRate, 8000, 48000);
        maxBytes = Math.Clamp(maxBytes, 65_536, MediaContainer.MaxBytes);
        var available = Math.Max(2, (maxBytes - 44) & ~1);
        var wanted = ((int)Math.Min((long)durationMs * sampleRate * 2 / 1000, available)) & ~1;
        if (wanted < 2)
            return null;
        var actualMs = Math.Max(1, (int)Math.Round(wanted / (sampleRate * 2.0) * 1000));
        if (Environment.GetEnvironmentVariable("DLPSIMPLE_MIC_TEST_TONE") == "1")
            return new Result(MediaContainer.TonePcm(actualMs, sampleRate), actualMs, sampleRate);
        WaveInEvent? waveIn = null;
        try
        {
            if (WaveIn.DeviceCount <= 0)
                return null;
            using var buffer = new MemoryStream(wanted);
            using var completed = new ManualResetEventSlim(false);
            var stopError = false;
            waveIn = new WaveInEvent
            {
                DeviceNumber = 0,
                WaveFormat = new WaveFormat(sampleRate, 16, 1),
                BufferMilliseconds = 100,
                NumberOfBuffers = 3
            };
            waveIn.DataAvailable += (_, args) =>
            {
                try
                {
                    lock (buffer)
                    {
                        var remaining = wanted - (int)buffer.Length;
                        if (remaining > 0)
                            buffer.Write(args.Buffer, 0, Math.Min(remaining, args.BytesRecorded));
                        if (buffer.Length >= wanted)
                            completed.Set();
                    }
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or ArgumentException)
                {
                    stopError = true;
                    completed.Set();
                }
            };
            waveIn.RecordingStopped += (_, args) =>
            {
                if (args.Exception is not null)
                    stopError = true;
                completed.Set();
            };
            waveIn.StartRecording();
            var deadline = Environment.TickCount64 + actualMs + 2000;
            while (!completed.IsSet && !token.IsCancellationRequested && Environment.TickCount64 < deadline)
                completed.Wait(50);
            if (!token.IsCancellationRequested)
            {
                try { waveIn.StopRecording(); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { }
                completed.Wait(TimeSpan.FromMilliseconds(1000));
            }
            if (stopError || token.IsCancellationRequested)
                return null;
            byte[] pcm;
            lock (buffer)
                pcm = buffer.ToArray();
            var usable = pcm.Length & ~1;
            if (usable < 2)
                return null;
            if (usable != pcm.Length)
                Array.Resize(ref pcm, usable);
            return new Result(pcm, Math.Max(1, (int)Math.Round(usable / (sampleRate * 2.0) * 1000)), sampleRate);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            try { waveIn?.Dispose(); }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
        }
    }
}
