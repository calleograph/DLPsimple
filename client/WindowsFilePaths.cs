using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DLPsimple.AuditProtocol;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class WindowsFilePaths
{
    private readonly (string Dos, string Nt)[] roots;

    public WindowsFilePaths(string[]? fileScopes)
    {
        var scopes = (fileScopes ?? []).Select(value => WindowsFileScope.TryParse(value, out var scope) ? scope : null)
            .OfType<WindowsFileScope>().ToArray();
        var devices = scopes.Select(scope => scope.Root[..2]).Distinct().ToDictionary(drive => drive, DiskTarget);
        roots = scopes.Select(scope => (Dos: scope.Root, Device: devices[scope.Root[..2]]))
            .Where(item => item.Device is not null).Select(item => (item.Dos, Nt: item.Device! + item.Dos[2..]))
            .OrderByDescending(item => item.Nt.Length).ToArray();
    }

    public string? ToDos(string? path)
    {
        if (path is null || !path.StartsWith('\\'))
            return path;
        foreach (var (dos, nt) in roots)
            if (path.Length > nt.Length && path[nt.Length] == '\\' && path.StartsWith(nt, StringComparison.OrdinalIgnoreCase))
                return dos + path[nt.Length..];
        return null;
    }

    private static string? DiskTarget(string drive)
    {
        var buffer = new StringBuilder(1024);
        if (QueryDosDevice(drive, buffer, buffer.Capacity) == 0)
            return null;
        var current = buffer.ToString().Split('\0', 2)[0];
        const string prefix = @"\Device\HarddiskVolume";
        return current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && current.Length > prefix.Length &&
            current[prefix.Length..].All(char.IsAsciiDigit) ? current : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int capacity);
}
