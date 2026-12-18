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
    private readonly string directory;
    private FileSystemWatcher? watcher;
    private int maxBytes = 1048576;
    private int policyVersion;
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
            status = "disabled";
            return;
        }
        maxBytes = policy.EffectiveShadowMaxBytes;
        policyVersion = policy.Version;
        if (watcher is null)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    status = "print-spool-unavailable";
                    return;
                }
                watcher = new FileSystemWatcher(directory, "*.SPL")
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 16384
                };
                watcher.Created += (_, args) => Enqueue(args.FullPath);
                watcher.Changed += (_, args) => Enqueue(args.FullPath);
                watcher.Error += (_, _) => status = "print-spool-unavailable";
                watcher.EnableRaisingEvents = true;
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
        while (queue.TryDequeue(out var path))
        {
            if (!pending.ContainsKey(path) && pending.Count < 64)
                pending[path] = DateTime.UtcNow.AddMilliseconds(350);
        }
        var now = DateTime.UtcNow;
        foreach (var pair in pending.Where(item => item.Value <= now).ToArray())
        {
            pending.Remove(pair.Key);
            Capture(pair.Key, now);
        }
    }

    private void Enqueue(string path)
    {
        if (queue.Count < 128)
            queue.Enqueue(path);
    }

    private void Capture(string path, DateTime at)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
                return;
            var limit = (int)Math.Min(info.Length, maxBytes);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
            var data = new byte[limit];
            var read = stream.ReadAtLeast(data, limit, throwOnEndOfStream: false);
            if (read <= 0)
                return;
            var content = read == data.Length ? data : data[..read];
            var context = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["fileName"] = info.Name,
                ["fileSize"] = info.Length.ToString(CultureInfo.InvariantCulture),
                ["mediaType"] = "application/octet-stream"
            };
            publish(at, context, content, info.Name, "application/octet-stream", info.Length > read);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException)
        {
            // Spool files are short-lived and locked while the job is being written.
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
