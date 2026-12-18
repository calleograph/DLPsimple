using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class RemovableMediaMonitor
{
    private readonly Action<string, DateTime, Dictionary<string, string>> publish;
    private readonly Dictionary<string, (string Label, string FileSystem, string Serial)> known = new(StringComparer.OrdinalIgnoreCase);
    private string status = "disabled";

    public RemovableMediaMonitor(Action<string, DateTime, Dictionary<string, string>> publish)
    {
        this.publish = publish;
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy)
    {
        if (policy?.Allows("usb") != true)
        {
            known.Clear();
            status = "disabled";
            return;
        }
        try
        {
            var current = new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase);
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady)
                    continue;
                var root = drive.Name;
                var label = Clean(drive.VolumeLabel, 64);
                var fileSystem = Clean(drive.DriveFormat, 16);
                var serial = Serial(root);
                current[root] = (label, fileSystem, serial);
            }
            foreach (var entry in current)
            {
                if (known.ContainsKey(entry.Key))
                    continue;
                var context = Context(entry.Key, entry.Value.Item1, entry.Value.Item2, entry.Value.Item3);
                publish("usb-volume-mounted", DateTime.UtcNow, context);
            }
            foreach (var entry in known)
            {
                if (current.ContainsKey(entry.Key))
                    continue;
                var context = Context(entry.Key, entry.Value.Label, entry.Value.FileSystem, entry.Value.Serial);
                publish("usb-volume-unmounted", DateTime.UtcNow, context);
            }
            known.Clear();
            foreach (var entry in current)
                known[entry.Key] = entry.Value;
            status = "ready";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Security.SecurityException)
        {
            status = "usb-monitor-unavailable";
        }
    }

    private static Dictionary<string, string> Context(string mountPoint, string label, string fileSystem, string serial)
    {
        var context = new Dictionary<string, string>(StringComparer.Ordinal) { ["mountPoint"] = mountPoint };
        if (label.Length > 0) context["volumeLabel"] = label;
        if (fileSystem.Length > 0) context["fileSystem"] = fileSystem;
        if (serial.Length > 0) context["volumeSerial"] = serial;
        return context;
    }

    private static string Clean(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return cleaned.Length <= maximum ? cleaned : cleaned[..maximum];
    }

    private static string Serial(string root)
    {
        if (!GetVolumeInformationW(root, null, 0, out var serial, out _, out _, null, 0))
            return "";
        return serial.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string root, char[]? label, int labelSize, out uint serial,
        out uint maximumComponent, out uint flags, char[]? fileSystem, int fileSystemSize);
}
