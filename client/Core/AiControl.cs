using System.Text.RegularExpressions;

namespace DLPsimple.Client;

public sealed record AiControlSettings(
    string[]? Clients = null, bool DetectSecrets = false, bool CaptureOnFocus = false)
{
    public bool Matches(string? application) =>
        application is not null && Clients?.Contains(application, StringComparer.OrdinalIgnoreCase) == true;
}

public static class SecretDetector
{
    private const int MaxScanChars = 1_000_000;
    private static readonly (string Name, Regex Pattern)[] Detectors =
    [
        ("aws-access-key", new Regex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)),
        ("github-token", new Regex(@"\b(?:gh[pousr]_[A-Za-z0-9]{36}|github_pat_[A-Za-z0-9_]{22,120})\b", RegexOptions.CultureInvariant)),
        ("private-key", new Regex(@"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----", RegexOptions.CultureInvariant)),
        ("slack-token", new Regex(@"\bxox[abprs]-[A-Za-z0-9-]{10,100}\b", RegexOptions.CultureInvariant)),
        ("ai-api-key", new Regex(@"\bsk-(?:(?:proj|svcacct|admin)-[A-Za-z0-9_-]{20,160}|ant-[A-Za-z0-9_-]{20,160}|[A-Za-z0-9]{48})\b", RegexOptions.CultureInvariant)),
        ("google-api-key", new Regex(@"\bAIza[0-9A-Za-z_-]{35}\b", RegexOptions.CultureInvariant))
    ];

    public static string? Detect(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.Length > MaxScanChars)
            text = text[..MaxScanChars];
        foreach (var (name, pattern) in Detectors)
        {
            if (pattern.IsMatch(text))
                return name;
        }
        return null;
    }
}
