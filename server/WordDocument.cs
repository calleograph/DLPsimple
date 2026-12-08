using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static partial class WordDocument
{
    internal const string Media = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string DocumentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XName[] Unsupported = [Word + "altChunk", Word + "object", Word + "drawing", Word + "pict"];

    [GeneratedRegex(@"\A(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:core|app|custom)\.xml|word/(?:document|header[0-9]+|footer[0-9]+|footnotes|endnotes|comments|styles|stylesWithEffects|settings|webSettings|fontTable|numbering|theme/theme[0-9]+)\.xml|word/_rels/(?:document|header[0-9]+|footer[0-9]+|footnotes|endnotes|comments)\.xml\.rels)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Parts();

    internal static string? Extract(byte[] bytes, CancellationToken token)
    {
        var parts = OfficePackage.Read(bytes, Parts().IsMatch, token);
        if (parts is null || !OfficePackage.HasMainPart(parts, "word/document.xml", DocumentType))
            return null;
        var text = new StringBuilder();
        var mainText = false;
        foreach (var (name, xml) in parts)
        {
            token.ThrowIfCancellationRequested();
            if (name.EndsWith(".rels", StringComparison.Ordinal) || name == "[Content_Types].xml")
                continue;
            if (name.StartsWith("docProps/", StringComparison.Ordinal))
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
                        if (text.Length > OfficePackage.MaxText)
                            return null;
                    }
                    text.AppendLine();
                }
                if (name == "word/document.xml")
                    mainText = xml.Name == Word + "document" && xml.Element(Word + "body") is not null &&
                        !string.IsNullOrWhiteSpace(text.ToString(start, text.Length - start));
            }
            if (text.Length > OfficePackage.MaxText)
                return null;
        }
        return mainText ? text.ToString() : null;
    }
}
