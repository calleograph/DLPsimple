using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DLPsimple.Client;

internal sealed record MediaFrame(int TimestampMs, byte[] Jpeg);

// Self-contained recording package: MJPEG frames with timestamps, playable by the console without native codecs.
internal static class MediaContainer
{
    public const string VideoFormat = "dlpmedia";
    public const string AudioFormat = "wav";
    public const string VideoMediaType = "application/vnd.dlpsimple.media";
    public const string AudioMediaType = "audio/wav";
    public const int MaxBytes = 8 * 1024 * 1024;

    public static byte[] BuildVideo(int width, int height, int durationMs, IReadOnlyList<MediaFrame> frames)
    {
        if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || durationMs is <= 0 or > 3_600_000 ||
            frames.Count is <= 0 or > 100_000 || frames.Any(frame => frame.Jpeg.Length is 0 or > MaxBytes ||
                frame.TimestampMs < 0 || frame.TimestampMs > durationMs))
            throw new ArgumentException("Недопустимые параметры видеозаписи.");
        var header = JsonSerializer.SerializeToUtf8Bytes(new
        {
            width, height, durationMs, frameCount = frames.Count
        }, JsonSerializerOptions.Web);
        if (header.Length > ushort.MaxValue)
            throw new ArgumentException("Слишком большой заголовок видеозаписи.");
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Encoding.ASCII.GetBytes("DLP1"));
            writer.Write((byte)1);
            writer.Write((byte)1);
            writer.Write((ushort)header.Length);
            writer.Write(header);
            foreach (var frame in frames)
            {
                writer.Write(checked((uint)frame.TimestampMs));
                writer.Write(checked((uint)frame.Jpeg.Length));
                writer.Write(frame.Jpeg);
            }
        }
        if (buffer.Length > MaxBytes)
            throw new ArgumentException("Видеозапись превышает допустимый размер.");
        return buffer.ToArray();
    }

    public static byte[] BuildWav(byte[] pcm, int sampleRate)
    {
        if (sampleRate is < 8000 or > 48000 || pcm.Length == 0 || pcm.Length % 2 != 0)
            throw new ArgumentException("Недопустимые параметры звукозаписи.");
        using var buffer = new MemoryStream(44 + pcm.Length);
        using (var writer = new BinaryWriter(buffer, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + pcm.Length);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((ushort)1);
            writer.Write((ushort)1);
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2);
            writer.Write((ushort)2);
            writer.Write((ushort)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(pcm.Length);
            writer.Write(pcm);
        }
        return buffer.ToArray();
    }

    public static byte[] TonePcm(int durationMs, int sampleRate)
    {
        var samples = (int)Math.Round(durationMs / 1000.0 * sampleRate, MidpointRounding.AwayFromZero);
        var pcm = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 8000);
            pcm[i * 2] = (byte)(value & 0xFF);
            pcm[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return pcm;
    }

    public static string FileName(string category, DateTime occurredAt) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{category}-{occurredAt:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid():N}.{(category == "microphone" ? "wav" : "dlpmedia")}");
}
