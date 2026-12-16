using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed record ClientConfiguration(Uri Origin, bool ManagedUi, bool Hidden, string? EnrollmentKey = null)
{
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    public static ClientConfiguration Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 64 * 1024)
            throw new InvalidDataException("Client configuration is too large");

        using var reader = new StreamReader(stream);
        using var document = JsonDocument.Parse(reader.ReadToEnd());
        var root = document.RootElement;
        var managed = root.TryGetProperty("managedUi", out var value) && value.GetBoolean();
        var hidden = root.TryGetProperty("hidden", out var hiddenValue) && hiddenValue.GetBoolean();
        if (managed || hidden)
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Invalid managed configuration path");

            var sections = AccessControlSections.Owner | AccessControlSections.Access;
            RequireProtected(directory.GetAccessControl(sections), isDirectory: true);
            RequireProtected(stream.GetAccessControl(), isDirectory: false);
        }

        var configured = root.GetProperty("serverUrl").GetString();
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0 ||
            address.Query.Length != 0 || address.Fragment.Length != 0 || address.AbsolutePath != "/")
            throw new InvalidDataException("serverUrl must be an HTTPS origin");
        string? enrollmentKey = null;
        if (root.TryGetProperty("enrollmentKey", out var keyValue))
        {
            var key = keyValue.ValueKind == JsonValueKind.String ? keyValue.GetString() : null;
            if (key is not { Length: 64 } || !key.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new InvalidDataException("enrollmentKey must be 64 lowercase hexadecimal characters");
            enrollmentKey = key;
        }
        return new ClientConfiguration(address, managed, hidden, enrollmentKey);
    }

    private static void RequireProtected(FileSystemSecurity security, bool isDirectory)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.Owner is null || !Trusted(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
            throw new InvalidDataException("Invalid managed configuration permissions");

        const int genericWrite = 0x40000000;
        const int genericAll = 0x10000000;
        var writes = (int)(FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | genericWrite | genericAll;
        if (isDirectory)
            writes |= (int)FileSystemRights.DeleteSubdirectoriesAndFiles;

        foreach (var ace in acl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0)
                continue;
            if (ace is not QualifiedAce entry ||
                (entry.AceQualifier == AceQualifier.AccessAllowed && (entry.AccessMask & writes) != 0 && !Trusted(entry.SecurityIdentifier)))
                throw new InvalidDataException("Managed configuration has an untrusted writer");
        }
    }

    private static bool Trusted(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.Equals(TrustedInstaller);
}
