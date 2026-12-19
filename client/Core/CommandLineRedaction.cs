using System.Text.RegularExpressions;

namespace DLPsimple.Client;

public static partial class CommandLineRedaction
{
    private static readonly Regex NamedSecret = new(
        @"(?i)((?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret|authorization)\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s,;]+)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly Regex FlagSecret = new(
        @"(?i)((?:--?|/)(?:password|passwd|pwd|secret|token|api-?key|client-?secret|access-?token|credential)\s+)(?:""[^""]*""|'[^']*'|[^\s,;]+)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly Regex Bearer = new(
        @"(?i)(\bBearer\s+)[A-Za-z0-9._~+/=-]+",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public static string? Redact(string? value, int maxLength = 1024)
    {
        if (string.IsNullOrWhiteSpace(value) || maxLength < 16)
            return null;
        var cleaned = new string(value.Where(ch => !char.IsControl(ch) || ch == '\t').ToArray()).Trim();
        if (cleaned.Length == 0)
            return null;
        var redacted = Bearer.Replace(cleaned, "$1***");
        redacted = NamedSecret.Replace(redacted, "$1***");
        redacted = FlagSecret.Replace(redacted, "$1***");
        return redacted.Length > maxLength ? redacted[..(maxLength - 3)] + "..." : redacted;
    }
}
