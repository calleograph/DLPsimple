using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

internal static class OfficePackage
{
    private const int MaxXml = 4 * 1024 * 1024;
    internal const int MaxText = 128 * 1024;
    internal const string OfficeRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    internal static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";

    internal static Dictionary<string, XElement>? Read(byte[] bytes, Func<string, bool> allowed, CancellationToken token)
    {
        try
        {
            using var package = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            if (package.Entries.Count is < 3 or > 96)
                return null;
            var parts = new Dictionary<string, XElement>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long expanded = 0;
            foreach (var part in package.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!allowed(part.FullName) || !names.Add(part.FullName) || part.Length <= 0 || part.Length > MaxXml - expanded)
                    return null;
                expanded += part.Length;
                using var input = part.Open();
                var payload = new byte[checked((int)part.Length)];
                input.ReadExactly(payload);
                if (input.ReadByte() != -1)
                    return null;
                using var reader = XmlReader.Create(new MemoryStream(payload, writable: false), new XmlReaderSettings
                {
                    CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxXml
                });
                var xml = XDocument.Load(reader).Root!;
                if (part.FullName.EndsWith(".rels", StringComparison.Ordinal) &&
                    (xml.Name != Relationships + "Relationships" || xml.Elements().Any(link =>
                        link.Name != Relationships + "Relationship" || (string?)link.Attribute("TargetMode") is not (null or "Internal") ||
                        (string?)link.Attribute("Target") is not { } target || target.Contains(':') || target.Contains('\\') || target.StartsWith("//"))))
                    return null;
                parts.Add(part.FullName, xml);
            }
            return parts;
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException or XmlException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool HasMainPart(Dictionary<string, XElement> parts, string path, string contentType)
    {
        if (!HasContentType(parts, path, contentType) || !parts.TryGetValue("_rels/.rels", out var relationships))
            return false;
        var main = relationships.Elements().Where(link => (string?)link.Attribute("Type") == OfficeRelationship + "officeDocument").ToArray();
        return main.Length == 1 &&
            ((string?)main[0].Attribute("Target") == path || (string?)main[0].Attribute("Target") == "/" + path);
    }

    internal static bool HasContentType(Dictionary<string, XElement> parts, string path, string contentType)
    {
        if (!parts.ContainsKey(path) || !parts.TryGetValue("[Content_Types].xml", out var types) || types.Name != Types + "Types")
            return false;
        var overrides = types.Elements(Types + "Override").Where(item => (string?)item.Attribute("PartName") == "/" + path).ToArray();
        return overrides.Length == 1 && (string?)overrides[0].Attribute("ContentType") == contentType;
    }
}
