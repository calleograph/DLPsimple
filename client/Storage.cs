using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace DLPsimple.Client;

internal sealed record Enrollment(Guid DeviceId, string DeviceToken);
internal sealed record RegisteredClient(Enrollment Credentials, Uri Origin);
internal sealed record ScreenCapture(Guid Id, DateTime OccurredAt, string Account, byte[] Image);
internal sealed record ShadowCopy(Guid Id, Guid EventId, string Category, string FileName, string MediaType, byte[] Data, bool Truncated, DateTime OccurredAt);
internal sealed record MediaRecording(Guid Id, Guid EventId, string Category, string FileName, string MediaType, string Format, int DurationMs, int Width, int Height, int Frames, byte[] Data, DateTime OccurredAt);
internal sealed record CachedPolicy(Guid DeviceId, ClientPolicy Policy, DateTime Since, DateTime ReceivedAt);

internal static class CachedPolicyTransition
{
    internal static CachedPolicy Next(CachedPolicy? previous, Guid deviceId, ClientPolicy policy, DateTime now) =>
        previous is { } prior && prior.DeviceId == deviceId
            ? new CachedPolicy(deviceId, policy, prior.Since, now)
            : new CachedPolicy(deviceId, policy, now, now);
}

[SupportedOSPlatform("windows")]
internal sealed class Storage
{
    internal const int MaxQueue = 5000;
    private const int MaxCaptureBytes = 32 * 1024 * 1024;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DLPsimple.Client.v1");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string root;
    private readonly string queue;
    private readonly object gate = new();
    private int count;

    public Storage(string root)
    {
        this.root = root;
        queue = Path.Combine(root, "queue");
        Directory.CreateDirectory(queue);
        foreach (var temp in Directory.EnumerateFiles(root, "*.tmp").Concat(Directory.EnumerateFiles(queue, "*.tmp")))
            File.Delete(temp);
        count = Directory.EnumerateFiles(queue, "*.event").Count();
    }

    public int Count
    {
        get { lock (gate) return count; }
    }

    public int CaptureCount
    {
        get { lock (gate) return Directory.EnumerateFiles(queue, "*.capture").Count(); }
    }

    public int ShadowCount
    {
        get { lock (gate) return Directory.EnumerateFiles(queue, "*.shadow").Count(); }
    }

    public int RecordingCount
    {
        get { lock (gate) return Directory.EnumerateFiles(queue, "*.recording").Count(); }
    }

    public bool HasQuarantinedEvents
    {
        get { lock (gate) return Directory.EnumerateFiles(queue, "*.bad").Any(); }
    }

    public T? ReadState<T>(string file) where T : class
    {
        var path = Path.Combine(root, file);
        lock (gate)
            return File.Exists(path) ? Read<T>(path) : null;
    }

    public void WriteState<T>(string file, T state)
    {
        lock (gate)
            Write(Path.Combine(root, file), state);
    }

    public bool Add(ClientEvent entry)
    {
        var path = Path.Combine(queue, FormattableString.Invariant($"{entry.OccurredAt.Ticks:D19}-{entry.Id:N}.event"));
        lock (gate)
        {
            if (File.Exists(path))
                return true;
            if (count >= MaxQueue)
                return false;

            Write(path, entry);
            count++;
            return true;
        }
    }

    public List<(string Path, ClientEvent Event)> Peek(int limit)
    {
        lock (gate)
        {
            var batch = new List<(string, ClientEvent)>();
            foreach (var path in Directory.EnumerateFiles(queue, "*.event").Order(StringComparer.Ordinal))
            {
                try
                {
                    batch.Add((path, Read<ClientEvent>(path)));
                }
                catch (Exception exception) when (exception is CryptographicException or JsonException)
                {
                    File.Move(path, Path.ChangeExtension(path, ".bad"), overwrite: true);
                    count--;
                    continue;
                }

                if (batch.Count >= limit)
                    break;
            }
            return batch;
        }
    }

    public bool Add(ScreenCapture capture)
    {
        var path = Path.Combine(queue, FormattableString.Invariant($"{capture.OccurredAt.Ticks:D19}-{capture.Id:N}.capture"));
        lock (gate)
        {
            if (File.Exists(path))
                return true;
            var captures = Directory.EnumerateFiles(queue, "*.capture").Order(StringComparer.Ordinal).ToList();
            var bytes = captures.Sum(path => new FileInfo(path).Length);
            while (captures.Count > 0 && (captures.Count >= 64 || bytes + capture.Image.Length > MaxCaptureBytes))
            {
                bytes -= new FileInfo(captures[0]).Length;
                File.Delete(captures[0]);
                captures.RemoveAt(0);
            }
            Write(path, capture);
            return true;
        }
    }

    public List<(string Path, ScreenCapture Capture)> PeekCaptures(int limit)
    {
        lock (gate)
        {
            var batch = new List<(string, ScreenCapture)>();
            foreach (var path in Directory.EnumerateFiles(queue, "*.capture").Order(StringComparer.Ordinal))
            {
                try
                {
                    batch.Add((path, Read<ScreenCapture>(path)));
                }
                catch (Exception exception) when (exception is CryptographicException or JsonException)
                {
                    File.Move(path, Path.ChangeExtension(path, ".bad"), overwrite: true);
                }
                if (batch.Count >= limit)
                    break;
            }
            return batch;
        }
    }

    public void Acknowledge(List<(string Path, ScreenCapture Capture)> batch)
    {
        lock (gate)
        {
            foreach (var (path, _) in batch)
                File.Delete(path);
        }
    }

    public void ClearCaptures()
    {
        lock (gate)
        {
            foreach (var path in Directory.EnumerateFiles(queue, "*.capture"))
                File.Delete(path);
        }
    }

    public bool Add(ShadowCopy shadow)
    {
        var path = Path.Combine(queue, FormattableString.Invariant($"{shadow.OccurredAt.Ticks:D19}-{shadow.Id:N}.shadow"));
        lock (gate)
        {
            if (File.Exists(path))
                return true;
            var items = Directory.EnumerateFiles(queue, "*.shadow").Order(StringComparer.Ordinal).ToList();
            var bytes = items.Sum(item => new FileInfo(item).Length);
            while (items.Count > 0 && (items.Count >= 64 || bytes + shadow.Data.Length > 32 * 1024 * 1024))
            {
                bytes -= new FileInfo(items[0]).Length;
                File.Delete(items[0]);
                items.RemoveAt(0);
            }
            Write(path, shadow);
            return true;
        }
    }

    public List<(string Path, ShadowCopy Shadow)> PeekShadows(int limit)
    {
        lock (gate)
        {
            var batch = new List<(string, ShadowCopy)>();
            foreach (var path in Directory.EnumerateFiles(queue, "*.shadow").Order(StringComparer.Ordinal))
            {
                try
                {
                    batch.Add((path, Read<ShadowCopy>(path)));
                }
                catch (Exception exception) when (exception is CryptographicException or JsonException)
                {
                    File.Move(path, Path.ChangeExtension(path, ".bad"), overwrite: true);
                }
                if (batch.Count >= limit)
                    break;
            }
            return batch;
        }
    }

    public void AcknowledgeShadows(List<(string Path, ShadowCopy Shadow)> batch)
    {
        lock (gate)
        {
            foreach (var (path, _) in batch)
                File.Delete(path);
        }
    }

    public void ClearShadows()
    {
        lock (gate)
        {
            foreach (var path in Directory.EnumerateFiles(queue, "*.shadow"))
                File.Delete(path);
        }
    }

    public bool Add(MediaRecording recording)
    {
        var path = Path.Combine(queue, FormattableString.Invariant($"{recording.OccurredAt.Ticks:D19}-{recording.Id:N}.recording"));
        lock (gate)
        {
            if (File.Exists(path))
                return true;
            var items = Directory.EnumerateFiles(queue, "*.recording").Order(StringComparer.Ordinal).ToList();
            var bytes = items.Sum(item => new FileInfo(item).Length);
            while (items.Count > 0 && (items.Count >= 64 || bytes + recording.Data.Length > 256L * 1024 * 1024))
            {
                bytes -= new FileInfo(items[0]).Length;
                File.Delete(items[0]);
                items.RemoveAt(0);
            }
            Write(path, recording);
            return true;
        }
    }

    public List<(string Path, MediaRecording Recording)> PeekRecordings(int limit)
    {
        lock (gate)
        {
            var batch = new List<(string, MediaRecording)>();
            foreach (var path in Directory.EnumerateFiles(queue, "*.recording").Order(StringComparer.Ordinal))
            {
                try { batch.Add((path, Read<MediaRecording>(path))); }
                catch (Exception exception) when (exception is CryptographicException or JsonException)
                {
                    File.Move(path, Path.ChangeExtension(path, ".bad"), overwrite: true);
                }
                if (batch.Count >= limit)
                    break;
            }
            return batch;
        }
    }

    public void AcknowledgeRecordings(List<(string Path, MediaRecording Recording)> batch)
    {
        lock (gate)
        {
            foreach (var (path, _) in batch)
                File.Delete(path);
        }
    }

    public void ClearRecordings()
    {
        lock (gate)
        {
            foreach (var path in Directory.EnumerateFiles(queue, "*.recording"))
                File.Delete(path);
        }
    }

    public void Acknowledge(List<(string Path, ClientEvent Event)> batch)
    {
        lock (gate)
        {
            foreach (var (path, _) in batch)
            {
                File.Delete(path);
                count--;
            }
        }
    }

    private static T Read<T>(string path) =>
        JsonSerializer.Deserialize<T>(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser), Json)
        ?? throw new JsonException("Local state is empty");

    private static void Write<T>(string path, T data)
    {
        var contents = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(data, Json), Entropy, DataProtectionScope.CurrentUser);
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
