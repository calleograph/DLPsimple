using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DLPsimple.Client;

public static class NetworkClassifier
{
    private static readonly HashSet<string> P2pProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "bittorrent.exe", "utorrent.exe", "qbittorrent.exe", "transmission.exe", "transmission-qt.exe",
        "deluge.exe", "vuze.exe", "tixati.exe", "aria2c.exe", "emule.exe", "nicotine.exe"
    };

    public static string Service(int remotePort, string? application)
    {
        if (application is not null && P2pProcesses.Contains(application))
            return "p2p";
        return remotePort switch
        {
            80 or 8000 or 8080 => "http",
            443 or 8443 => "https",
            25 or 465 or 587 => "smtp",
            143 or 993 => "imap",
            110 or 995 => "pop3",
            20 or 21 => "ftp",
            53 => "dns",
            3128 or 8888 or 1080 => "proxy",
            1194 or 500 or 4500 or 1723 or 51820 => "vpn",
            _ => "other"
        };
    }

    public static bool IsExcludedDomain(IEnumerable<string>? excluded, string host)
    {
        var clean = host.Trim().TrimEnd('.').ToLowerInvariant();
        foreach (var item in excluded ?? [])
        {
            var suffix = item.Trim().TrimStart('*', '.').TrimEnd('.').ToLowerInvariant();
            if (suffix.Length > 0 && (clean == suffix || clean.EndsWith("." + suffix, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    public static bool HostMatches(IEnumerable<string>? entries, string host)
    {
        var clean = host.Trim().TrimEnd('.').ToLowerInvariant();
        foreach (var item in entries ?? [])
        {
            var suffix = item.Trim().TrimStart('*', '.').TrimEnd('.').ToLowerInvariant();
            if (suffix.Length > 0 && (clean == suffix || clean.EndsWith("." + suffix, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    public static string MaskDnsType(int code) => code switch
    {
        1 => "A",
        2 => "NS",
        5 => "CNAME",
        6 => "SOA",
        12 => "PTR",
        511 => "ANY",
        15 => "MX",
        16 => "TXT",
        28 => "AAAA",
        33 => "SRV",
        43 => "DS",
        52 => "TLSA",
        257 => "CAA",
        35 => "NAPTR",
        65 => "HTTPS",
        64 => "SVCB",
        _ => "OTHER"
    };
}

public sealed record ParsedMail(
    string Direction, string Protocol, string Sender, string Recipients, string Subject,
    string Body, int AttachmentCount, string AttachmentNames);

public static class MailMbox
{
    public static ParsedMail Parse(string raw, string pathHint)
    {
        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        var envelopeSender = "";
        if (text.StartsWith("From ", StringComparison.Ordinal))
        {
            var end = text.IndexOf('\n');
            var envelope = end < 0 ? text[5..] : text[5..end];
            envelopeSender = EnvelopeAddress(envelope);
            text = end < 0 ? "" : text[(end + 1)..];
        }
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        var headerText = split < 0 ? text : text[..split];
        var body = split < 0 ? "" : text[(split + 2)..];
        var headers = ParseHeaders(headerText);
        var contentType = headers.GetValueOrDefault("content-type") ?? "text/plain";
        var sender = CleanHeader(headers.GetValueOrDefault("from") ?? envelopeSender, 320);
        var recipients = CleanHeader(string.Join("; ",
            new[] { headers.GetValueOrDefault("to"), headers.GetValueOrDefault("cc") }.Where(item => !string.IsNullOrWhiteSpace(item))), 1000);
        var subject = CleanHeader(headers.GetValueOrDefault("subject") ?? "", 500);
        var attachmentNames = new List<string>();
        var extracted = new StringBuilder();
        ExtractPart(headers, contentType, body, extracted, attachmentNames, nested: false);
        var cleanBody = CleanBody(extracted.ToString());
        var lower = pathHint.Replace('\\', '/').ToLowerInvariant();
        var direction = lower.Contains("/drafts/") || lower.EndsWith("/drafts") || lower.Contains("/unsent messages") ? "draft"
            : lower.Contains("/sent/") || lower.EndsWith("/sent") ? "outgoing" : "incoming";
        var protocol = lower.Contains("/imapmail/") ? "imap" : lower.Contains("/pop3mail/") ? "pop3" : "local-store";
        var names = string.Join("; ", attachmentNames.Distinct(StringComparer.Ordinal).Take(20));
        if (names.Length > 1000) names = names[..1000];
        return new ParsedMail(direction, protocol, sender, recipients, subject, cleanBody,
            Math.Min(attachmentNames.Count, 100), names);
    }

    private static void ExtractPart(Dictionary<string, string> headers, string contentType, string body,
        StringBuilder text, List<string> attachmentNames, bool nested)
    {
        var disposition = headers.GetValueOrDefault("content-disposition") ?? "";
        var name = HeaderParameter(headers.GetValueOrDefault("content-disposition") ?? "", "filename") ??
            HeaderParameter(contentType, "name");
        var isAttachment = disposition.Contains("attachment", StringComparison.OrdinalIgnoreCase) ||
            (nested && !string.IsNullOrWhiteSpace(name));
        if (isAttachment)
        {
            if (!string.IsNullOrWhiteSpace(name))
                attachmentNames.Add(CleanHeader(name, 200));
            return;
        }
        if (contentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            var boundary = HeaderParameter(contentType, "boundary");
            if (string.IsNullOrWhiteSpace(boundary))
                return;
            var marker = "--" + boundary;
            foreach (var chunk in body.Split(marker))
            {
                var part = chunk.TrimStart('\n');
                if (part.Length == 0 || part.StartsWith("--", StringComparison.Ordinal))
                    continue;
                var split = part.IndexOf("\n\n", StringComparison.Ordinal);
                var partHeaders = ParseHeaders(split < 0 ? part : part[..split]);
                var partBody = split < 0 ? "" : part[(split + 2)..];
                var partType = partHeaders.GetValueOrDefault("content-type") ?? "text/plain";
                ExtractPart(partHeaders, partType, partBody, text, attachmentNames, nested: true);
                if (text.Length > 0 && text[^1] != '\n')
                    text.Append('\n');
            }
            return;
        }
        if (!contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            return;
        var decoded = DecodeBody(body, headers.GetValueOrDefault("content-transfer-encoding") ?? "");
        if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            decoded = Regex.Replace(decoded, @"(?is)<(script|style)[^>]*>.*?</\1>", " ");
            decoded = Regex.Replace(decoded, @"<[^>]+>", " ");
            decoded = System.Net.WebUtility.HtmlDecode(decoded);
            decoded = Regex.Replace(decoded, @"\s+", " ");
        }
        text.AppendLine(decoded);
    }

    private static Dictionary<string, string> ParseHeaders(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? current = null;
        var value = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && current is not null)
            {
                value.Append(' ').Append(line.Trim());
                continue;
            }
            Flush();
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            current = line[..colon].Trim().ToLowerInvariant();
            value.Clear().Append(line[(colon + 1)..].Trim());
        }
        Flush();
        return result;

        void Flush()
        {
            if (current is not null && !result.ContainsKey(current))
                result[current] = DecodeWords(value.ToString());
            current = null;
            value.Clear();
        }
    }

    private static string DecodeWords(string value)
    {
        return Regex.Replace(value, @"=\?([A-Za-z0-9_-]+)\?([BbQq])\?([^?]*)\?=", match =>
        {
            try
            {
                var encoding = new UTF8Encoding(false, true);
                if (char.ToUpperInvariant(match.Groups[2].Value[0]) == 'B')
                    return encoding.GetString(Convert.FromBase64String(match.Groups[3].Value));
                var q = match.Groups[3].Value.Replace('_', ' ');
                var bytes = new List<byte>();
                for (var i = 0; i < q.Length; i++)
                {
                    if (q[i] == '=' && i + 2 < q.Length && byte.TryParse(q.AsSpan(i + 1, 2),
                            NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                    {
                        bytes.Add(parsed);
                        i += 2;
                    }
                    else
                        bytes.Add((byte)q[i]);
                }
                return encoding.GetString(bytes.ToArray());
            }
            catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
            {
                return match.Value;
            }
        });
    }

    private static string DecodeBody(string body, string encoding)
    {
        encoding = encoding.Trim().ToLowerInvariant();
        try
        {
            if (encoding == "base64")
                return new UTF8Encoding(false, true).GetString(Convert.FromBase64String(Regex.Replace(body, @"\s+", "")));
            if (encoding == "quoted-printable")
            {
                var cleaned = Regex.Replace(body, @"=\n", "");
                var bytes = new List<byte>();
                for (var i = 0; i < cleaned.Length; i++)
                {
                    if (cleaned[i] == '=' && i + 2 < cleaned.Length && byte.TryParse(cleaned.AsSpan(i + 1, 2),
                            NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                    {
                        bytes.Add(parsed);
                        i += 2;
                    }
                    else
                        bytes.AddRange(Encoding.UTF8.GetBytes(cleaned[i].ToString()));
                }
                return new UTF8Encoding(false, true).GetString(bytes.ToArray());
            }
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
        {
            // Fall back to stored text when a broken transfer encoding is encountered.
        }
        return body;
    }

    private static string? HeaderParameter(string value, string name)
    {
        var match = Regex.Match(value, $@"(?i)(?:^|;)\s*{Regex.Escape(name)}\*?\s*=\s*(?:""([^""]*)""|([^;\s]+))");
        if (!match.Success)
            return null;
        var raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return Regex.Replace(raw, @"^\s*(?:UTF-8|utf-8)''", "");
    }

    private static string EnvelopeAddress(string envelope)
    {
        var match = Regex.Match(envelope, @"<([^>]+)>|\b([A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,})\b");
        if (!match.Success)
            return "";
        return CleanHeader(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, 320);
    }

    private static string CleanHeader(string value, int maximum)
    {
        var clean = new string(value.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (clean.Length > maximum) clean = clean[..maximum];
        return clean;
    }

    internal static string CleanBody(string value)
    {
        var clean = new string(value.Where(ch => !char.IsControl(ch) || ch is '\n' or '\r' or '\t').ToArray());
        clean = Regex.Replace(clean, @"[ \t]+\n", "\n").Trim();
        if (clean.Length > 4000) clean = clean[..4000];
        return clean;
    }
}
