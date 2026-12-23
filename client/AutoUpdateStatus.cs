using System.Text.Json;

namespace DLPsimple.Client;

internal static class AutoUpdateStatus
{
    private static readonly HashSet<string> AllowedStates = new(StringComparer.Ordinal)
    {
        "current", "downloaded", "applying", "rolled-back", "failed"
    };

    internal static string Read()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "DLPsimple", "auto-update-status.json");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 16384)
                return "not-reported";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String)
                return "not-reported";
            var value = state.GetString();
            if (value is null || !AllowedStates.Contains(value))
                return "not-reported";
            return value;
        }
        catch
        {
            return "not-reported";
        }
    }
}
