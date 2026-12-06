using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class EnrollmentFile(string directory, string account)
{
    private readonly FileInfo incoming = new(Path.Combine(directory, "enroll.token"));
    private readonly FileInfo claimed = new(Path.Combine(directory, "enroll.pending"));

    public string? Claim()
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid enrollment token directory");

        if (!Exists(claimed))
        {
            if (!Exists(incoming))
                return null;

            RequirePrivate(incoming);
            File.Move(incoming.FullName, claimed.FullName);
        }

        RequirePrivate(claimed);
        using var stream = claimed.OpenRead();
        if (stream.Length is < 64 or > 128)
            throw new InvalidDataException("Invalid enrollment token size");

        using var reader = new StreamReader(stream);
        var token = reader.ReadToEnd().Trim();
        if (!IsValid(token))
            throw new InvalidDataException("Invalid enrollment token format");
        return token;
    }

    public void Complete()
    {
        if (!Exists(claimed))
            return;

        RequirePrivate(claimed);
        File.Delete(claimed.FullName);
    }

    public static bool IsValid(string token) =>
        token.Length == 64 && token.All(character => character is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static bool Exists(FileInfo file)
    {
        try
        {
            _ = File.GetAttributes(file.FullName);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private void RequirePrivate(FileInfo file)
    {
        const FileAttributes unsupported = FileAttributes.Directory | FileAttributes.ReparsePoint;
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(file.FullName) & unsupported) != 0)
            throw new InvalidDataException("Invalid enrollment token file");

        var security = file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var owner = (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
        if (descriptor.DiscretionaryAcl is null || owner is null || !Trusted(owner))
            throw new InvalidDataException("Invalid enrollment token owner");

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true,
                     typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && !Trusted((SecurityIdentifier)rule.IdentityReference))
                throw new InvalidDataException("Enrollment token file is shared with another account");
        }
    }

    private bool Trusted(SecurityIdentifier sid) =>
        sid.Value == account || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
}
