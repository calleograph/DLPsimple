using System.Text.RegularExpressions;

namespace DLPsimple.AuditProtocol;

internal static partial class PowerShellAudit
{
    internal const string Action = "administrative-cmdlet-observed";
    internal static bool IsAdministrativeCmdlet(string? name) => name is
        "Set-LocalGroup" or "Add-LocalGroupMember" or "Remove-LocalGroupMember" or
        "Set-LocalUser" or "Enable-LocalUser" or "Disable-LocalUser";

    [GeneratedRegex(@"^[ \t]*Runspace ID = (?<runspace>[^\r\n]+)\r?\n[ \t]*Pipeline ID = [0-9]+\r?\n[ \t]*Command Name = (?<name>[A-Za-z-]+)\r?\n[ \t]*Command Type = Cmdlet\r?$", RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.NonBacktracking)]
    private static partial Regex CommandContext();

    internal static bool TryProject(string? details, out string name, out Guid runspace)
    {
        name = "";
        runspace = Guid.Empty;
        if (details is not { Length: > 0 and <= 16_384 })
            return false;
        var matches = CommandContext().Matches(details);
        if (matches.Count != 1 || !Guid.TryParseExact(matches[0].Groups["runspace"].Value, "D", out runspace) ||
            runspace == Guid.Empty || !IsAdministrativeCmdlet(matches[0].Groups["name"].Value))
            return false;
        name = matches[0].Groups["name"].Value;
        return true;
    }
}
