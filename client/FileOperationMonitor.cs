using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using DLPsimple.AuditProtocol;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class FileOperationMonitor : IDisposable
{
    private sealed record RawEvent(WindowsFileScope Scope, string Kind, string Path, string? OldPath, DateTime At);
    private sealed record Pending(string Kind, WindowsFileScope Scope, DateTime Due);
    private sealed record Delayed(string Action, WindowsFileScope Scope, string Relative, string? Previous, DateTime Due);

    private readonly Action<string, DateTime, Dictionary<string, string>, byte[]?, string?, string?, bool, InitiatorInfo?> publish;
    private readonly Func<string, DateTime, string, InitiatorInfo?>? initiator;
    private readonly ConcurrentQueue<RawEvent> queue = new();
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly Dictionary<string, Pending> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Delayed> delayed = [];
    private readonly Dictionary<string, DateTime> lastChange = new(StringComparer.OrdinalIgnoreCase);
    private string signature = "";
    private int policyVersion;
    private bool shadowEnabled;
    private int shadowMaxBytes = 1048576;
    private DateTime throttleStart = DateTime.UtcNow;
    private int emittedInWindow;
    private string status = "disabled";

    public FileOperationMonitor(Action<string, DateTime, Dictionary<string, string>, byte[]?, string?, string?, bool, InitiatorInfo?> publish,
        Func<string, DateTime, string, InitiatorInfo?>? initiator = null)
    {
        this.publish = publish;
        this.initiator = initiator;
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy)
    {
        if (policy?.Allows("file") != true)
        {
            DisposeWatchers();
            pending.Clear();
            delayed.Clear();
            queue.Clear();
            status = "disabled";
            return;
        }
        if (policy.FileScopes is not { Length: > 0 })
        {
            DisposeWatchers();
            status = "file-scope-missing";
            return;
        }
        var nextSignature = string.Join("\n", policy.FileScopes);
        if (nextSignature != signature || status is "watch-unavailable" or "access-denied" or "file-scope-missing")
            Rebuild(policy.FileScopes);
        policyVersion = policy.Version;
        shadowEnabled = policy.FileShadowCopyEnabled;
        shadowMaxBytes = policy.EffectiveShadowMaxBytes;
        DrainQueue();
        FlushPending();
    }

    public void Dispose() => DisposeWatchers();

    private void Rebuild(string[] scopes)
    {
        DisposeWatchers();
        pending.Clear();
        delayed.Clear();
        queue.Clear();
        signature = string.Join("\n", scopes);
        status = "ready";
        foreach (var value in scopes)
        {
            if (!WindowsFileScope.TryParse(value, out var scope) || !Directory.Exists(scope.Root))
                continue;
            try
            {
                var watcher = new FileSystemWatcher(scope.Root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                        NotifyFilters.Size | NotifyFilters.CreationTime,
                    InternalBufferSize = 32768
                };
                watcher.Created += (_, args) => Enqueue(new(scope, "created", args.FullPath, null, DateTime.UtcNow));
                watcher.Changed += (_, args) => Enqueue(new(scope, "changed", args.FullPath, null, DateTime.UtcNow));
                watcher.Deleted += (_, args) => Enqueue(new(scope, "deleted", args.FullPath, null, DateTime.UtcNow));
                watcher.Renamed += (_, args) => Enqueue(new(scope, "renamed", args.FullPath, args.OldFullPath, DateTime.UtcNow));
                watcher.Error += (_, _) => status = "watch-unavailable";
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                status = exception is UnauthorizedAccessException ? "access-denied" : "watch-unavailable";
            }
        }
        if (watchers.Count == 0)
            status = "file-scope-missing";
    }

    private void Enqueue(RawEvent item)
    {
        if (queue.Count >= 512)
        {
            status = "file-ops-throttled";
            return;
        }
        queue.Enqueue(item);
    }

    private void DrainQueue()
    {
        while (queue.TryDequeue(out var item))
        {
            if (item.Kind is "created" or "changed" && Directory.Exists(item.Path))
                continue;
            var name = Path.GetFileName(item.Path);
            if (name.Length == 0 || name.StartsWith("~$", StringComparison.Ordinal) ||
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!TryRelative(item.Scope, item.Path, out var relative))
                continue;
            if (item.Kind == "deleted")
            {
                pending.Remove(item.Path);
                if (delayed.Count < 512)
                    delayed.Add(new("file-deleted", item.Scope, relative, null, item.At.AddMilliseconds(900)));
                continue;
            }
            if (item.Kind == "renamed")
            {
                pending.Remove(item.Path);
                if (item.OldPath is null || !TryRelative(item.Scope, item.OldPath, out var previous))
                    continue;
                if (delayed.Count < 512)
                    delayed.Add(new("file-renamed", item.Scope, relative, previous, item.At.AddMilliseconds(900)));
                continue;
            }
            var kind = item.Kind == "changed" && pending.TryGetValue(item.Path, out var existing) &&
                existing.Kind == "created" ? "created" : item.Kind;
            pending[item.Path] = new(kind, item.Scope, item.At.AddMilliseconds(900));
        }
    }

    private void FlushPending()
    {
        var now = DateTime.UtcNow;
        foreach (var pair in pending.Where(item => item.Value.Due <= now).ToArray())
        {
            pending.Remove(pair.Key);
            var item = pair.Value;
            if (!TryRelative(item.Scope, pair.Key, out var relative) || !File.Exists(pair.Key))
                continue;
            Publish(item.Kind == "created" ? "file-created" : "file-changed", now, item.Scope, relative, null);
        }
        foreach (var item in delayed.Where(entry => entry.Due <= now).ToArray())
        {
            delayed.Remove(item);
            Publish(item.Action, now, item.Scope, item.Relative, item.Previous);
        }
    }

    private bool TryRelative(WindowsFileScope scope, string path, out string relative)
    {
        relative = "";
        if (!path.StartsWith(scope.Root, StringComparison.OrdinalIgnoreCase) ||
            path.Length <= scope.Root.Length || path[scope.Root.Length] != '\\')
            return false;
        relative = path[(scope.Root.Length + 1)..];
        return WindowsFileScope.IsRelativePath(relative);
    }

    private void Publish(string action, DateTime at, WindowsFileScope scope, string relative, string? previous)
    {
        if (at - throttleStart > TimeSpan.FromMinutes(1))
        {
            throttleStart = at;
            emittedInWindow = 0;
            if (status == "file-ops-throttled")
                status = "ready";
        }
        if (emittedInWindow >= 300)
        {
            status = "file-ops-throttled";
            return;
        }
        emittedInWindow++;
        var context = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scopeId"] = scope.Id,
            ["relativePath"] = relative,
            ["policyVersion"] = policyVersion.ToString(CultureInfo.InvariantCulture)
        };
        if (previous is not null)
            context["previousPath"] = previous;
        byte[]? shadow = null;
        var fileName = Path.GetFileName(relative);
        fileName = fileName.Length <= 160 ? fileName : fileName[^160..];
        context["fileName"] = fileName;
        string? mediaType = null;
        var truncated = false;
        var fullPath = Path.Combine(scope.Root, relative);
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Exists)
            {
                fileName = info.Name.Length <= 160 ? info.Name : info.Name[^160..];
                context["fileName"] = fileName;
                if (info.Length > 0)
                    context["fileSize"] = info.Length.ToString(CultureInfo.InvariantCulture);
                if (shadowEnabled && info.Length > 0 && action is "file-created" or "file-changed")
                {
                    var limit = (int)Math.Min(info.Length, shadowMaxBytes);
                    using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
                    var data = new byte[limit];
                    var read = stream.ReadAtLeast(data, limit, throwOnEndOfStream: false);
                    if (read > 0)
                    {
                        shadow = read == data.Length ? data : data[..read];
                        mediaType = MediaType(info.Extension);
                        truncated = info.Length > read;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException)
        {
            // A file may disappear or remain locked while being copied; the metadata event is still useful.
        }
        if (action == "file-changed")
        {
            if (lastChange.TryGetValue(fullPath, out var last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(5))
                return;
            lastChange[fullPath] = DateTime.UtcNow;
        }
        publish(action, at, context, shadow, fileName, mediaType, truncated, initiator?.Invoke(fullPath, at, action));
    }

    internal static string MediaType(string extension) => extension.ToLowerInvariant() switch
    {
        ".txt" or ".log" or ".csv" or ".md" or ".ini" or ".xml" => "text/plain",
        ".pdf" => "application/pdf",
        ".doc" or ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" or ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".ppt" or ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".zip" => "application/zip",
        ".7z" => "application/x-7z-compressed",
        ".rar" => "application/vnd.rar",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".json" => "application/json",
        _ => "application/octet-stream"
    };

    private void DisposeWatchers()
    {
        foreach (var watcher in watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
        }
        watchers.Clear();
        signature = "";
    }
}
