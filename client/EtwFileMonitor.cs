using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using DLPsimple.AuditProtocol;
using Microsoft.Win32.SafeHandles;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed record UsbBlockedAttempt(string Path, DateTime At, InitiatorInfo? Initiator);

// LocalSystem service ETW consumer. Watchers decide *what* happened; Kernel-File supplies the real PID/SID/session.
[SupportedOSPlatform("windows")]
internal sealed class EtwFileMonitor : IDisposable
{
    private static readonly Guid KernelFileProvider = new("edd08927-9cc4-4e65-b970-c2560fb5c289");
    private const ulong KernelFileKeywords = 0x1EF0; // filename, fileio, op_end, create, write, delete/rename paths, create_new (no read)
    private const string SessionName = "DLPsimple-KernelFile-Etw";
    private const uint StatusMediaWriteProtected = 0xC00000A2;
    private readonly object gate = new();
    private readonly Dictionary<string, string> deviceToDrive = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> rawRoots = new();
    private HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
    private TraceEventSession? session;
    private Task? pump;
    private string status = "disabled";
    private string error = "";
    private bool disposed;
    private long lastStartAttempt;
    private long eventCount;
    private DateTime lastCleanup = DateTime.UtcNow;

    // Callback-thread state, guarded by sync (Lookup is service-thread).
    private readonly object sync = new();
    private readonly Dictionary<string, Recent> recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong, OpenPath> byFileObject = new();
    private readonly Dictionary<ulong, OpenPath> byFileKey = new();
    private readonly Dictionary<ulong, OpenPath> byIrp = new();
    private readonly Dictionary<int, CachedPid> pidCache = new();
    private readonly ConcurrentQueue<UsbBlockedAttempt> blockedAttempts = new();
    private long lastBlockedCleanup = DateTime.UtcNow.Ticks;

    private sealed record Recent(DateTime At, InitiatorInfo? Initiator, string Kind);
    private sealed record OpenPath(string Path, int Pid, DateTime At);
    private sealed record CachedPid(InitiatorInfo? Info, long Creation, DateTime At);

    internal string Status { get { lock (gate) return status; } }
    internal string Error { get { lock (gate) return error; } }

    public void Update(ClientPolicy? policy, IEnumerable<string> usbRoots)
    {
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (policy?.Allows("file") == true)
            foreach (var value in policy.FileScopes ?? [])
                if (WindowsFileScope.TryParse(value, out var scope) && Directory.Exists(scope.Root))
                    next.Add(Normalize(scope.Root));
        if (policy?.Allows("usb") == true)
            foreach (var root in usbRoots)
            {
                var normalized = Normalize(root);
                if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
                    next.Add(normalized);
            }
        var active = policy is not null && ((policy.Allows("file") == true && next.Count > 0) || policy.Allows("usb") == true);
        bool start = false;
        bool rootsChanged;
        lock (gate)
        {
            if (disposed)
                return;
            rootsChanged = !next.SetEquals(roots);
        }
        if (rootsChanged && active)
            RefreshDosMap();
        lock (gate)
        {
            if (disposed)
                return;
            roots = next;
            RebuildRawRootsLocked();
            if (!active)
            {
                StopLocked("disabled");
                return;
            }
            if (session is null && Environment.TickCount64 - lastStartAttempt >= 10_000 && status != "etw-unavailable")
            {
                lastStartAttempt = Environment.TickCount64;
                start = true;
            }
            else if (session is null && status == "etw-unavailable" && Environment.TickCount64 - lastStartAttempt >= 60_000)
            {
                lastStartAttempt = Environment.TickCount64;
                start = true;
            }
        }
        if (start)
            Start();
    }

    private void Start()
    {
        TraceEventSession? next = null;
        try
        {
            RefreshDosMap();
            next = new TraceEventSession(SessionName);
            next.EnableProvider(KernelFileProvider, TraceEventLevel.Verbose, KernelFileKeywords);
            next.Source.Dynamic.All += OnEvent;
            lock (gate)
            {
                if (disposed)
                {
                    next.Dispose();
                    return;
                }
                session = next;
                status = "ready";
                error = "";
                pump = Task.Factory.StartNew(() =>
                {
                    try { next.Source.Process(); }
                    catch (Exception exception) when (exception is InvalidOperationException or IOException or
                        UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
                    {
                        lock (gate) { error = exception.Message; if (ReferenceEquals(session, next)) status = "etw-unavailable"; }
                    }
                    finally
                    {
                        lock (gate)
                        {
                            if (ReferenceEquals(session, next))
                            {
                                session = null;
                                if (status == "ready")
                                    status = "stopped";
                            }
                        }
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or
            UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or
            System.ComponentModel.Win32Exception or NotSupportedException)
        {
            try { next?.Dispose(); } catch (Exception inner) when (inner is InvalidOperationException or ObjectDisposedException) { }
            lock (gate)
            {
                error = exception.Message.Length <= 200 ? exception.Message : exception.Message[..200];
                status = "etw-unavailable";
            }
        }
    }

    private void StopLocked(string nextStatus)
    {
        var current = session;
        session = null;
        if (current is not null)
        {
            try { current.Stop(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
            try { current.Dispose(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
            try { pump?.Wait(1500); } catch (Exception exception) when (exception is AggregateException or OperationCanceledException) { }
        }
        pump = null;
        status = nextStatus;
        lock (sync)
        {
            recent.Clear();
            byFileObject.Clear();
            byFileKey.Clear();
            byIrp.Clear();
            pidCache.Clear();
        }
        while (blockedAttempts.TryDequeue(out _)) { }
    }

    internal InitiatorInfo? Lookup(string path, string action)
    {
        var key = Normalize(path);
        var kinds = action switch
        {
            "file-created" => new[] { "create" },
            "file-changed" => new[] { "write", "create", "rename" },
            "file-deleted" => new[] { "delete" },
            "file-renamed" => new[] { "rename", "create" },
            "usb-file-copied" => new[] { "create", "write", "rename" },
            _ => new[] { "create", "write", "rename", "delete" }
        };
        var deadline = DateTime.UtcNow.AddMilliseconds(2500);
        while (true)
        {
            lock (sync)
            {
                var now = DateTime.UtcNow;
                foreach (var kind in kinds)
                    if (recent.TryGetValue(key + "\n" + kind, out var item) &&
                        now - item.At <= TimeSpan.FromSeconds(10) && item.Initiator is not null)
                        return item.Initiator;
            }
            if (DateTime.UtcNow >= deadline)
                return null;
            Thread.Sleep(40);
        }
    }

    internal bool TryDequeueBlocked(out UsbBlockedAttempt attempt) => blockedAttempts.TryDequeue(out attempt!);

    internal void SeedForTest(string path, string kind, InitiatorInfo? initiator, DateTime? at = null)
    {
        lock (sync)
            recent[Normalize(path) + "\n" + kind] = new Recent(at ?? DateTime.UtcNow, initiator, kind);
    }

    internal void SetRootsForTest(IEnumerable<string> paths)
    {
        lock (gate)
        {
            roots = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            rawRoots.Clear();
        }
    }

    internal bool WatchedForTest(string path) => IsWatched(Normalize(path));

    internal void QueueBlockedForTest(UsbBlockedAttempt attempt) => blockedAttempts.Enqueue(attempt);

    private void OnEvent(TraceEvent data)
    {
        try
        {
            if (data.ProviderGuid != KernelFileProvider)
                return;
            if ((++eventCount & 1023) == 0)
                Cleanup();
            switch ((int)data.ID)
            {
                case 12: // Create: map FileObject/IRP to path
                case 30: // CreateNewFile
                {
                    var fileObject = UInt64(data, "FileObject");
                    var irp = UInt64(data, "Irp");
                    var raw = Text(data, "FileName");
                    if (!RawWatched(raw))
                    {
                        // Handle values are reused by the kernel: a Create for an unwatched file must clear the old mapping.
                        lock (sync)
                        {
                            if (fileObject != 0) byFileObject.Remove(fileObject);
                            if (irp != 0) byIrp.Remove(irp);
                        }
                        break;
                    }
                    var path = Dos(raw);
                    if (path.Length == 0)
                        break;
                    var pid = data.ProcessID;
                    var opened = new OpenPath(path, pid, DateTime.UtcNow);
                    lock (sync)
                    {
                        if (fileObject != 0) byFileObject[fileObject] = opened;
                        if (irp != 0) byIrp[irp] = opened;
                    }
                    if ((int)data.ID == 30)
                        Remember(path, pid, "create");
                    break;
                }
                case 10: // NameCreate
                case 11: // NameDelete
                {
                    var raw = Text(data, "FileName");
                    var key = UInt64(data, "FileKey");
                    if (!RawWatched(raw))
                    {
                        if (key != 0)
                            lock (sync) byFileKey.Remove(key);
                        break;
                    }
                    var path = Dos(raw);
                    var watched = path.Length > 0 && IsWatched(path);
                    if (key != 0)
                        lock (sync)
                        {
                            if (watched) byFileKey[key] = new OpenPath(path, data.ProcessID, DateTime.UtcNow);
                            else byFileKey.Remove(key);
                        }
                    if (!watched)
                        break;
                    Remember(path, data.ProcessID, (int)data.ID == 10 ? "create" : "delete");
                    break;
                }
                case 16: // Write
                {
                    var fileObject = UInt64(data, "FileObject");
                    var fileKey = UInt64(data, "FileKey");
                    OpenPath? opened = null;
                    lock (sync)
                    {
                        if (fileKey != 0 && byFileKey.TryGetValue(fileKey, out var byName))
                            opened = byName;
                        else if (fileObject != 0 && byFileObject.TryGetValue(fileObject, out var byObject) &&
                                 byObject.Pid == data.ProcessID)
                            opened = byObject;
                        if (opened is not null && fileKey != 0)
                            byFileKey[fileKey] = opened;
                    }
                    if (opened is not null && data.ProcessID > 4 && IsWatched(opened.Path))
                        Remember(opened.Path, data.ProcessID, "write");
                    break;
                }
                case 27: // RenamePath (new path)
                case 26: // DeletePath
                {
                    var raw = Text(data, "FilePath");
                    if (!RawWatched(raw))
                        break;
                    var path = Dos(raw);
                    if (path.Length == 0 || !IsWatched(path))
                        break;
                    var key = UInt64(data, "FileKey");
                    if (key != 0 && (int)data.ID == 27)
                        lock (sync) byFileKey[key] = new OpenPath(path, data.ProcessID, DateTime.UtcNow);
                    Remember(path, data.ProcessID, (int)data.ID == 27 ? "rename" : "delete");
                    break;
                }
                case 24: // OperationEnd: failed write on protected USB volume
                {
                    var statusCode = unchecked((uint)Int32(data, "Status"));
                    if (statusCode != StatusMediaWriteProtected)
                        return;
                    var irp = UInt64(data, "Irp");
                    OpenPath? opened;
                    lock (sync)
                    {
                        if (irp == 0 || !byIrp.TryGetValue(irp, out opened))
                            return;
                        byIrp.Remove(irp);
                    }
                    if (!IsUsbRoot(opened.Path))
                        return;
                    var now = DateTime.UtcNow;
                    var attempts = blockedAttempts.Count;
                    if (attempts < 128)
                        blockedAttempts.Enqueue(new UsbBlockedAttempt(opened.Path, now, RememberCore(opened.Path, opened.Pid, "blocked-write")));
                    break;
                }
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            IndexOutOfRangeException or NullReferenceException or OverflowException or ObjectDisposedException)
        {
            // Malformed/partial ETW records must never terminate the service trace pump.
        }
    }

    private void Remember(string path, int pid, string kind)
    {
        if (pid <= 4 || !IsWatched(path))
            return;
        RememberCore(path, pid, kind);
    }

    private InitiatorInfo? RememberCore(string path, int pid, string kind)
    {
        var info = ResolvePid(pid);
        if (info is null)
            return null;
        var key = path + "\n" + kind;
        lock (sync)
        {
            if (recent.Count > 2048)
                CleanupLocked(DateTime.UtcNow);
            if (info.Sid == "S-1-5-18" && recent.TryGetValue(key, out var existing) &&
                existing.Initiator is { Sid.Length: > 0 } prior && prior.Sid != "S-1-5-18" &&
                DateTime.UtcNow - existing.At <= TimeSpan.FromSeconds(3))
                return prior;
            recent[key] = new Recent(DateTime.UtcNow, info, kind);
        }
        return info;
    }

    private void Cleanup()
    {
        var now = DateTime.UtcNow;
        if (now - lastCleanup < TimeSpan.FromSeconds(5))
            return;
        lastCleanup = now;
        lock (sync)
        {
            CleanupLocked(now);
            foreach (var expired in byFileObject.Where(pair => now - pair.Value.At > TimeSpan.FromSeconds(15)).Select(pair => pair.Key).ToArray())
                byFileObject.Remove(expired);
            foreach (var expired in byFileKey.Where(pair => now - pair.Value.At > TimeSpan.FromSeconds(15)).Select(pair => pair.Key).ToArray())
                byFileKey.Remove(expired);
            foreach (var expired in byIrp.Where(pair => now - pair.Value.At > TimeSpan.FromSeconds(15)).Select(pair => pair.Key).ToArray())
                byIrp.Remove(expired);
            foreach (var expired in pidCache.Where(pair => now - pair.Value.At > TimeSpan.FromMinutes(5)).Select(pair => pair.Key).ToArray())
                pidCache.Remove(expired);
        }
    }

    private void CleanupLocked(DateTime now)
    {
        foreach (var key in recent.Where(pair => now - pair.Value.At > TimeSpan.FromSeconds(10)).Select(pair => pair.Key).ToArray())
            recent.Remove(key);
    }

    private InitiatorInfo? ResolvePid(int pid)
    {
        if (pid <= 4)
            return null;
        var now = DateTime.UtcNow;
        lock (sync)
        {
            if (pidCache.TryGetValue(pid, out var cached) && now - cached.At < TimeSpan.FromMinutes(2))
                return cached.Info;
        }
        var info = QueryProcess(pid, out var created);
        lock (sync)
        {
            if (pidCache.Count > 512)
                pidCache.Clear();
            pidCache[pid] = new CachedPid(info, created, now);
        }
        return info;
    }

    private static InitiatorInfo? QueryProcess(int pid, out long created)
    {
        created = 0;
        using var process = OpenProcess(0x1000, false, (uint)pid);
        if (process.IsInvalid)
            return null;
        if (GetProcessTimes(process, out var creation, out _, out _, out _))
            created = creation;
        if (!OpenProcessToken(process, 0x0008, out var token) || token.IsInvalid)
            return null;
        using (token)
        {
            string? sid = null;
            uint length = 0;
            GetTokenInformation(token, 1, IntPtr.Zero, 0, out length);
            if (length > 0)
            {
                var buffer = Marshal.AllocHGlobal((int)length);
                try
                {
                    if (GetTokenInformation(token, 1, buffer, length, out length))
                    {
                        var sidPointer = Marshal.ReadIntPtr(buffer);
                        if (sidPointer != IntPtr.Zero)
                            sid = new SecurityIdentifier(sidPointer).Value;
                    }
                }
                catch (Exception exception) when (exception is ArgumentException or SystemException or InvalidOperationException) { }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            if (sid is null || sid.Length is 0 or > 184 || !sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!ProcessIdToSessionId((uint)pid, out var session))
                return null;
            string? application = null;
            var path = new StringBuilder(520);
            var size = path.Capacity;
            if (QueryFullProcessImageName(process, 0, path, ref size) && size > 0)
            {
                var full = path.ToString().TrimEnd('\0');
                var name = Path.GetFileName(full).ToLowerInvariant();
                if (name.Length is > 0 and <= 100 && name.EndsWith(".exe", StringComparison.Ordinal) &&
                    name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ' '))
                    application = name;
            }
            return new InitiatorInfo(sid, (int)session, pid, application, "etw");
        }
    }

    private bool IsWatched(string path)
    {
        lock (gate)
        {
            foreach (var root in roots)
                if (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    private bool IsUsbRoot(string path)
    {
        lock (gate)
        {
            foreach (var root in roots)
                if (root.Length >= 2 && char.IsAsciiLetter(root[0]) && root[1] == ':' &&
                    (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                     path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                    return true;
            return false;
        }
    }

    private void RefreshDosMap()
    {
        lock (gate)
        {
            deviceToDrive.Clear();
            for (var letter = 'A'; letter <= 'Z'; letter++)
            {
                var buffer = new StringBuilder(1024);
                var length = QueryDosDevice($"{letter}:", buffer, buffer.Capacity);
                if (length == 0)
                    continue;
                var target = buffer.ToString().TrimEnd('\0');
                var first = target.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (first is { Length: > 0 } && first.StartsWith("\\Device\\", StringComparison.OrdinalIgnoreCase))
                    deviceToDrive[first] = $"{letter}:";
            }
            RebuildRawRootsLocked();
        }
    }

    private void RebuildRawRootsLocked()
    {
        rawRoots.Clear();
        foreach (var root in roots)
        {
            if (root.Length < 2 || !char.IsAsciiLetter(root[0]) || root[1] != ':')
                continue;
            var drive = root[..2];
            foreach (var pair in deviceToDrive)
            {
                if (!pair.Value.Equals(drive, StringComparison.OrdinalIgnoreCase))
                    continue;
                rawRoots.Add(root.Length == 2 ? pair.Key : pair.Key + root[2..]);
                break;
            }
        }
    }

    private bool RawWatched(string raw)
    {
        if (raw.Length == 0)
            return false;
        var value = raw.StartsWith("\\??\\", StringComparison.Ordinal) ? raw[4..] : raw;
        if (value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':')
            return IsWatched(value);
        lock (gate)
        {
            foreach (var prefix in rawRoots)
                if (value.Length >= prefix.Length &&
                    value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    (value.Length == prefix.Length || value[prefix.Length] == '\\'))
                    return true;
            return false;
        }
    }

    private string Dos(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";
        var value = raw;
        if (value.StartsWith("\\??\\", StringComparison.Ordinal))
            value = value[4..];
        if (value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':')
            return Normalize(value);
        lock (gate)
        {
            string? bestKey = null;
            var bestDrive = "";
            foreach (var pair in deviceToDrive)
            {
                if (!value.Equals(pair.Key, StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith(pair.Key + "\\", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (bestKey is null || pair.Key.Length > bestKey.Length)
                {
                    bestKey = pair.Key;
                    bestDrive = pair.Value;
                }
            }
            return bestKey is null ? "" : Normalize(bestDrive + value[bestKey.Length..]);
        }
    }

    private static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path))
            return "";
        if (!OperatingSystem.IsWindows())
            return path.Replace('/', '\\').TrimEnd('\\');
        try { return Path.GetFullPath(path).TrimEnd('\\'); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
    }

    private static string Text(TraceEvent data, string name)
    {
        try { return data.PayloadByName(name) as string ?? ""; }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or InvalidOperationException) { return ""; }
    }

    private static ulong UInt64(TraceEvent data, string name)
    {
        try
        {
            return data.PayloadByName(name) switch
            {
                ulong value => value,
                long value => unchecked((ulong)value),
                uint value => value,
                int value => unchecked((uint)value),
                _ => 0
            };
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or InvalidOperationException) { return 0; }
    }

    private static int Int32(TraceEvent data, string name)
    {
        try
        {
            return data.PayloadByName(name) switch
            {
                int value => value,
                uint value => unchecked((int)value),
                long value => unchecked((int)value),
                ulong value => unchecked((int)value),
                _ => 0
            };
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or InvalidOperationException) { return 0; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            StopLocked("stopped");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeTokenHandle token, int infoClass, IntPtr buffer, uint length, out uint returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int max);

    private sealed class SafeTokenHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeTokenHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
