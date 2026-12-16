using System.Net;
using System.Text.RegularExpressions;

namespace DLPsimple.InstallerTool;

internal static partial class TargetParser
{
    internal const int MaxTargets = 50;
    private const int MaxExpanded = 1024;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,126}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostPattern();

    internal static List<string> ParseNames(string? text)
    {
        var targets = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (text ?? "").Split(['\r', '\n', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var target = raw.Trim();
            if (!HostPattern().IsMatch(target))
                throw new ArgumentException($"Некорректное имя компьютера: «{target}». Укажите имя или IPv4-адрес без пробелов и слэшей.");
            if (seen.Add(target)) targets.Add(target);
        }
        return targets;
    }

    internal static List<string> Expand(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) throw new ArgumentException("Укажите IPv4-адрес, диапазон или подсеть.");
        if (value.Contains('/'))
        {
            var parts = value.Split('/', 2);
            if (!TryIpv4(parts[0], out var start) || !int.TryParse(parts[1], out var prefix) || prefix is < 20 or > 32)
                throw new ArgumentException("Подсеть указывается в виде 192.168.1.0/24 (маска от /20 до /32).");
            var count = 1 << (32 - prefix);
            var first = prefix == 32 ? start : start & (uint.MaxValue << (32 - prefix));
            return Enumerable.Range(0, Math.Min(count, 1024)).Select(offset => Format(first + (uint)offset)).ToList();
        }
        if (value.Contains('-'))
        {
            var parts = value.Split('-', 2);
            if (!TryIpv4(parts[0], out var first) || !TryIpv4(parts[1], out var last) || first > last)
                throw new ArgumentException("Диапазон указывается в виде 192.168.1.10-192.168.1.20.");
            if (last - first >= MaxExpanded) throw new ArgumentException("Диапазон слишком велик: не более 1024 адресов.");
            return Enumerable.Range(0, (int)(last - first + 1)).Select(offset => Format(first + (uint)offset)).ToList();
        }
        if (!TryIpv4(value, out _)) throw new ArgumentException("Некорректный IPv4-адрес.");
        return [value];
    }

    internal static bool TryIpv4(string? text, out uint value)
    {
        value = 0;
        if (!IPAddress.TryParse(text?.Trim(), out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        return text!.Trim().Split('.').Length == 4;
    }

    internal static string Format(uint value) =>
        $"{(value >> 24) & 255}.{(value >> 16) & 255}.{(value >> 8) & 255}.{value & 255}";

    internal static string AccountDisplay(string username)
    {
        var trimmed = username.Trim();
        return trimmed.Length == 0 ? "Учётная запись не указана" : trimmed;
    }
}
