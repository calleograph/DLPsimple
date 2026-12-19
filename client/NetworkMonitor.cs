using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Xml;
using System.Xml.Linq;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class NetworkMonitor
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const int UdpTableOwnerPidAll = 1;
    private const int TcpStateEstablished = 5;
    private const string DnsChannel = "Microsoft-Windows-DNS-Client/Operational";
    private readonly Storage storage;
    private readonly string account;
    private readonly Action<string, DateTime, Dictionary<string, string>> publish;
    private readonly int sessionId;
    private readonly Dictionary<string, long> active = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (string Name, int Session)> processes = new();
    private long lastPoll;
    private long windowStart;
    private int windowCount;
    private bool throttled;
    private DateTime activeSince;
    private string status = "disabled";

    public NetworkMonitor(Storage storage, string account, Action<string, DateTime, Dictionary<string, string>> publish)
    {
        this.storage = storage;
        this.account = account;
        this.publish = publish;
        using var process = Process.GetCurrentProcess();
        sessionId = process.SessionId;
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy)
    {
        if (policy?.Allows("network") != true)
        {
            active.Clear();
            lastPoll = 0;
            status = "disabled";
            return;
        }
        if (status == "disabled")
            activeSince = DateTime.UtcNow;
        var now = Environment.TickCount64;
        if (lastPoll != 0 && now - lastPoll < 1500)
            return;
        lastPoll = now;
        var at = DateTime.UtcNow;
        var failed = false;
        try
        {
            PollConnections(policy, at);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or
            NotSupportedException or UnauthorizedAccessException)
        {
            failed = true;
            active.Clear();
        }
        try
        {
            PollDns(policy, at);
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException or
            InvalidOperationException or System.Security.SecurityException or IOException or FormatException)
        {
            // DNS logging is optional; connection metadata remains available when the channel is unreadable.
        }
        status = failed ? "network-unavailable" : throttled ? "network-throttled" : "ready";
    }

    private void PollConnections(ClientPolicy policy, DateTime at)
    {
        var rows = ReadTcpRows();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.State != TcpStateEstablished || row.RemotePort is <= 0 or > 65535 || row.LocalPort is <= 0 or > 65535)
                continue;
            if (IPAddress.IsLoopback(row.Remote) || row.Remote.Equals(IPAddress.Any) || row.Remote.Equals(IPAddress.IPv6Any) ||
                row.Remote.IsIPv6Multicast)
                continue;
            var pid = (int)row.Pid;
            if (pid <= 4 || pid == Environment.ProcessId)
                continue;
            if (!processes.TryGetValue(pid, out var process))
            {
                try
                {
                    using var native = Process.GetProcessById(pid);
                    var name = native.ProcessName.ToLowerInvariant();
                    if (!name.EndsWith(".exe", StringComparison.Ordinal))
                        name += ".exe";
                    process = (name, native.SessionId);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                    System.ComponentModel.Win32Exception)
                {
                    process = ("", -1);
                }
                if (processes.Count > 512)
                    processes.Clear();
                processes[pid] = process;
            }
            if (process.Session != sessionId || process.Name.Length == 0 ||
                process.Name == "dlpsimple.client.exe" || policy.NetworkExcludesApplication(process.Name))
                continue;
            var key = string.Create(CultureInfo.InvariantCulture,
                $"{row.Protocol}|{row.Local}|{row.LocalPort}|{row.Remote}|{row.RemotePort}|{pid}");
            if (next.Count < 2000)
                next[key] = at.Ticks;
            if (active.ContainsKey(key) || !seen.Add(key))
                continue;
            if (!AllowEvent(policy, at))
                continue;
            var context = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["protocol"] = "tcp",
                ["application"] = process.Name,
                ["processId"] = pid.ToString(CultureInfo.InvariantCulture),
                ["remoteAddress"] = row.Remote.ToString(),
                ["remotePort"] = row.RemotePort.ToString(CultureInfo.InvariantCulture),
                ["localPort"] = row.LocalPort.ToString(CultureInfo.InvariantCulture),
                ["networkService"] = NetworkClassifier.Service(row.RemotePort, process.Name)
            };
            publish("connection-opened", at, context);
        }
        foreach (var row in ReadUdpRows())
        {
            var pid = (int)row.Pid;
            if (pid <= 4 || pid == Environment.ProcessId)
                continue;
            if (!processes.TryGetValue(pid, out var process))
            {
                try
                {
                    using var native = Process.GetProcessById(pid);
                    var name = native.ProcessName.ToLowerInvariant();
                    if (!name.EndsWith(".exe", StringComparison.Ordinal))
                        name += ".exe";
                    process = (name, native.SessionId);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                    System.ComponentModel.Win32Exception)
                {
                    process = ("", -1);
                }
                if (processes.Count > 512)
                    processes.Clear();
                processes[pid] = process;
            }
            if (process.Session != sessionId || process.Name.Length == 0 ||
                process.Name == "dlpsimple.client.exe" || policy.NetworkExcludesApplication(process.Name) ||
                row.LocalPort is <= 0 or > 65535)
                continue;
            var key = string.Create(CultureInfo.InvariantCulture, $"udp|{row.Family}|{row.Local}|{row.LocalPort}|{pid}");
            if (next.Count < 2000)
                next[key] = at.Ticks;
            if (active.ContainsKey(key) || !seen.Add(key) || !AllowEvent(policy, at))
                continue;
            publish("udp-endpoint-observed", at, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["protocol"] = "udp",
                ["application"] = process.Name,
                ["processId"] = pid.ToString(CultureInfo.InvariantCulture),
                ["localAddress"] = row.Local.ToString(),
                ["localPort"] = row.LocalPort.ToString(CultureInfo.InvariantCulture),
                ["networkService"] = NetworkClassifier.Service(row.LocalPort, process.Name)
            });
        }
        active.Clear();
        foreach (var pair in next)
            active[pair.Key] = pair.Value;
    }

    private bool AllowEvent(ClientPolicy policy, DateTime at)
    {
        var now = Environment.TickCount64;
        if (windowStart == 0 || now - windowStart >= 60_000)
        {
            windowStart = now;
            windowCount = 0;
            throttled = false;
        }
        if (windowCount >= policy.EffectiveNetworkMaxEvents)
        {
            throttled = true;
            return false;
        }
        windowCount++;
        return true;
    }

    private void PollDns(ClientPolicy policy, DateTime at)
    {
        var enabled = false;
        try
        {
            using var configuration = new EventLogConfiguration(DnsChannel);
            enabled = configuration.IsEnabled;
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException)
        {
            return;
        }
        if (!enabled)
            return;
        var cursor = storage.ReadState<DnsCursor>("dns.cursor");
        EventBookmark? bookmark = null;
        if (!string.IsNullOrEmpty(cursor?.Bookmark))
        {
            try { bookmark = new EventBookmark(cursor.Bookmark); }
            catch (Exception exception) when (exception is ArgumentException or XmlException)
            {
                bookmark = null;
            }
        }
        var query = new XElement("QueryList", new XElement("Query", new XAttribute("Id", 0),
            new XAttribute("Path", DnsChannel), new XElement("Select", new XAttribute("Path", DnsChannel),
                "*[System[EventID=3008]]"))).ToString(SaveOptions.DisableFormatting);
        EventLogReader? reader = null;
        try
        {
            reader = new EventLogReader(new EventLogQuery(DnsChannel, PathType.LogName, query), bookmark);
        }
        catch (EventLogException) when (bookmark is not null)
        {
            bookmark = null;
            reader = new EventLogReader(new EventLogQuery(DnsChannel, PathType.LogName, query), null);
        }
        using (reader)
        {
            string? nextBookmark = null;
            DateTime nextTime = cursor?.Timestamp ?? at;
            for (var index = 0; index < 200; index++)
            {
                using var record = reader.ReadEvent() as EventLogRecord;
                if (record is null)
                    break;
                if (record.Id != 3008 || record.RecordId is null || record.TimeCreated is not { } created)
                    continue;
                if (record.UserId?.Value is not { } sid || !string.Equals(sid, account, StringComparison.OrdinalIgnoreCase))
                    continue;
                using var selector = new EventLogPropertySelector([
                    "Event/EventData/Data[@Name='QueryName']",
                    "Event/EventData/Data[@Name='QueryType']",
                    "Event/EventData/Data[@Name='QueryStatus']"
                ]);
                var values = record.GetPropertyValues(selector);
                var name = Convert.ToString(values.ElementAtOrDefault(0), CultureInfo.InvariantCulture)?.Trim().TrimEnd('.').ToLowerInvariant();
                var typeText = Convert.ToString(values.ElementAtOrDefault(1), CultureInfo.InvariantCulture);
                var queryStatus = Convert.ToString(values.ElementAtOrDefault(2), CultureInfo.InvariantCulture);
                var utc = created.ToUniversalTime();
                nextBookmark = record.Bookmark.BookmarkXml;
                nextTime = utc;
                if (utc < activeSince || queryStatus != "0" || string.IsNullOrEmpty(name) || name.Length > 253 ||
                    !int.TryParse(typeText, NumberStyles.None, CultureInfo.InvariantCulture, out var typeCode) ||
                    policy.NetworkExcludesDomain(name))
                    continue;
                if (!AllowEvent(policy, utc))
                    continue;
                publish("dns-query", utc, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["domain"] = name,
                    ["queryType"] = NetworkClassifier.MaskDnsType(typeCode)
                });
            }
            if (nextBookmark is not null)
                storage.WriteState("dns.cursor", new DnsCursor(nextBookmark, nextTime));
        }
    }

    private static List<TcpRow> ReadTcpRows()
    {
        var rows = new List<TcpRow>();
        Read(AfInet, rows);
        Read(AfInet6, rows);
        return rows;

        static void Read(int family, List<TcpRow> output)
        {
            var size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidAll, 0);
            if (size <= 0)
                return;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidAll, 0);
                if (result != 0)
                    throw new System.ComponentModel.Win32Exception((int)result);
                var count = Marshal.ReadInt32(buffer);
                var rowSize = family == AfInet ? 24 : 56;
                for (var index = 0; index < count; index++)
                {
                    var ptr = IntPtr.Add(buffer, sizeof(int) + index * rowSize);
                    if (family == AfInet)
                    {
                        var localBytes = new byte[4];
                        Marshal.Copy(IntPtr.Add(ptr, 4), localBytes, 0, 4);
                        var remoteBytes = new byte[4];
                        Marshal.Copy(IntPtr.Add(ptr, 12), remoteBytes, 0, 4);
                        var state = Marshal.ReadInt32(ptr, 0);
                        var localPort = SwapPort(Marshal.ReadInt32(ptr, 8));
                        var remotePort = SwapPort(Marshal.ReadInt32(ptr, 16));
                        var pid = (uint)Marshal.ReadInt32(ptr, 20);
                        output.Add(new TcpRow("ipv4", state, new IPAddress(localBytes), localPort,
                            new IPAddress(remoteBytes), remotePort, pid == 0 ? 4u : pid));
                    }
                    else
                    {
                        var localBytes = new byte[16];
                        Marshal.Copy(IntPtr.Add(ptr, 0), localBytes, 0, 16);
                        var localPort = SwapPort(Marshal.ReadInt32(ptr, 20));
                        var remoteBytes = new byte[16];
                        Marshal.Copy(IntPtr.Add(ptr, 24), remoteBytes, 0, 16);
                        var remotePort = SwapPort(Marshal.ReadInt32(ptr, 44));
                        var state = Marshal.ReadInt32(ptr, 48);
                        var pid = (uint)Marshal.ReadInt32(ptr, 52);
                        output.Add(new TcpRow("ipv6", state, new IPAddress(localBytes), localPort,
                            new IPAddress(remoteBytes), remotePort, pid == 0 ? 4u : pid));
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        static int SwapPort(int raw)
        {
            var value = (ushort)(raw & 0xFFFF);
            return ((value & 0xFF) << 8) | ((value >> 8) & 0xFF);
        }
    }

    private static List<UdpRow> ReadUdpRows()
    {
        var rows = new List<UdpRow>();
        Read(AfInet, rows);
        Read(AfInet6, rows);
        return rows;

        static void Read(int family, List<UdpRow> output)
        {
            var size = 0;
            _ = GetExtendedUdpTable(IntPtr.Zero, ref size, false, family, UdpTableOwnerPidAll, 0);
            if (size <= 0)
                return;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = GetExtendedUdpTable(buffer, ref size, false, family, UdpTableOwnerPidAll, 0);
                if (result != 0)
                    throw new System.ComponentModel.Win32Exception((int)result);
                var count = Marshal.ReadInt32(buffer);
                var rowSize = family == AfInet ? 12 : 28;
                for (var index = 0; index < count; index++)
                {
                    var ptr = IntPtr.Add(buffer, sizeof(int) + index * rowSize);
                    if (family == AfInet)
                    {
                        var localBytes = new byte[4];
                        Marshal.Copy(ptr, localBytes, 0, 4);
                        var localPort = SwapPort(Marshal.ReadInt32(ptr, 4));
                        var pid = (uint)Marshal.ReadInt32(ptr, 8);
                        output.Add(new UdpRow("ipv4", new IPAddress(localBytes), localPort, pid == 0 ? 4u : pid));
                    }
                    else
                    {
                        var localBytes = new byte[16];
                        Marshal.Copy(ptr, localBytes, 0, 16);
                        var localPort = SwapPort(Marshal.ReadInt32(ptr, 20));
                        var pid = (uint)Marshal.ReadInt32(ptr, 24);
                        output.Add(new UdpRow("ipv6", new IPAddress(localBytes), localPort, pid == 0 ? 4u : pid));
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        static int SwapPort(int raw)
        {
            var value = (ushort)(raw & 0xFFFF);
            return ((value & 0xFF) << 8) | ((value >> 8) & 0xFF);
        }
    }

    private sealed record DnsCursor(string Bookmark, DateTime Timestamp);
    private sealed record TcpRow(string Protocol, int State, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort, uint Pid);
    private sealed record UdpRow(string Family, IPAddress Local, int LocalPort, uint Pid);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int family, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int family, int tableClass, uint reserved);
}
