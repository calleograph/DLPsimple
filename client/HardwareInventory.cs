using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class HardwareInventory
{
    internal const string Category = "hardware-inventory";
    private const ushort AllProcessorGroups = 0xffff;

    internal static InventoryDelivery<Snapshot> CreateDelivery(Storage storage) =>
        new(storage, Category, Collect,
            static (server, enrollment, snapshot, ct) => server.SendHardwareInventoryAsync(enrollment, snapshot, ct));

    internal static Snapshot Collect(DateTime now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var processors = GetActiveProcessorCount(AllProcessorGroups);
        if (processors is 0 or > 65_535 || !GetPhysicallyInstalledSystemMemory(out var memoryKiB) ||
            memoryKiB is < 1024 or > 8_796_093_022_207)
            throw new InvalidDataException("Windows did not report a valid hardware snapshot");

        return new Snapshot(Guid.NewGuid(), now, RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            (int)processors, (long)(memoryKiB * 1024));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetActiveProcessorCount(ushort group);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryKiB);

    internal sealed record Snapshot(Guid SnapshotId, DateTime CollectedAt, string Architecture, int LogicalCpuCount, long MemoryBytes);
}
