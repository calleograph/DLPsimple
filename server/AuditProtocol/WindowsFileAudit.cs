namespace DLPsimple.AuditProtocol;

internal sealed record WindowsFileScope(string Id, string Root)
{
    public static bool TryParse(string? value, out WindowsFileScope scope)
    {
        scope = null!;
        if (value?.Split('|', 2) is not [var id, var root] ||
            id.Length is < 1 or > 48 || !IsLowerAsciiOrDigit(id[0]) ||
            !id.All(c => IsLowerAsciiOrDigit(c) || c is '.' or '_' or '-'))
            return false;
        if (!IsDrivePath(root) || root.Length > 240)
            return false;
        scope = new WindowsFileScope(id, char.ToUpperInvariant(root[0]) + root[1..]);
        return true;
    }

    public static bool IsRelativePath(string? path) =>
        path is { Length: > 0 and <= 240 } && HasSafeSegments(path);

    public static (string ScopeId, string RelativePath)? Project(string? objectName, IEnumerable<WindowsFileScope> scopes)
    {
        if (objectName is null || !IsDrivePath(objectName))
            return null;
        var scope = scopes.Where(scope => objectName.Length > scope.Root.Length &&
            objectName[scope.Root.Length] == '\\' && objectName.StartsWith(scope.Root, StringComparison.OrdinalIgnoreCase))
            .MaxBy(scope => scope.Root.Length);
        if (scope is null)
            return null;
        var path = objectName[(scope.Root.Length + 1)..];
        return IsRelativePath(path) ? (scope.Id, path) : null;
    }

    public static string Action(int eventId, uint dataMask) => (eventId, dataMask) switch
    {
        (4656, >= 1 and <= 7) => "file-access-denied",
        (4663, 1) => "file-read",
        (4663, 2 or 4 or 6) => "file-written",
        (4663, 3 or 5 or 7) => "file-read-written",
        _ => ""
    };

    private static bool IsLowerAsciiOrDigit(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);

    private static bool IsDrivePath(string path) => path.Length >= 4 &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' && HasSafeSegments(path[3..]);

    private static bool HasSafeSegments(string path) =>
        !path.Any(c => char.IsControl(c) || c is '/' or ':' or '<' or '>' or '"' or '?' or '*' or '|') &&
        path.Split('\\').All(segment => segment.Length is > 0 and <= 255 && !segment.EndsWith('.') &&
            segment.AsSpan().Trim().Length == segment.Length);
}
