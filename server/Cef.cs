using System.Text;

internal static class Cef
{
    private static readonly string ProductVersion =
        typeof(Cef).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    internal static string Line(string signatureId, string name, int severity,
        IReadOnlyDictionary<string, string>? extensions = null)
    {
        var builder = new StringBuilder("CEF:0|DLPsimple|DLPsimple|")
            .Append(ProductVersion).Append('|').Append(Header(signatureId)).Append('|')
            .Append(Header(name)).Append('|').Append(Math.Clamp(severity, 0, 10));
        foreach (var (key, value) in extensions ?? new Dictionary<string, string>())
            builder.Append(' ').Append(key).Append('=').Append(Extension(value));
        return builder.ToString();
    }

    private static string Header(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("|", "\\|", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string Extension(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("=", "\\=", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);
}
