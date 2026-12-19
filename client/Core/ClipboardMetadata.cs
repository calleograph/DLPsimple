namespace DLPsimple.Client;

public static class ClipboardMetadata
{
    public static string[] FileNames(IEnumerable<string?> paths, int maxNames = 20)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            var trimmed = path.Trim();
            var slash = trimmed.LastIndexOfAny(['\\', '/']);
            var name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
            name = new string(name.Where(ch => !char.IsControl(ch) && ch is not ('\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')).ToArray()).Trim();
            if (name.Length is 0 or > 160 || name is "." or ".." || !seen.Add(name))
                continue;
            result.Add(name);
            if (result.Count >= Math.Clamp(maxNames, 1, 20))
                break;
        }
        return result.ToArray();
    }
}
