using System.Collections.Concurrent;
using System.Globalization;
using System.Management;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DLPsimple.Client;

internal sealed record DeviceControlStatus(string Status, int PolicyVersion, string Mode, bool Enabled,
    DateTime UpdatedAt, string? ActiveUser = null, string? LastError = null, string? PrintSpool = null,
    string? Etw = null, string? EtwError = null);

internal static class DeviceControlStatusReader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Path => System.IO.Path.Combine(MachineRegistration.DirectoryPath, "usb-control-status.json");

    internal static DeviceControlStatus? ReadFresh()
    {
        try
        {
            var file = new FileInfo(Path);
            if (!file.Exists || file.LastWriteTimeUtc < DateTime.UtcNow.AddSeconds(-45))
                return null;
            var value = JsonSerializer.Deserialize<DeviceControlStatus>(File.ReadAllBytes(file.FullName), Json);
            return value is { UpdatedAt.Kind: DateTimeKind.Utc } &&
                value.UpdatedAt > DateTime.UtcNow.AddSeconds(-45) && value.Status != "stopped" ? value : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

internal sealed class DeviceControlWindowsService : ServiceBase
{
    private CancellationTokenSource? stop;
    private Task? task;

    internal DeviceControlWindowsService()
    {
        ServiceName = "DLPsimpleDeviceControl";
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    internal static void Run() => ServiceBase.Run(new DeviceControlWindowsService());

    protected override void OnStart(string[] args)
    {
        stop = new CancellationTokenSource();
        task = Task.Run(() => new DeviceControlEngine().RunAsync(stop.Token));
    }

    protected override void OnStop()
    {
        stop?.Cancel();
        try { task?.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { }
        stop?.Dispose();
        stop = null;
        task = null;
    }
}

internal sealed class DeviceControlStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] EventEntropy = Encoding.UTF8.GetBytes("DLPsimple.DeviceControl.Event.v1");
    private static readonly byte[] PolicyEntropy = Encoding.UTF8.GetBytes("DLPsimple.DeviceControl.Policy.v1");
    private static readonly byte[] ShadowEntropy = Encoding.UTF8.GetBytes("DLPsimple.DeviceControl.Shadow.v1");
    internal readonly string Root;
    internal readonly string Events;
    internal readonly string Shadows;

    internal DeviceControlStore()
    {
        Root = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DLPsimple", "device-control");
        Events = System.IO.Path.Combine(Root, "events");
        Shadows = System.IO.Path.Combine(Root, "shadows");
        Directory.CreateDirectory(Events);
        Directory.CreateDirectory(Shadows);
    }

    internal ClientPolicy? ReadPolicy()
    {
        try
        {
            var path = System.IO.Path.Combine(Root, "policy.dat");
            if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024)
                return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), PolicyEntropy, DataProtectionScope.LocalMachine);
            return JsonSerializer.Deserialize<ClientPolicy>(plain, Json);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            CryptographicException or JsonException)
        {
            return null;
        }
    }

    internal void WritePolicy(ClientPolicy policy)
    {
        try
        {
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(policy, Json), PolicyEntropy,
                DataProtectionScope.LocalMachine);
            WriteAtomic(System.IO.Path.Combine(Root, "policy.dat"), bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    internal void ClearPolicy()
    {
        try { File.Delete(System.IO.Path.Combine(Root, "policy.dat")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    internal void WriteEvent(ClientEvent item)
    {
        try
        {
            var name = FormattableString.Invariant($"{item.OccurredAt.Ticks:D19}-{item.Id:N}.event");
            var path = System.IO.Path.Combine(Events, name);
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(item, Json), EventEntropy,
                DataProtectionScope.LocalMachine);
            WriteAtomic(path, bytes);
            var files = Directory.EnumerateFiles(Events, "*.event").Order(StringComparer.Ordinal).ToList();
            foreach (var old in files.Take(Math.Max(0, files.Count - 2000)))
                try { File.Delete(old); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    internal List<(string Path, ClientEvent Event)> PeekEvents(int limit)
    {
        var result = new List<(string, ClientEvent)>();
        foreach (var path in Directory.EnumerateFiles(Events, "*.event").Order(StringComparer.Ordinal))
        {
            if (result.Count >= limit)
                break;
            try
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), EventEntropy, DataProtectionScope.LocalMachine);
                var item = JsonSerializer.Deserialize<ClientEvent>(plain, Json);
                if (item is not null)
                    result.Add((path, item));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                CryptographicException or JsonException)
            {
                try { File.Move(path, System.IO.Path.ChangeExtension(path, ".bad"), overwrite: true); }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            }
        }
        return result;
    }

    internal void AcknowledgeEvents(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    internal void WriteShadow(ShadowCopy item)
    {
        try
        {
            var name = FormattableString.Invariant($"{item.OccurredAt.Ticks:D19}-{item.Id:N}.shadow");
            var path = System.IO.Path.Combine(Shadows, name);
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(item, Json), ShadowEntropy,
                DataProtectionScope.LocalMachine);
            WriteAtomic(path, bytes);
            var files = Directory.EnumerateFiles(Shadows, "*.shadow").Order(StringComparer.Ordinal).ToList();
            var total = files.Sum(file => new FileInfo(file).Length);
            while (files.Count > 64 || total > 32 * 1024 * 1024)
            {
                var oldest = files[0];
                total -= new FileInfo(oldest).Length;
                files.RemoveAt(0);
                try { File.Delete(oldest); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    internal List<(string Path, ShadowCopy Shadow)> PeekShadows(int limit)
    {
        var result = new List<(string, ShadowCopy)>();
        foreach (var path in Directory.EnumerateFiles(Shadows, "*.shadow").Order(StringComparer.Ordinal))
        {
            if (result.Count >= limit)
                break;
            try
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), ShadowEntropy, DataProtectionScope.LocalMachine);
                var item = JsonSerializer.Deserialize<ShadowCopy>(plain, Json);
                if (item is not null)
                    result.Add((path, item));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                try { File.Move(path, System.IO.Path.ChangeExtension(path, ".bad"), overwrite: true); }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            }
        }
        return result;
    }

    internal void AcknowledgeShadows(List<(string Path, ShadowCopy Shadow)> batch)
    {
        foreach (var (path, _) in batch)
            try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    internal void ClearShadows()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(Shadows, "*.shadow"))
                try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    internal void WriteStatus(DeviceControlStatus status)
    {
        try
        {
            Directory.CreateDirectory(MachineRegistration.DirectoryPath);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(status, Json);
            WriteAtomic(DeviceControlStatusReader.Path, bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}

internal sealed record UsbVolumeInfo(string Serial, string MountPoint, string Label, string FileSystem, long SizeBytes);
internal sealed record UsbDeviceSnapshot(string Key, int DiskNumber, string DeviceClass, string DeviceInstanceId,
    string VidPid, string HardwareSerial, string FriendlyName, long SizeBytes, bool Offline, bool ReadOnly,
    List<UsbVolumeInfo> Volumes);

internal sealed record ActiveUserInfo(string Sid, string Name, HashSet<string> Groups, int SessionId);

internal static class UsbControlApi
{
    private static readonly Regex VidPidRegex = new(@"VID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4}",
        RegexOptions.CultureInvariant);
    private const uint BusTypeUsb = 7, BusTypeSd = 12, BusTypeMmc = 13;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Parent(out uint parent, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(uint devInst, StringBuilder buffer, uint bufferLen, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, StringBuilder label, int labelSize, out uint serial,
        out uint maxComponent, out uint flags, StringBuilder fileSystem, int fileSystemSize);
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    internal static ActiveUserInfo? ActiveUser()
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF)
            return null;
        if (WTSQueryUserToken(session, out var token) && token != IntPtr.Zero)
        {
            try
            {
                using var identity = new WindowsIdentity(token);
                var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (identity.Groups is not null)
                    foreach (var group in identity.Groups)
                        if (group.Value.Length > 0)
                            groups.Add(group.Value);
                if (identity.User?.Value is { Length: > 0 } sid)
                    return new ActiveUserInfo(sid, identity.Name, groups, (int)session);
            }
            catch (Exception exception) when (exception is SecurityException or ArgumentException or InvalidOperationException) { }
            finally { _ = NativeMethods.CloseHandle(token); }
        }
        return null;
    }

    internal static List<UsbDeviceSnapshot> Disks()
    {
        var result = new List<UsbDeviceSnapshot>();
        try
        {
            var systemDisk = SystemDiskNumber();
            var driveInfo = new Dictionary<int, (string Pnp, string Media, string Serial)>();
            using (var searcher = new ManagementObjectSearcher(
                "SELECT Index,PNPDeviceID,MediaType,SerialNumber FROM Win32_DiskDrive"))
            {
                foreach (ManagementObject item in searcher.Get())
                {
                    var index = Convert.ToInt32(item["Index"] ?? -1, CultureInfo.InvariantCulture);
                    driveInfo[index] = (item["PNPDeviceID"]?.ToString() ?? "", item["MediaType"]?.ToString() ?? "",
                        item["SerialNumber"]?.ToString() ?? "");
                }
            }
            var partitions = new Dictionary<int, List<string>>();
            using (var searcher = new ManagementObjectSearcher(StorageScope(),
                       new ObjectQuery("SELECT DiskNumber,DriveLetter,AccessPaths FROM MSFT_Partition")))
            {
                foreach (ManagementObject item in searcher.Get())
                {
                    var disk = Convert.ToInt32(item["DiskNumber"] ?? -1, CultureInfo.InvariantCulture);
                    if (!partitions.TryGetValue(disk, out var list))
                        partitions[disk] = list = [];
                    var letter = item["DriveLetter"] == null ? "" : item["DriveLetter"].ToString()!.Trim();
                    if (letter.Length == 1 && char.IsAsciiLetter(letter[0]))
                    {
                        var root = char.ToUpperInvariant(letter[0]) + ":\\";
                        if (!list.Contains(root))
                            list.Add(root);
                    }
                    if (item["AccessPaths"] is string[] paths)
                        foreach (var path in paths)
                            if (path.Length == 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
                                !list.Contains(path))
                                list.Add(path);
                }
            }
            using var disks = new ManagementObjectSearcher(StorageScope(),
                new ObjectQuery("SELECT Number,SerialNumber,BusType,IsOffline,IsReadOnly,Size,FriendlyName,Guid,Signature FROM MSFT_Disk"));
            foreach (ManagementObject disk in disks.Get())
            {
                var bus = Convert.ToUInt32(disk["BusType"] ?? 0U, CultureInfo.InvariantCulture);
                var number = Convert.ToInt32(disk["Number"] ?? -1, CultureInfo.InvariantCulture);
                if (number < 0 || number == systemDisk || bus is not (BusTypeUsb or BusTypeSd or BusTypeMmc))
                    continue;
                driveInfo.TryGetValue(number, out var native);
                var pnp = native.Pnp ?? "";
                if (pnp.Length == 0)
                    continue;
                var instanceId = pnp.Length <= 300 ? pnp : pnp[..300];
                var hardware = (disk["SerialNumber"]?.ToString() ?? native.Serial ?? "").Trim();
                if (hardware.Length == 0)
                {
                    var parts = instanceId.Split('\\');
                    hardware = parts.Length >= 3 ? parts[^1].Trim() : "";
                }
                if (hardware.Length > 120)
                    hardware = hardware[..120];
                var vidPid = FindVidPid(instanceId);
                var volumes = new List<UsbVolumeInfo>();
                if (partitions.TryGetValue(number, out var roots))
                {
                    foreach (var root in roots)
                    {
                        if (VolumeInfo(root) is { } volume)
                            volumes.Add(volume);
                    }
                }
                var media = native.Media ?? "";
                var driveTypeRemovable = roots?.Any(root => { try { return new DriveInfo(root).DriveType == DriveType.Removable; } catch { return false; } }) == true;
                var deviceClass = media.Contains("Removable", StringComparison.OrdinalIgnoreCase) || driveTypeRemovable
                    ? "flash" : "external-disk";
                var key = "disk:" + instanceId;
                if (volumes.Count == 0)
                {
                    var serial = hardware.Length > 0 ? "HW:" + hardware.ToUpperInvariant() : "DEV:" + ShortHash(instanceId);
                    volumes.Add(new UsbVolumeInfo(serial, "", "", "", Convert.ToInt64(disk["Size"] ?? 0L, CultureInfo.InvariantCulture)));
                }
                result.Add(new UsbDeviceSnapshot(key, number, deviceClass, instanceId, vidPid, hardware,
                    disk["FriendlyName"]?.ToString() ?? "", Convert.ToInt64(disk["Size"] ?? 0L, CultureInfo.InvariantCulture),
                    Convert.ToBoolean(disk["IsOffline"] ?? false, CultureInfo.InvariantCulture),
                    Convert.ToBoolean(disk["IsReadOnly"] ?? false, CultureInfo.InvariantCulture), volumes));
            }
            // CD/DVD volumes are inherently read-only; classified for inventory and monitor events.
            foreach (var drive in DriveInfo.GetDrives())
            {
                DriveType type;
                try { type = drive.DriveType; } catch { continue; }
                if (type != DriveType.CDRom)
                    continue;
                var root = drive.Name;
                if (root.Length != 3)
                    continue;
                var label = ""; var fs = ""; var serial = "";
                if (drive.IsReady)
                {
                    try
                    {
                        label = Clean(drive.VolumeLabel, 64);
                        fs = Clean(drive.DriveFormat, 16);
                        if (GetVolumeInformationW(root, null!, 0, out var volumeSerial, out _, out _, null!, 0))
                            serial = volumeSerial.ToString("X8", CultureInfo.InvariantCulture);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
                if (serial.Length == 0)
                    serial = "CD:" + (drive.IsReady ? ShortHash(root + label) : root[..1]);
                var instance = "CDROM\\" + root[..2].Replace(":", "");
                result.Add(new UsbDeviceSnapshot("cd:" + root, -1, "cd-dvd", instance, "", "",
                    label, drive.IsReady ? drive.TotalSize : 0, false, true,
                    [new UsbVolumeInfo(serial, root, label, fs, drive.IsReady ? drive.TotalSize : 0)]));
            }
            // MTP/PTP portable devices (smartphones) appear as WPD class devices.
            try
            {
                using var mtp = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity WHERE PNPClass='WPD'");
                foreach (ManagementObject item in mtp.Get())
                {
                    var id = item["DeviceID"]?.ToString() ?? "";
                    if (id.Length == 0 || id.Length > 300 ||
                        id.Contains("USBSTOR#", StringComparison.OrdinalIgnoreCase))
                        continue; // WPDBUSENUM creates a portable-device node for USB flash too; it is not MTP.
                    var vidPid = FindVidPid(id);
                    var serial = "MTP:" + ShortHash(id);
                    var parts = id.Split('\\');
                    var hardware = parts.Length >= 3 ? parts[^1] : "";
                    if (hardware.Length > 120) hardware = hardware[..120];
                    result.Add(new UsbDeviceSnapshot("mtp:" + id, -1, "mtp", id, vidPid, hardware, "MTP",
                        0, false, false,
                        [new UsbVolumeInfo(serial, "", "", "", 0)]));
                }
            }
            catch (ManagementException) { }
        }
        catch (Exception exception) when (exception is ManagementException or UnauthorizedAccessException or
            COMException or InvalidOperationException or IOException)
        {
            throw new IOException("Не удалось перечислить внешние носители.", exception);
        }
        return result;
    }

    private const uint DiskAttributeOffline = 0x0000000000000001;
    private const uint DiskAttributeReadOnly = 0x0000000000000002;
    private const uint IoctlDiskSetDiskAttributes = 0x0007C0F4;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SetDiskAttributesInput
    {
        public uint Version;
        public byte Persist;
        public byte Reserved1;
        public byte Reserved2;
        public byte Reserved3;
        public ulong Attributes;
        public ulong AttributesMask;
        public uint Reserved4;
        public uint Reserved5;
        public uint Reserved6;
        public uint Reserved7;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode,
        ref SetDiskAttributesInput inputBuffer, int inputSize, IntPtr outputBuffer, int outputSize,
        out int bytesReturned, IntPtr overlapped);

    internal static bool ApplyState(int diskNumber, bool offline, bool readOnly, out string error)
    {
        error = "";
        try
        {
            bool currentOffline;
            bool currentReadOnly;
            using (var searcher = new ManagementObjectSearcher(StorageScope(),
                new ObjectQuery($"SELECT Number,IsOffline,IsReadOnly FROM MSFT_Disk WHERE Number={diskNumber}")))
            using (var enumerator = searcher.Get().GetEnumerator())
            {
                if (!enumerator.MoveNext() || enumerator.Current is not ManagementObject disk)
                {
                    error = "Диск не найден.";
                    return false;
                }
                currentOffline = Convert.ToBoolean(disk["IsOffline"] ?? false, CultureInfo.InvariantCulture);
                currentReadOnly = Convert.ToBoolean(disk["IsReadOnly"] ?? false, CultureInfo.InvariantCulture);
            }
            if (currentOffline == offline && currentReadOnly == readOnly)
                return true;
            return ApplyDiskAttributes(diskNumber, offline, readOnly, out error);
        }
        catch (Exception exception) when (exception is ManagementException or COMException or InvalidOperationException or
            UnauthorizedAccessException or IOException)
        {
            error = exception.Message;
            return false;
        }
    }

    private static bool ApplyDiskAttributes(int diskNumber, bool offline, bool readOnly, out string error)
    {
        error = "";
        using var handle = CreateFileW($@"\\.\PhysicalDrive{diskNumber}",
            GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error = "Windows не открыла диск (код " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ").";
            return false;
        }
        var input = new SetDiskAttributesInput
        {
            Version = (uint)Marshal.SizeOf<SetDiskAttributesInput>(),
            Attributes = (offline ? DiskAttributeOffline : 0UL) | (readOnly ? DiskAttributeReadOnly : 0UL),
            AttributesMask = DiskAttributeOffline | DiskAttributeReadOnly
        };
        if (!DeviceIoControl(handle, IoctlDiskSetDiskAttributes, ref input,
                Marshal.SizeOf<SetDiskAttributesInput>(), IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            error = "Windows не изменила режим диска (код " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ").";
            return false;
        }
        return true;
    }

    private static int SystemDiskNumber()
    {
        try
        {
            var letter = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', '/') ?? "C:";
            using var searcher = new ManagementObjectSearcher(StorageScope(),
                new ObjectQuery($"SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter='{letter[0]}'"));
            foreach (ManagementObject item in searcher.Get())
                return Convert.ToInt32(item["DiskNumber"] ?? -1, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is ManagementException or COMException or InvalidOperationException) { }
        return -1;
    }

    private static ManagementScope StorageScope()
    {
        var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
        scope.Connect();
        return scope;
    }

    private static UsbVolumeInfo? VolumeInfo(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return new UsbVolumeInfo("HW:" + ShortHash(root), root, "", "", 0);
            var labelBuffer = new StringBuilder(261);
            var fsBuffer = new StringBuilder(261);
            var serial = GetVolumeInformationW(root, labelBuffer, labelBuffer.Capacity, out var serialNumber,
                out _, out _, fsBuffer, fsBuffer.Capacity)
                ? serialNumber.ToString("X8", CultureInfo.InvariantCulture) : "VOL:" + ShortHash(root);
            return new UsbVolumeInfo(serial, root, Clean(labelBuffer.ToString(), 64),
                Clean(fsBuffer.ToString(), 16), Math.Max(0, drive.TotalSize));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static string FindVidPid(string instanceId)
    {
        try
        {
            var current = instanceId;
            for (var depth = 0; depth < 6 && current.Length > 0; depth++)
            {
                if (VidPidRegex.Match(current) is { Success: true } match)
                    return match.Value.ToUpperInvariant();
                if (CM_Locate_DevNodeW(out var node, current, 0) != 0)
                    break;
                if (CM_Get_Parent(out var parent, node, 0) != 0)
                    break;
                var buffer = new StringBuilder(512);
                if (CM_Get_Device_IDW(parent, buffer, (uint)buffer.Capacity, 0) != 0)
                    break;
                current = buffer.ToString();
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { }
        return "";
    }

    private static string ShortHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    internal static string Clean(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return cleaned.Length <= maximum ? cleaned : cleaned[..maximum];
    }
}

internal static class NativeMethods
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr handle);
}

internal sealed record AppliedDeviceState(string Key, int DiskNumber, bool Offline, bool ReadOnly, string Decision);
internal sealed record TrackedDevice(UsbDeviceSnapshot Snapshot, string Decision, string PolicyMode);
internal sealed record RawFileEvent(string Path, string Root, string DeviceKey, DateTime At);
internal sealed record PendingFile(string Path, string Root, string DeviceKey, DateTime Due);

internal sealed class DeviceControlEngine
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex UserSid = new(@"\AS-1-[0-9]+(?:-[0-9]+)+\z", RegexOptions.CultureInvariant);
    private readonly DeviceControlStore store = new();
    private readonly Dictionary<string, TrackedDevice> tracked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppliedDeviceState> applied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> watcherDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<RawFileEvent> rawFiles = new();
    private readonly Dictionary<string, PendingFile> pendingFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> userSidCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTime fileWindowStart = DateTime.UtcNow;
    private Server? server;
    private string? serverOrigin;
    private ClientPolicy? policy;
    private DateTime lastPolicyFetch = DateTime.MinValue;
    private string lastError = "";
    private int emittedInWindow;
    private DateTime rateStart = DateTime.UtcNow;
    private readonly Dictionary<string, DateTime> blockedSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly PrintSpoolMonitor printSpool;
    private readonly FileOperationMonitor fileMonitor;
    private readonly EtwFileMonitor etw;
    private volatile ClientPolicy? printPolicy;
    private readonly Dictionary<string, List<DateTime>> usbCopyTimes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> usbMassAlerted = new(StringComparer.Ordinal);
    private DateTime lastTamperCheck = DateTime.MinValue;

    internal DeviceControlEngine()
    {
        printSpool = new PrintSpoolMonitor(HandlePrintSpool);
        etw = new EtwFileMonitor();
        fileMonitor = new FileOperationMonitor(HandleFileOperation, (path, _, action) => etw.Lookup(path, action));
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        LoadApplied();
        policy = store.ReadPolicy();
        printPolicy = policy;
        var printLoop = Task.Run(() => PrintLoopAsync(cancellationToken), CancellationToken.None);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await RunIterationAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    lastError = "Ошибка службы USB: " + (exception.Message.Length <= 160 ? exception.Message : exception.Message[..160]);
                    WriteStatus("error", SystemUser(), policy);
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            try { await ReleaseAllAsync(CancellationToken.None); } catch { }
            ClearWatchers();
            try { await printLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            printSpool.Dispose();
            etw.Dispose();
            fileMonitor.Dispose();
            store.WriteStatus(new DeviceControlStatus("stopped", policy?.Version ?? 0,
                policy?.UsbControlMode ?? "monitor", policy?.UsbControlEnabled == true, DateTime.UtcNow,
                null, lastError, printSpool.Status, etw.Status, etw.Error));
            server?.Dispose();
        }
    }

    private async Task RunIterationAsync(CancellationToken cancellationToken)
    {
        var registration = MachineRegistration.Read();
        var user = UsbControlApi.ActiveUser() ?? SystemUser();
        if (registration is null)
        {
            printPolicy = null;
            await ReleaseAllAsync(cancellationToken);
            ClearWatchers();
            tracked.Clear();
            etw.Update(null, []);
            fileMonitor.Observe(null);
            WriteStatus("not-registered", user, null);
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            return;
        }
        EnsureServer(registration);
        var now = DateTime.UtcNow;
        var rejected = false;
        if (now - lastPolicyFetch >= TimeSpan.FromSeconds(15) || lastPolicyFetch == DateTime.MinValue)
        {
            lastPolicyFetch = now;
            try
            {
                var fresh = await server!.PolicyAsync(registration.Credentials, cancellationToken);
                if (fresh is not null)
                {
                    var changed = policy is null || policy.Version != fresh.Version ||
                        policy.UsbControlEnabled != fresh.UsbControlEnabled ||
                        policy.UsbControlMode != fresh.UsbControlMode ||
                        !Same(policy.UsbAllowedDevices, fresh.UsbAllowedDevices) ||
                        !Same(policy.UsbAllowedClasses, fresh.UsbAllowedClasses) ||
                        !Same(policy.UsbExceptedUsers, fresh.UsbExceptedUsers) ||
                        !SameRules(policy.UsbMediaRules, fresh.UsbMediaRules);
                    policy = fresh;
                    store.WritePolicy(fresh);
                    lastError = changed ? "" : lastError;
                }
            }
            catch (HttpRequestException exception) when (exception.StatusCode is System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden)
            {
                rejected = true;
                policy = null;
                store.ClearPolicy();
                await ReleaseAllAsync(cancellationToken);
                ClearWatchers();
                tracked.Clear();
                lastError = "Регистрация отклонена сервером.";
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
                IOException or InvalidDataException or JsonException)
            {
                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;
                lastError = "Сервер недоступен; используется сохранённая политика.";
            }
        }
        if (rejected)
        {
            printPolicy = null;
            etw.Update(null, []);
            fileMonitor.Observe(null);
            WriteStatus("registration-rejected", user, null);
            await UploadEventsAsync(registration, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            return;
        }
        if (policy is null)
        {
            printPolicy = null;
            etw.Update(null, []);
            fileMonitor.Observe(null);
            WriteStatus("waiting-for-policy", user, null);
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            return;
        }
        printPolicy = policy;
        if (policy.TamperProtectionEnabled && now - lastTamperCheck >= TimeSpan.FromSeconds(3))
        {
            lastTamperCheck = now;
            try
            {
                var executable = Environment.ProcessPath ?? "";
                _ = TamperGuard.EnsureAgentsRunning(executable);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                UnauthorizedAccessException or IOException) { }
        }
        if (!((policy.Allows("file") && policy.FileShadowCopyEnabled) ||
              (policy.Allows("print") && policy.PrintShadowEnabled)))
            store.ClearShadows();
        etw.Update(policy, policy.Allows("usb") ? UsbRoots() : []);
        fileMonitor.Observe(etw.Status == "ready" && policy.Allows("file") ? policy : null);
        if (!policy.Allows("usb"))
        {
            if (applied.Count > 0)
                await ReleaseAllAsync(cancellationToken);
            if (tracked.Count > 0)
            {
                foreach (var item in tracked.Values)
                    EmitMount(item.Snapshot, user, item.PolicyMode, item.Decision, unmount: true);
                tracked.Clear();
            }
            ClearWatchers();
            WriteStatus("disabled", user, policy);
            await UploadEventsAsync(registration, cancellationToken);
            await UploadShadowsAsync(registration, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            return;
        }
        try
        {
            await ApplyDevicesAsync(user, cancellationToken);
        }
        catch (IOException exception)
        {
            lastError = exception.Message;
        }
        ProcessPendingFiles(user);
        EnsureWatchers();
        etw.Update(policy, UsbRoots());
        ProcessBlockedWrites(user);
        WriteStatus(UsbPolicy.Status(policy), user, policy);
        await UploadEventsAsync(registration, cancellationToken);
        await UploadShadowsAsync(registration, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
    }

    private async Task PrintLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { printSpool.Observe(printPolicy); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
            try { await Task.Delay(100, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void HandleFileOperation(string action, DateTime at, Dictionary<string, string> context, byte[]? shadow,
        string? fileName, string? mediaType, bool truncated, InitiatorInfo? initiator)
    {
        var current = policy;
        if (current?.Allows("file") != true)
            return;
        try
        {
            var actor = initiator ?? FallbackInitiator(UsbControlApi.ActiveUser());
            actor.Apply(context);
            if (!string.IsNullOrEmpty(actor.Application))
                context["application"] = actor.Application;
            var eventId = Guid.NewGuid();
            if (shadow is not null && fileName is not null && mediaType is not null)
            {
                var shadowId = Guid.NewGuid();
                context["shadowId"] = shadowId.ToString("D");
                context["sha256"] = Convert.ToHexStringLower(SHA256.HashData(shadow));
                context["fileName"] = fileName;
                context["mediaType"] = mediaType;
                context["shadowTruncated"] = truncated ? "true" : "false";
                store.WriteShadow(new ShadowCopy(shadowId, eventId, "file", fileName, mediaType, shadow, truncated, at));
            }
            store.WriteEvent(new ClientEvent(eventId, at, "file", "windows-file-ops", actor.Sid,
                actor.SessionId.ToString(CultureInfo.InvariantCulture), action, "observed", context));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            CryptographicException or InvalidOperationException or ArgumentException) { }
    }

    private static InitiatorInfo FallbackInitiator(ActiveUserInfo? user) => user is not null
        ? new InitiatorInfo(user.Sid, user.SessionId, 0, null, "active-user-fallback")
        : new InitiatorInfo("S-1-5-18", 0, 0, null, "active-user-fallback");

    private string[] UsbRoots() => tracked.Values
        .SelectMany(item => item.Snapshot.Volumes)
        .Select(volume => volume.MountPoint)
        .Where(root => root.Length >= 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && Directory.Exists(root))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private bool AllowUsbEvent(DateTime now)
    {
        if (now - rateStart > TimeSpan.FromMinutes(1))
        {
            rateStart = now;
            emittedInWindow = 0;
        }
        if (emittedInWindow >= 300)
            return false;
        emittedInWindow++;
        return true;
    }

    private void ProcessBlockedWrites(ActiveUserInfo user)
    {
        var now = DateTime.UtcNow;
        foreach (var stale in blockedSeen.Where(pair => now - pair.Value > TimeSpan.FromSeconds(5))
                     .Select(pair => pair.Key).ToArray())
            blockedSeen.Remove(stale);
        while (etw.TryDequeueBlocked(out var attempt))
        {
            var match = (Device: (UsbDeviceSnapshot?)null, State: (TrackedDevice?)null, Volume: (UsbVolumeInfo?)null,
                Root: "");
            foreach (var state in tracked.Values.ToArray())
            {
                if (state.Decision is not ("blocked" or "readonly"))
                    continue;
                foreach (var volume in state.Snapshot.Volumes)
                {
                    var root = volume.MountPoint.TrimEnd('\\');
                    if (root.Length < 2 || !char.IsAsciiLetter(root[0]) || root[1] != ':')
                        continue;
                    if (!attempt.Path.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                        !attempt.Path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                        continue;
                    match = (state.Snapshot, state, volume, root);
                    break;
                }
                if (match.State is not null)
                    break;
            }
            if (match.State is not { } deviceState || match.Volume is not { } blockedVolume || match.Device is not { } device)
                continue;
            var relative = attempt.Path[match.Root.Length..].TrimStart('\\');
            var name = Path.GetFileName(attempt.Path);
            if (relative.Length == 0 || relative.Length > 1024 || name.Length == 0 || name.Length > 160 ||
                name.StartsWith("~$", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            var key = match.State.PolicyMode + "|" + attempt.Path;
            if (blockedSeen.ContainsKey(key))
                continue;
            if (!AllowUsbEvent(now))
                continue;
            blockedSeen[key] = now;
            var actor = attempt.Initiator ?? FallbackInitiator(user);
            var context = DeviceContext(device, blockedVolume, deviceState.PolicyMode, deviceState.Decision);
            context["relativePath"] = relative;
            context["fileName"] = name;
            actor.Apply(context);
            store.WriteEvent(new ClientEvent(Guid.NewGuid(), attempt.At, "usb", "windows-usb-control",
                actor.Sid, actor.SessionId.ToString(CultureInfo.InvariantCulture), "usb-write-blocked", "observed", context));
        }
    }

    private void HandlePrintSpool(DateTime at, Dictionary<string, string> context, byte[]? shadow, string? fileName,
        string? mediaType, bool truncated)
    {
        var current = printPolicy;
        if (current?.Allows("print") != true || !current.PrintShadowEnabled || shadow is null ||
            fileName is null || mediaType is null)
            return;
        try
        {
            var eventId = Guid.NewGuid();
            var shadowId = Guid.NewGuid();
            var (sid, session, ownerSource) = ResolvePrintOwner(fileName, at);
            var fields = new Dictionary<string, string>(context, StringComparer.Ordinal)
            {
                ["shadowId"] = shadowId.ToString("D"),
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(shadow)),
                ["fileName"] = fileName,
                ["mediaType"] = mediaType,
                ["shadowTruncated"] = truncated ? "true" : "false",
                ["initiatorSource"] = ownerSource
            };
            store.WriteShadow(new ShadowCopy(shadowId, eventId, "print", fileName, mediaType, shadow, truncated, at));
            store.WriteEvent(new ClientEvent(eventId, at, "print", "windows-print-spool", sid,
                session.ToString(CultureInfo.InvariantCulture), "print-shadow-captured", "observed", fields));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            CryptographicException or InvalidOperationException or ArgumentException) { }
    }

    private (string Sid, int SessionId, string Source) ResolvePrintOwner(string fileName, DateTime at)
    {
        var active = UsbControlApi.ActiveUser();
        var owner = "";
        var bestDistance = double.MaxValue;
        try
        {
            using var jobs = new ManagementObjectSearcher("SELECT JobId,Owner,TimeSubmitted FROM Win32_PrintJob");
            foreach (ManagementObject job in jobs.Get())
            {
                var candidate = (job["Owner"]?.ToString() ?? "").Trim();
                if (candidate.Length == 0)
                    continue;
                var distance = 0d;
                try
                {
                    if (job["TimeSubmitted"] is { } submitted && submitted is not DBNull)
                    {
                        var time = Convert.ToDateTime(submitted, CultureInfo.InvariantCulture);
                        distance = Math.Abs((time - at.ToLocalTime()).TotalSeconds);
                    }
                }
                catch (Exception exception) when (exception is FormatException or InvalidCastException or ArgumentException) { }
                if (owner.Length == 0 || distance < bestDistance)
                {
                    owner = candidate;
                    bestDistance = distance;
                }
            }
        }
        catch (Exception exception) when (exception is ManagementException or COMException or InvalidOperationException
            or UnauthorizedAccessException) { }
        if (owner.Length == 0)
            return active is not null ? (active.Sid, active.SessionId, "active-user-fallback") : ("S-1-5-18", 0, "active-user-fallback");
        if (active is not null && string.Equals(active.Name, owner, StringComparison.OrdinalIgnoreCase))
            return (active.Sid, active.SessionId, "print-owner");
        string? sidValue = null;
        try
        {
            sidValue = (new NTAccount(owner).Translate(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value;
            if (sidValue is null && !owner.Contains('\\'))
                sidValue = (new NTAccount(Environment.MachineName, owner).Translate(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value;
        }
        catch (Exception exception) when (exception is IdentityNotMappedException or ArgumentException or
            System.Security.SecurityException or SystemException) { }
        if (sidValue is null)
            return active is not null ? (active.Sid, active.SessionId, "active-user-fallback") : ("S-1-5-18", 0, "active-user-fallback");
        var sessionId = FindSessionForAccount(owner, sidValue);
        return (sidValue, sessionId, "print-owner");
    }

    private static int FindSessionForAccount(string owner, string sid)
    {
        try
        {
            if (!WtsEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buffer, out var count))
                return 0;
            try
            {
                var size = Marshal.SizeOf<WtsSessionInfo>();
                for (var i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WtsSessionInfo>(IntPtr.Add(buffer, i * size));
                    if (info.SessionId == 0)
                        continue;
                    if (!WtsQuerySessionInformationW(IntPtr.Zero, info.SessionId, 5, out var userPtr, out var userBytes) ||
                        userPtr == IntPtr.Zero)
                        continue;
                    try
                    {
                        var user = userBytes > 2 ? Marshal.PtrToStringUni(userPtr) ?? "" : "";
                        if (user.Length == 0)
                            continue;
                        if (string.Equals(owner, user, StringComparison.OrdinalIgnoreCase) ||
                            owner.EndsWith("\\" + user, StringComparison.OrdinalIgnoreCase))
                            return info.SessionId;
                    }
                    finally { WtsFreeMemory(userPtr); }
                }
            }
            finally { WtsFreeMemory(buffer); }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { }
        return 0;
    }

#pragma warning disable 0649
    private struct WtsSessionInfo
    {
        public int SessionId;
        public IntPtr WinStationName;
        public int State;
    }
#pragma warning restore 0649

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WtsEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr info, out int count);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WtsQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WtsFreeMemory(IntPtr memory);

    private static ActiveUserInfo SystemUser() =>
        new("S-1-5-18", "NT AUTHORITY\\SYSTEM", new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);

    private void EnsureServer(RegisteredClient registration)
    {
        var origin = registration.Origin.ToString();
        if (server is not null && serverOrigin == origin)
            return;
        server?.Dispose();
        server = new Server(registration.Origin);
        serverOrigin = origin;
    }

    private async Task UploadEventsAsync(RegisteredClient registration, CancellationToken cancellationToken)
    {
        if (server is null)
            return;
        try
        {
            var budget = System.Diagnostics.Stopwatch.StartNew();
            for (var batches = 0; batches < 3 && budget.Elapsed < TimeSpan.FromSeconds(3); batches++)
            {
                var batch = store.PeekEvents(100);
                if (batch.Count == 0)
                    return;
                await server.SendAsync(registration.Credentials, batch.Select(item => item.Event).ToArray(), cancellationToken);
                store.AcknowledgeEvents(batch.Select(item => item.Path));
                if (batch.Count < 100)
                    return;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or
            InvalidDataException or JsonException)
        {
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                return;
        }
    }

    private async Task UploadShadowsAsync(RegisteredClient registration, CancellationToken cancellationToken)
    {
        if (server is null || policy is not { } current)
            return;
        var fileAllowed = current.Allows("file") && current.FileShadowCopyEnabled;
        var printAllowed = current.Allows("print") && current.PrintShadowEnabled;
        if (!fileAllowed && !printAllowed)
            return;
        var shadows = store.PeekShadows(20);
        if (shadows.Count == 0)
            return;
        try
        {
            foreach (var (path, shadow) in shadows)
            {
                var allowed = shadow.Category == "file" ? fileAllowed : shadow.Category == "print" && printAllowed;
                if (!allowed)
                {
                    store.AcknowledgeShadows([(path, shadow)]);
                    continue;
                }
                try
                {
                    await server.SendShadowCopyAsync(registration.Credentials, shadow, cancellationToken);
                }
                catch (MediaRejectedException)
                {
                    // Permanently rejected shadow is dropped so it does not block the remaining queue.
                }
                store.AcknowledgeShadows([(path, shadow)]);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or
            InvalidDataException or JsonException)
        {
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;
        }
    }

    private void LoadApplied()
    {
        try
        {
            var path = Path.Combine(store.Root, "applied.json");
            if (File.Exists(path))
            {
                var items = JsonSerializer.Deserialize<List<AppliedDeviceState>>(File.ReadAllBytes(path), Json) ?? [];
                foreach (var item in items)
                    if (item is { Key.Length: > 0 })
                        applied[item.Key] = item;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void SaveApplied()
    {
        try
        {
            var path = Path.Combine(store.Root, "applied.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(applied.Values.ToArray(), Json);
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private async Task ReleaseAllAsync(CancellationToken cancellationToken)
    {
        foreach (var item in applied.Values.ToArray())
        {
            if (item.DiskNumber >= 0)
                UsbControlApi.ApplyState(item.DiskNumber, false, false, out _);
        }
        applied.Clear();
        SaveApplied();
        await Task.CompletedTask;
    }

    private async Task ApplyDevicesAsync(ActiveUserInfo user, CancellationToken cancellationToken)
    {
        var devices = UsbControlApi.Disks();
        var present = new HashSet<string>(StringComparer.Ordinal);
        string? failure = null;
        foreach (var device in devices)
        {
            present.Add(device.Key);
            if (tracked.TryGetValue(device.Key, out var existing) && device.Volumes.Count == 0)
                device.Volumes.AddRange(existing.Snapshot.Volumes);
            var (decision, policyMode) = Decide(device, policy!, user);
            var isNew = !tracked.ContainsKey(device.Key);
            var previous = isNew ? null : existing;
            var changed = previous is not null && (previous.Decision != decision || previous.PolicyMode != policyMode);
            if (isNew)
                EmitMount(device, user, policyMode, decision, unmount: false);
            tracked[device.Key] = new TrackedDevice(device, decision, policyMode);
            if (device.DiskNumber >= 0 && decision is "blocked" or "readonly" or "allowed" or "monitored")
            {
                var hadApplied = applied.ContainsKey(device.Key);
                if (!EnsureEnforcement(device, decision))
                {
                    failure = lastError;
                }
                else if (decision is "blocked" or "readonly" && (isNew || changed || !hadApplied))
                {
                    EmitEnforcement(device, user, policyMode, decision);
                }
            }
        }
        foreach (var key in tracked.Keys.Where(key => !present.Contains(key)).ToArray())
        {
            var item = tracked[key];
            EmitMount(item.Snapshot, user, item.PolicyMode, item.Decision, unmount: true);
            tracked.Remove(key);
            if (applied.Remove(key))
                SaveApplied();
        }
        if (failure is not null)
            lastError = failure;
        else if (lastError.StartsWith("Не удалось применить режим USB", StringComparison.Ordinal) ||
                 lastError.StartsWith("Windows ", StringComparison.Ordinal))
            lastError = "";
        await Task.CompletedTask;
    }

    private bool EnsureEnforcement(UsbDeviceSnapshot device, string decision)
    {
        if (device.DiskNumber < 0)
            return true; // CD/DVD and MTP are inventory-only without a volume filter.
        if (decision is "allowed" or "monitored")
        {
            if (!applied.TryGetValue(device.Key, out var current))
                return true;
            if (current.DiskNumber >= 0)
                UsbControlApi.ApplyState(current.DiskNumber, false, false, out _);
            applied.Remove(device.Key);
            SaveApplied();
            return true;
        }
        if (decision == "blocked")
        {
            if (!UsbControlApi.ApplyState(device.DiskNumber, true, false, out var error))
            {
                lastError = "Не удалось применить режим USB: " + error;
                return false;
            }
            applied[device.Key] = new AppliedDeviceState(device.Key, device.DiskNumber, true, false, "blocked");
            SaveApplied();
            return true;
        }
        if (!UsbControlApi.ApplyState(device.DiskNumber, false, true, out var readOnlyError))
        {
            lastError = "Не удалось применить режим USB: " + readOnlyError;
            return false;
        }
        applied[device.Key] = new AppliedDeviceState(device.Key, device.DiskNumber, false, true, "readonly");
        SaveApplied();
        return true;
    }

    private (string Decision, string PolicyMode) Decide(UsbDeviceSnapshot device, ClientPolicy current, ActiveUserInfo user) =>
        UsbPolicy.Decide(current, device.DeviceClass, device.DeviceInstanceId, device.VidPid, device.HardwareSerial,
            device.Volumes.Select(volume => volume.Serial).ToArray(), UserExcepted(current, user));

    private bool UserExcepted(ClientPolicy current, ActiveUserInfo user)
    {
        foreach (var entry in current.UsbExceptedUsers ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            var value = entry.Trim();
            if (UserSid.IsMatch(value))
            {
                if (string.Equals(user.Sid, value, StringComparison.OrdinalIgnoreCase) ||
                    user.Groups.Contains(value))
                    return true;
            }
            else if (string.Equals(user.Name, value, StringComparison.OrdinalIgnoreCase))
                return true;
            else if (ResolveSid(value) is { } sid &&
                     (string.Equals(user.Sid, sid, StringComparison.OrdinalIgnoreCase) || user.Groups.Contains(sid)))
                return true;
        }
        return false;
    }

    private string? ResolveSid(string account)
    {
        if (userSidCache.TryGetValue(account, out var cached))
            return cached;
        string? sid = null;
        try
        {
            var translated = new NTAccount(account).Translate(typeof(SecurityIdentifier));
            sid = translated.Value;
        }
        catch (Exception exception) when (exception is IdentityNotMappedException or ArgumentException or
            System.Security.SecurityException or SystemException) { }
        userSidCache[account] = sid;
        return sid;
    }

    private void EmitMount(UsbDeviceSnapshot device, ActiveUserInfo user, string policyMode, string decision, bool unmount)
    {
        foreach (var volume in device.Volumes)
        {
            var context = DeviceContext(device, volume, policyMode, decision);
            store.WriteEvent(new ClientEvent(Guid.NewGuid(), DateTime.UtcNow, "usb", "windows-usb-control",
                user.Sid, user.SessionId.ToString(CultureInfo.InvariantCulture),
                unmount ? "usb-volume-unmounted" : "usb-volume-mounted", "observed", context));
        }
    }

    private void EmitEnforcement(UsbDeviceSnapshot device, ActiveUserInfo user, string policyMode, string decision)
    {
        var volume = device.Volumes.FirstOrDefault() ?? new UsbVolumeInfo("DEV:" + device.DeviceInstanceId.GetHashCode().ToString("X8", CultureInfo.InvariantCulture),
            "", "", "", device.SizeBytes);
        var context = DeviceContext(device, volume, policyMode, decision);
        store.WriteEvent(new ClientEvent(Guid.NewGuid(), DateTime.UtcNow, "usb", "windows-usb-control",
            user.Sid, user.SessionId.ToString(CultureInfo.InvariantCulture),
            decision == "blocked" ? "usb-device-blocked" : "usb-device-readonly", "observed", context));
    }

    private static Dictionary<string, string> DeviceContext(UsbDeviceSnapshot device, UsbVolumeInfo volume,
        string policyMode, string decision)
    {
        var context = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["deviceClass"] = device.DeviceClass,
            ["deviceInstanceId"] = device.DeviceInstanceId,
            ["volumeSerial"] = volume.Serial,
            ["usbPolicyMode"] = policyMode,
            ["usbDecision"] = decision
        };
        if (device.VidPid.Length > 0) context["vidPid"] = device.VidPid;
        if (device.HardwareSerial.Length > 0) context["hardwareSerial"] = device.HardwareSerial;
        if (volume.MountPoint.Length > 0) context["mountPoint"] = volume.MountPoint;
        if (volume.Label.Length > 0) context["volumeLabel"] = volume.Label;
        if (volume.FileSystem.Length > 0) context["fileSystem"] = volume.FileSystem;
        var size = volume.SizeBytes > 0 ? volume.SizeBytes : device.SizeBytes;
        if (size > 0) context["totalBytes"] = size.ToString(CultureInfo.InvariantCulture);
        return context;
    }

    private void EnsureWatchers()
    {
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in tracked.Values)
        {
            if (item.Decision == "blocked" || item.Snapshot.DiskNumber < 0)
                continue;
            foreach (var volume in item.Snapshot.Volumes)
            {
                if (volume.MountPoint.Length < 3 || volume.MountPoint[1] != ':')
                    continue;
                if (Directory.Exists(volume.MountPoint))
                    wanted[volume.MountPoint] = item.Snapshot.Key;
            }
        }
        foreach (var root in watchers.Keys.Where(root => !wanted.ContainsKey(root)).ToArray())
        {
            try { watchers[root].EnableRaisingEvents = false; watchers[root].Dispose(); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
            watchers.Remove(root);
            watcherDevices.Remove(root);
        }
        foreach (var pair in wanted)
        {
            if (watchers.ContainsKey(pair.Key))
                continue;
            try
            {
                var watcher = new FileSystemWatcher(pair.Key)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                        NotifyFilters.Size | NotifyFilters.CreationTime,
                    InternalBufferSize = 32768
                };
                var root = pair.Key;
                var deviceKey = pair.Value;
                watcher.Created += (_, args) => EnqueueFile(root, deviceKey, args.FullPath);
                watcher.Changed += (_, args) => EnqueueFile(root, deviceKey, args.FullPath);
                watcher.Renamed += (_, args) => EnqueueFile(root, deviceKey, args.FullPath);
                watcher.EnableRaisingEvents = true;
                watchers[root] = watcher;
                watcherDevices[root] = deviceKey;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                lastError = "Не удалось наблюдать съёмный том.";
            }
        }
    }

    private void EnqueueFile(string root, string deviceKey, string path)
    {
        if (rawFiles.Count < 512)
            rawFiles.Enqueue(new RawFileEvent(path, root, deviceKey, DateTime.UtcNow));
    }

    private void ClearWatchers()
    {
        foreach (var watcher in watchers.Values)
        {
            try { watcher.EnableRaisingEvents = false; watcher.Dispose(); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
        }
        watchers.Clear();
        watcherDevices.Clear();
        rawFiles.Clear();
        pendingFiles.Clear();
    }

    private void ProcessPendingFiles(ActiveUserInfo user)
    {
        while (rawFiles.TryDequeue(out var raw))
        {
            var name = Path.GetFileName(raw.Path);
            if (name.Length == 0 || name.StartsWith("~$", StringComparison.Ordinal) ||
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = raw.Path.StartsWith(raw.Root, StringComparison.OrdinalIgnoreCase)
                ? raw.Path[raw.Root.Length..].TrimStart('\\') : "";
            if (relative.Length == 0 || relative.Length > 1024 ||
                relative.StartsWith("$RECYCLE.BIN\\", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("System Volume Information\\", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!pendingFiles.ContainsKey(raw.Path) && pendingFiles.Count < 256)
                pendingFiles[raw.Path] = new PendingFile(raw.Path, raw.Root, raw.DeviceKey,
                    raw.At.AddMilliseconds(800));
        }
        var now = DateTime.UtcNow;
        foreach (var pair in pendingFiles.Where(item => item.Value.Due <= now).ToArray())
        {
            pendingFiles.Remove(pair.Key);
            var item = pair.Value;
            if (!tracked.TryGetValue(item.DeviceKey, out var deviceState) || deviceState.Decision == "blocked")
                continue;
            var device = deviceState.Snapshot;
            var volume = device.Volumes.FirstOrDefault(v => string.Equals(v.MountPoint, item.Root, StringComparison.OrdinalIgnoreCase));
            if (volume is null)
                continue;
            try
            {
                var info = new FileInfo(item.Path);
                if (!info.Exists || info.Length <= 0 || Directory.Exists(item.Path))
                    continue;
                var relative = item.Path[item.Root.Length..].TrimStart('\\');
                var fileName = info.Name.Length <= 160 ? info.Name : info.Name[^160..];
                var context = DeviceContext(device, volume, deviceState.PolicyMode, deviceState.Decision);
                context["relativePath"] = relative;
                context["fileName"] = fileName;
                context["fileSize"] = info.Length.ToString(CultureInfo.InvariantCulture);
                context["mediaType"] = FileOperationMonitor.MediaType(info.Extension);
                if (!AllowUsbEvent(now))
                    continue;
                var actor = etw.Lookup(item.Path, "usb-file-copied") ?? FallbackInitiator(user);
                actor.Apply(context);
                store.WriteEvent(new ClientEvent(Guid.NewGuid(), DateTime.UtcNow, "usb", "windows-usb-control",
                    actor.Sid, actor.SessionId.ToString(CultureInfo.InvariantCulture), "usb-file-copied", "observed", context));
                TrackUsbMassCopy(item.DeviceKey, device, volume, deviceState.PolicyMode, deviceState.Decision, actor);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    private void TrackUsbMassCopy(string deviceKey, UsbDeviceSnapshot device, UsbVolumeInfo volume,
        string policyMode, string decision, InitiatorInfo actor)
    {
        var current = policy;
        if (current is not { UsbMassCopyEnabled: true } || !current.Allows("usb"))
            return;
        var now = DateTime.UtcNow;
        var window = TimeSpan.FromSeconds(Math.Clamp(current.UsbMassCopyWindowSeconds, 10, 3600));
        var threshold = Math.Clamp(current.UsbMassCopyFiles, 2, 1000);
        if (!usbCopyTimes.TryGetValue(deviceKey, out var times))
            usbCopyTimes[deviceKey] = times = new List<DateTime>();
        times.Add(now);
        times.RemoveAll(at => now - at > window);
        if (times.Count < threshold)
            return;
        if (usbMassAlerted.TryGetValue(deviceKey, out var alerted) && now - alerted < window)
            return;
        usbMassAlerted[deviceKey] = now;
        var context = DeviceContext(device, volume, policyMode, decision);
        actor.Apply(context);
        context["fileCount"] = Math.Min(times.Count, 100000).ToString(CultureInfo.InvariantCulture);
        context["windowSeconds"] = ((int)window.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        store.WriteEvent(new ClientEvent(Guid.NewGuid(), now, "usb", "windows-usb-control",
            actor.Sid, actor.SessionId.ToString(CultureInfo.InvariantCulture), "usb-mass-copy", "observed", context));
        times.Clear();
    }

    private void WriteStatus(string status, ActiveUserInfo user, ClientPolicy? current)
    {
        var mode = current?.UsbControlEnabled == true ? current.UsbControlMode : "monitor";
        store.WriteStatus(new DeviceControlStatus(status, current?.Version ?? 0, mode,
            current?.UsbControlEnabled == true, DateTime.UtcNow, user.Name,
            lastError.Length <= 200 ? lastError : lastError[..200],
            current?.Allows("print") == true ? printSpool.Status : "disabled", etw.Status, etw.Error));
    }

    private static bool Same(string[]? left, string[]? right) =>
        (left ?? []).SequenceEqual(right ?? [], StringComparer.OrdinalIgnoreCase);

    private static bool SameRules(UsbMediaRule[]? left, UsbMediaRule[]? right)
    {
        var a = (left ?? []).OrderBy(x => x.Serial, StringComparer.Ordinal).ThenBy(x => x.Mode, StringComparer.Ordinal).ToArray();
        var b = (right ?? []).OrderBy(x => x.Serial, StringComparer.Ordinal).ThenBy(x => x.Mode, StringComparer.Ordinal).ToArray();
        return a.Length == b.Length && a.Zip(b).All(pair => pair.First.Serial == pair.Second.Serial &&
            pair.First.HardwareSerial == pair.Second.HardwareSerial && pair.First.Mode == pair.Second.Mode);
    }
}
