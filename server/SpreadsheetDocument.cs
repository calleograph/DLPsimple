using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static partial class SpreadsheetDocument
{
    internal const string Media = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string Workbook = "xl/workbook.xml";
    private const string WorkbookLinks = "xl/_rels/workbook.xml.rels";
    private const string Shared = "xl/sharedStrings.xml";
    private const string PartType = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Office = OfficePackage.OfficeRelationship.TrimEnd('/');
    private static readonly XName[] SheetParts = [Sheet + "sheetPr", Sheet + "dimension", Sheet + "sheetViews",
        Sheet + "sheetFormatPr", Sheet + "cols", Sheet + "sheetData", Sheet + "mergeCells", Sheet + "printOptions",
        Sheet + "pageMargins", Sheet + "pageSetup", Sheet + "headerFooter"];
    private static readonly XName[] HeaderFields = [Sheet + "oddHeader", Sheet + "oddFooter", Sheet + "evenHeader",
        Sheet + "evenFooter", Sheet + "firstHeader", Sheet + "firstFooter"];

    [GeneratedRegex(@"\A(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:core|app|custom)\.xml|xl/(?:workbook|styles|sharedStrings|theme/theme[0-9]+|worksheets/sheet[0-9]+)\.xml|xl/_rels/workbook\.xml\.rels)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Parts();

    [GeneratedRegex(@"_x([0-9a-fA-F]{4})_", RegexOptions.CultureInvariant)]
    private static partial Regex Escapes();

    [GeneratedRegex("""\G(?:[^&]+|&&|&"[^"\r\n]*"|&K(?:[0-9A-Fa-f]{6}|[0-9]{2}[+-][0-9]{2})|&[0-9]{1,3}|&N(?:[+-][0-9]*)?|&[LCRZHFAPDTBIUSEXYO])""", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderTokens();

    internal static string? Extract(byte[] bytes, CancellationToken token)
    {
        var parts = OfficePackage.Read(bytes, Parts().IsMatch, token);
        if (parts is null || !OfficePackage.HasMainPart(parts, Workbook, PartType + "sheet.main+xml") ||
            !parts.TryGetValue(WorkbookLinks, out var links) || parts[Workbook].Name != Sheet + "workbook" ||
            parts[Workbook].Element(Sheet + "sheets") is not { } sheets ||
            parts[Workbook].Elements(Sheet + "sheets").Count() != 1 ||
            parts[Workbook].Descendants().Any(element => element.Name == Sheet + "definedName" || element.Name == Sheet + "externalReferences"))
            return null;

        var sheetLinks = new Dictionary<string, string>(StringComparer.Ordinal);
        var linkedParts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links.Elements())
        {
            var type = (string?)link.Attribute("Type");
            var target = (string)link.Attribute("Target")!;
            var path = target.StartsWith('/') ? target[1..] : "xl/" + target;
            if (!parts.ContainsKey(path) || !linkedParts.Add(path))
                return null;
            if (type == OfficePackage.OfficeRelationship + "worksheet")
            {
                if (!path.StartsWith("xl/worksheets/", StringComparison.Ordinal) ||
                    !OfficePackage.HasContentType(parts, path, PartType + "worksheet+xml") ||
                    (string?)link.Attribute("Id") is not { Length: > 0 } id || !sheetLinks.TryAdd(id, path))
                    return null;
            }
            else if (!((type, path) is (OfficePackage.OfficeRelationship + "sharedStrings", Shared) or
                       (OfficePackage.OfficeRelationship + "styles", "xl/styles.xml") ||
                       type == OfficePackage.OfficeRelationship + "theme" && path.StartsWith("xl/theme/", StringComparison.Ordinal)))
                return null;
        }

        var text = new StringBuilder();
        var sharedValues = new List<bool>();
        if (parts.TryGetValue(Shared, out var strings))
        {
            if (!linkedParts.Contains(Shared) || strings.Name != Sheet + "sst" ||
                !OfficePackage.HasContentType(parts, Shared, PartType + "sharedStrings+xml"))
                return null;
            foreach (var item in strings.Elements())
            {
                if (item.Name != Sheet + "si" || RichText(item) is not { } value || !Append(value))
                    return null;
                sharedValues.Add(!string.IsNullOrWhiteSpace(value));
            }
        }

        var worksheetCount = parts.Keys.Count(path => path.StartsWith("xl/worksheets/", StringComparison.Ordinal));
        if (sheetLinks.Count != worksheetCount || worksheetCount == 0)
            return null;
        var foundValue = false;
        foreach (var sheet in sheets.Elements())
        {
            token.ThrowIfCancellationRequested();
            var sheetName = Decode((string?)sheet.Attribute("name") ?? "");
            if (sheet.Name != Sheet + "sheet" || (string?)sheet.Attribute(Office + "id") is not { } id ||
                !sheetLinks.Remove(id, out var path) || !Append(sheetName))
                return null;
            var worksheet = parts[path];
            if (worksheet.Name != Sheet + "worksheet" || worksheet.Elements().Any(element => !SheetParts.Contains(element.Name)) ||
                worksheet.Element(Sheet + "sheetData") is not { } rows || worksheet.Elements(Sheet + "sheetData").Count() != 1)
                return null;

            foreach (var header in worksheet.Elements(Sheet + "headerFooter").Elements())
            {
                if (!HeaderFields.Contains(header.Name) || header.HasElements || HeaderText(header.Value, sheetName) is not { } value || !Append(value))
                    return null;
            }

            foreach (var row in rows.Elements())
            {
                if (row.Name != Sheet + "row")
                    return null;
                foreach (var cell in row.Elements())
                {
                    if (cell.Name != Sheet + "c" || cell.Elements().Skip(1).Any())
                        return null;
                    var value = cell.Elements().FirstOrDefault();
                    var type = (string?)cell.Attribute("t") ?? "n";
                    if (value is null)
                        continue;
                    if (type == "inlineStr")
                    {
                        if (value.Name != Sheet + "is" || RichText(value) is not { } inline || !Append(inline))
                            return null;
                        foundValue |= !string.IsNullOrWhiteSpace(inline);
                    }
                    else if (value.Name != Sheet + "v" || value.HasElements)
                        return null; // shortcut: formulas are denied, evaluate coverage before accepting formula workbooks.
                    else if (type == "s")
                    {
                        if (!int.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= sharedValues.Count)
                            return null;
                        foundValue |= sharedValues[index];
                    }
                    else if (type is not ("n" or "b" or "d" or "e" or "str") || !Append(Decode(value.Value)))
                        return null;
                    else
                        foundValue |= !string.IsNullOrWhiteSpace(value.Value);
                }
            }
        }
        foreach (var (name, xml) in parts)
            if (name.StartsWith("docProps/", StringComparison.Ordinal))
                foreach (var property in xml.Descendants().Where(element => !element.HasElements))
                    if (!Append(property.Value))
                        return null;
        return sheetLinks.Count == 0 && foundValue ? text.ToString() : null;

        bool Append(string value)
        {
            if (value.Length + Environment.NewLine.Length > OfficePackage.MaxText - text.Length)
                return false;
            text.AppendLine(value);
            return true;
        }
    }

    private static string? RichText(XElement item)
    {
        var text = new StringBuilder();
        foreach (var element in item.Elements())
        {
            var value = element.Name == Sheet + "r" && element.Elements().All(child => child.Name == Sheet + "rPr" || child.Name == Sheet + "t") &&
                element.Elements(Sheet + "t").Count() == 1 ? element.Element(Sheet + "t")! : element;
            if (value.Name != Sheet + "t" || value.HasElements || text.Length + value.Value.Length > OfficePackage.MaxText)
                return null;
            text.Append(Decode(value.Value));
        }
        return text.ToString();
    }

    private static string Decode(string value) => Escapes().Replace(value, match =>
        ((char)ushort.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    private static string? HeaderText(string value, string sheetName)
    {
        if (value.Length > OfficePackage.MaxText)
            return null;
        StringBuilder[] sections = [new(), new(), new()];
        var index = 1;
        var end = 0;
        var decoded = Decode(value);
        foreach (Match token in HeaderTokens().Matches(decoded))
        {
            switch (token.ValueSpan)
            {
                case "&L": index = 0; break;
                case "&C": index = 1; break;
                case "&R": index = 2; break;
                case "&&": sections[index].Append('&'); break;
                case "&A": sections[index].Append(sheetName); break;
                default:
                    if (token.ValueSpan[0] != '&')
                        sections[index].Append(token.ValueSpan);
                    break;
            }
            if (sections[index].Length > OfficePackage.MaxText)
                return null;
            end = token.Index + token.Length;
        }
        return end == decoded.Length ? string.Join('\n', sections.Select(section => section.ToString())) : null;
    }
}
