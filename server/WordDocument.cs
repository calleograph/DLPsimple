using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

internal static partial class WordDocument
{
    internal const string Media = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const int MaxXml = 4 * 1024 * 1024;
    private const int MaxText = 128 * 1024;
    private const string DocumentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XName[] Unsupported = [Word + "altChunk", Word + "object", Word + "drawing", Word + "pict"];

    [GeneratedRegex(@"\A(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:core|app|custom)\.xml|word/(?:document|header[0-9]+|footer[0-9]+|footnotes|endnotes|comments|styles|stylesWithEffects|settings|webSettings|fontTable|numbering|theme/theme[0-9]+)\.xml|word/_rels/(?:document|header[0-9]+|footer[0-9]+|footnotes|endnotes|comments)\.xml\.rels)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Parts();

    internal static string? Extract(byte[] bytes, CancellationToken token)
    {
        try
        {
            using var package = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            if (package.Entries.Count is < 3 or > 96)
                return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var text = new StringBuilder();
            long expanded = 0;
            bool manifest = false, mainRelationship = false, mainText = false;
            foreach (var part in package.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!Parts().IsMatch(part.FullName) || !names.Add(part.FullName) || part.Length <= 0 ||
                    part.Length > MaxXml - expanded)
                    return null;
                expanded += part.Length;
                using var input = part.Open();
                var payload = new byte[checked((int)part.Length)];
                input.ReadExactly(payload);
                if (input.ReadByte() != -1)
                    return null;
                using var reader = XmlReader.Create(new MemoryStream(payload, writable: false), new XmlReaderSettings
                {
                    CloseInput = true,
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxXml
                });
                var xml = XDocument.Load(reader).Root!;
                if (part.FullName.EndsWith(".rels", StringComparison.Ordinal))
                {
                    if (xml.Name != Relationships + "Relationships" || xml.Elements().Any(link =>
                        link.Name != Relationships + "Relationship" || (string?)link.Attribute("TargetMode") is not (null or "Internal") ||
                        (string?)link.Attribute("Target") is not { } target || target.Contains(':') || target.Contains('\\') || target.StartsWith("//")))
                        return null;
                    if (part.FullName == "_rels/.rels")
                    {
                        var main = xml.Elements().Where(link => (string?)link.Attribute("Type") ==
                            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument").ToArray();
                        mainRelationship = main.Length == 1 && (string?)main[0].Attribute("Target") is "word/document.xml" or "/word/document.xml";
                    }
                }
                else if (part.FullName == "[Content_Types].xml")
                {
                    var main = xml.Elements(Types + "Override").Where(item =>
                        (string?)item.Attribute("PartName") == "/word/document.xml").ToArray();
                    manifest = xml.Name == Types + "Types" && main.Length == 1 && (string?)main[0].Attribute("ContentType") == DocumentType;
                }
                else if (part.FullName.StartsWith("docProps/", StringComparison.Ordinal))
                {
                    foreach (var property in xml.Descendants().Where(element => !element.HasElements))
                        text.AppendLine(property.Value);
                }
                else
                {
                    if (xml.DescendantsAndSelf().Any(element => Unsupported.Contains(element.Name)))
                        return null;
                    var start = text.Length;
                    foreach (var paragraph in xml.Descendants(Word + "p"))
                    {
                        foreach (var element in paragraph.Descendants())
                        {
                            if (element.Name == Word + "t" || element.Name == Word + "delText" || element.Name == Word + "instrText")
                                text.Append(element.Value);
                            else if (element.Name == Word + "tab" || element.Name == Word + "br" || element.Name == Word + "cr")
                                text.Append(' ');
                            if (text.Length > MaxText)
                                return null;
                        }
                        text.AppendLine();
                    }
                    if (part.FullName == "word/document.xml")
                        mainText = xml.Name == Word + "document" && xml.Element(Word + "body") is not null &&
                            !string.IsNullOrWhiteSpace(text.ToString(start, text.Length - start));
                }
                if (text.Length > MaxText)
                    return null;
            }
            return manifest && mainRelationship && mainText ? text.ToString() : null;
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException or XmlException or NotSupportedException)
        {
            return null;
        }
    }
}
