using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class PrintSpoolMonitor : IDisposable
{
    private readonly Action<DateTime, Dictionary<string, string>, byte[]?, string?, string?, bool> publish;
    private readonly ConcurrentQueue<string> queue = new();
    private readonly Dictionary<string, DateTime> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> captured = new(StringComparer.OrdinalIgnoreCase);
    private readonly string directory;
    private FileSystemWatcher? watcher;
    private int maxBytes = 1048576;
    private string status = "disabled";

    public PrintSpoolMonitor(Action<DateTime, Dictionary<string, string>, byte[]?, string?, string?, bool> publish)
    {
        this.publish = publish;
        directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "spool", "PRINTERS");
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy)
    {
        if (policy?.Allows("print") != true || !policy.PrintShadowEnabled)
        {
            DisposeWatcher();
            pending.Clear();
            queue.Clear();
            captured.Clear();
            status = "disabled";
            return;
        }
        maxBytes = policy.EffectiveShadowMaxBytes;
        if (watcher is null)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    status = "print-spool-unavailable";
                    return;
                }
                var next = new FileSystemWatcher(directory, "*.SPL")
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 16384
                };
                next.Created += (_, args) => Enqueue(args.FullPath);
                next.Changed += (_, args) => Enqueue(args.FullPath);
                next.Error += (_, _) => status = "print-spool-unavailable";
                next.EnableRaisingEvents = true;
                watcher = next;
                status = "ready";
            }
            catch (UnauthorizedAccessException)
            {
                status = "print-spool-access-denied";
                return;
            }
            catch (Exception exception) when (exception is IOException or ArgumentException)
            {
                status = "print-spool-unavailable";
                return;
            }
        }
        foreach (var path in captured.Keys.Where(path => !File.Exists(path)).ToArray())
            captured.Remove(path);
        while (queue.TryDequeue(out var path))
        {
            if (!captured.ContainsKey(path) && !pending.ContainsKey(path) && pending.Count < 64)
                pending[path] = DateTime.UtcNow;
        }
        var now = DateTime.UtcNow;
        foreach (var pair in pending.ToArray())
        {
            if (!File.Exists(pair.Key))
            {
                if (now - pair.Value > TimeSpan.FromSeconds(2))
                    pending.Remove(pair.Key);
                continue;
            }
            var info = new FileInfo(pair.Key);
            if (info.Length <= 0)
            {
                if (now - pair.Value > TimeSpan.FromSeconds(5))
                    pending.Remove(pair.Key);
                continue;
            }
            if (TryCapture(pair.Key, now))
            {
                pending.Remove(pair.Key);
                captured[pair.Key] = now;
            }
            else if (now - pair.Value > TimeSpan.FromSeconds(5))
            {
                pending.Remove(pair.Key);
            }
        }
    }

    private void Enqueue(string path)
    {
        if (queue.Count < 128)
            queue.Enqueue(path);
    }

    private bool TryCapture(string path, DateTime at)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
                return false;
            var limit = (int)Math.Min(info.Length, maxBytes);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
            var data = new byte[limit];
            var read = stream.ReadAtLeast(data, limit, throwOnEndOfStream: false);
            if (read <= 0)
                return false;
            var content = read == data.Length ? data : data[..read];
            var name = info.Name.Length <= 160 ? info.Name : info.Name[^160..];
            var context = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["fileName"] = name,
                ["fileSize"] = info.Length.ToString(CultureInfo.InvariantCulture),
                ["mediaType"] = "application/octet-stream"
            };
            publish(at, context, content, name, "application/octet-stream", info.Length >= maxBytes || info.Length > read);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException)
        {
            // Spool files are short-lived and locked while the job is being written.
            return false;
        }
    }

    public void Dispose() => DisposeWatcher();

    private void DisposeWatcher()
    {
        if (watcher is null)
            return;
        try { watcher.EnableRaisingEvents = false; watcher.Dispose(); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
        watcher = null;
        status = "disabled";
    }
}
