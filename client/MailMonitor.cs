using System.Globalization;
using System.Runtime.Versioning;
using System.Text;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class MailMonitor
{
    private readonly Storage storage;
    private readonly Action<string, DateTime, Dictionary<string, string>> publish;
    private readonly Dictionary<string, long> observedSizes = new(StringComparer.OrdinalIgnoreCase);
    private MailCursor? cursor;
    private string status = "disabled";

    public MailMonitor(Storage storage, Action<string, DateTime, Dictionary<string, string>> publish)
    {
        this.storage = storage;
        this.publish = publish;
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy)
    {
        if (policy?.Allows("mail") != true)
        {
            observedSizes.Clear();
            status = "disabled";
            return;
        }
        var profileRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Thunderbird");
        if (!Directory.Exists(profileRoot))
        {
            status = "mail-store-unavailable";
            return;
        }
        try
        {
            cursor ??= storage.ReadState<MailCursor>("mail.cursor");
            var files = EnumerateMailFiles(profileRoot).Take(500).ToArray();
            if (cursor is null)
            {
                // The first run starts after existing messages; subsequently new or appended messages are read.
                cursor = new MailCursor(files.ToDictionary(path => path, path => new FileInfo(path).Length,
                    StringComparer.OrdinalIgnoreCase));
                storage.WriteState("mail.cursor", cursor);
                foreach (var path in files)
                    observedSizes[path] = new FileInfo(path).Length;
                status = "ready";
                return;
            }
            var changed = false;
            var offsets = new Dictionary<string, long>(cursor.Offsets, StringComparer.OrdinalIgnoreCase);
            foreach (var path in files)
            {
                FileInfo info;
                try { info = new FileInfo(path); } catch (Exception) { continue; }
                if (!info.Exists || info.Length > 64 * 1024 * 1024)
                    continue;
                if (!offsets.TryGetValue(path, out var offset) || offset < 0 || offset > info.Length)
                    offset = 0;
                var size = info.Length;
                if (size > offset)
                {
                    ReadAppended(path, offset, size, ref offset);
                }
                if (offsets.GetValueOrDefault(path) != offset)
                {
                    offsets[path] = offset;
                    changed = true;
                }
                observedSizes[path] = size;
            }
            if (changed)
            {
                cursor = new MailCursor(offsets);
                storage.WriteState("mail.cursor", cursor);
            }
            status = "ready";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidDataException)
        {
            status = "mail-store-unavailable";
        }
    }

    private void ReadAppended(string path, long offset, long size, ref long newOffset)
    {
        const int MaximumChunk = 4 * 1024 * 1024;
        var length = (int)Math.Min(size - offset, MaximumChunk);
        if (length <= 0)
            return;
        byte[] data;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
            stream.Seek(offset, SeekOrigin.Begin);
            data = new byte[length];
            var read = stream.ReadAtLeast(data, length, throwOnEndOfStream: false);
            if (read <= 0)
                return;
            if (read < data.Length)
                data = data[..read];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }
        var boundaries = FindBoundaries(data);
        if (boundaries.Count == 0)
        {
            if (observedSizes.TryGetValue(path, out var oldSize) && oldSize == size)
                newOffset = size + offset - length;
            return;
        }
        if (boundaries[0] > 0)
        {
            newOffset = offset + boundaries[0];
            return;
        }
        if (boundaries.Count >= 2)
        {
            for (var index = 0; index + 1 < boundaries.Count; index++)
                PublishMessage(data.AsSpan(boundaries[index], boundaries[index + 1] - boundaries[index]), path);
            newOffset = offset + boundaries[^1];
            return;
        }
        if (!observedSizes.TryGetValue(path, out var previous) || previous != size)
            return;
        var message = Encoding.UTF8.GetString(data);
        if (message.Contains("\n\n", StringComparison.Ordinal) || message.Contains("\r\n\r\n", StringComparison.Ordinal))
            PublishMessage(data, path);
        newOffset = offset + length;
    }

    private void PublishMessage(ReadOnlySpan<byte> data, string path)
    {
        try
        {
            var text = Encoding.UTF8.GetString(data);
            if (!text.StartsWith("From ", StringComparison.Ordinal))
                return;
            var parsed = MailMbox.Parse(text, path);
            if (parsed.Subject.Length == 0 && parsed.Body.Length == 0)
                return;
            var context = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["application"] = "thunderbird.exe",
                ["direction"] = parsed.Direction,
                ["protocol"] = parsed.Protocol
            };
            if (parsed.Sender.Length > 0) context["sender"] = parsed.Sender;
            if (parsed.Recipients.Length > 0) context["recipients"] = parsed.Recipients;
            if (parsed.Subject.Length > 0) context["subject"] = parsed.Subject;
            if (parsed.Body.Length > 0) context["messageText"] = parsed.Body;
            if (parsed.AttachmentCount > 0)
            {
                context["attachmentCount"] = parsed.AttachmentCount.ToString(CultureInfo.InvariantCulture);
                if (parsed.AttachmentNames.Length > 0)
                    context["attachmentNames"] = parsed.AttachmentNames;
            }
            publish("mail-message", DateTime.UtcNow, context);
        }
        catch (Exception exception) when (exception is DecoderFallbackException or FormatException or ArgumentException)
        {
            // A malformed message does not block later mailbox entries.
        }
    }

    private static List<int> FindBoundaries(byte[] data)
    {
        var result = new List<int>();
        for (var index = 0; index < data.Length; index++)
        {
            if (index > 0 && data[index - 1] != (byte)'\n')
                continue;
            if (index + 5 <= data.Length && data[index] == (byte)'F' && data[index + 1] == (byte)'r' &&
                data[index + 2] == (byte)'o' && data[index + 3] == (byte)'m' && data[index + 4] == (byte)' ')
                result.Add(index);
        }
        return result;
    }

    private static IEnumerable<string> EnumerateMailFiles(string root)
    {
        var roots = new List<string>();
        var profiles = Path.Combine(root, "Profiles");
        if (Directory.Exists(profiles))
        {
            foreach (var profile in Directory.EnumerateDirectories(profiles))
            {
                roots.Add(Path.Combine(profile, "Mail"));
                roots.Add(Path.Combine(profile, "ImapMail"));
                roots.Add(Path.Combine(profile, "Pop3Mail"));
            }
        }
        roots.Add(Path.Combine(root, "Mail"));
        roots.Add(Path.Combine(root, "ImapMail"));
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".msf", ".sqlite", ".db", ".json", ".ini", ".txt", ".html", ".htm", ".css", ".js",
            ".png", ".jpg", ".jpeg", ".gif", ".ico", ".svg", ".lock", ".log", ".mab", ".sqlite-journal"
        };
        foreach (var folder in roots.Where(Directory.Exists))
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith('.'))
                    continue;
                var extension = Path.GetExtension(name);
                if (extension.Length > 0 && skipped.Contains(extension))
                    continue;
                yield return path;
            }
        }
    }

    private sealed record MailCursor(Dictionary<string, long> Offsets);
}
