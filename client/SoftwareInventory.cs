using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class SoftwareInventory
{
    internal const string Category = "software-inventory";
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    internal static InventoryDelivery<Snapshot> CreateDelivery(Storage storage) =>
        new(storage, Category, (now, ct) => new Snapshot(Guid.NewGuid(), now, ReadApplications(ct)),
            static (server, enrollment, snapshot, ct) => server.SendSoftwareInventoryAsync(enrollment, snapshot, ct));

    private static Application[] ReadApplications(CancellationToken ct)
    {
        var apps = new Dictionary<string, Application>(StringComparer.OrdinalIgnoreCase);
        Read(RegistryView.Registry32);
        if (Environment.Is64BitOperatingSystem)
            Read(RegistryView.Registry64);
        return apps.Values.ToArray();

        void Read(RegistryView view)
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var uninstall = machine.OpenSubKey(Uninstall, writable: false);
            if (uninstall is null)
                return;
            foreach (var subkey in uninstall.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                using var app = uninstall.OpenSubKey(subkey, writable: false);
                var name = Field(app, "DisplayName", 180);
                if (name.Length == 0)
                    continue;
                var publisher = Field(app, "Publisher", 160);
                var version = Field(app, "DisplayVersion", 80);
                apps.TryAdd(name + "\n" + publisher + "\n" + version, new Application(name, publisher, version));
                if (apps.Count > 1000)
                    throw new InvalidDataException("Software inventory exceeded 1000 applications");
            }
        }
    }

    private static string Field(RegistryKey? key, string property, int maximum)
    {
        var value = key?.GetValue(property, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var text = value?.Trim() ?? "";
        return text.Length <= maximum && !text.Any(char.IsControl) &&
            !text.Contains('\\') && !text.StartsWith('/') && !text.Contains(":/", StringComparison.Ordinal) ? text : "";
    }

    internal sealed record Snapshot(Guid SnapshotId, DateTime CollectedAt, Application[] Items);
    internal sealed record Application(string Name, string Publisher, string Version);
}
