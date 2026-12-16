using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DLPsimple.Client;

// Shared by every Windows profile on one computer; profile state (queue, policy) remains per user.
[SupportedOSPlatform("windows")]
internal static class MachineRegistration
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DLPsimple.Client.MachineRegistration.v1");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string DirectoryPath =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DLPsimple", "shared");

    internal static string Path => System.IO.Path.Combine(DirectoryPath, "registration");

    internal static RegisteredClient? Read()
    {
        try
        {
            var file = new FileInfo(Path);
            if (!file.Exists || file.LinkTarget is not null || file.Length is <= 0 or > 16384)
                return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(file.FullName), Entropy, DataProtectionScope.LocalMachine);
            var value = JsonSerializer.Deserialize<RegisteredClient>(plain, Json);
            return Valid(value) ? value : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          CryptographicException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool TryWrite(RegisteredClient value)
    {
        if (!Valid(value)) return false;
        string? temporary = null;
        try
        {
            var directory = new DirectoryInfo(DirectoryPath);
            if ((directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0) ||
                File.Exists(Path) && new FileInfo(Path).LinkTarget is not null)
                return false;
            if (!directory.Exists) directory.Create();
            var contents = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value, Json), Entropy,
                DataProtectionScope.LocalMachine);
            temporary = Path + ".tmp-" + Guid.NewGuid().ToString("N");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          CryptographicException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); }
                catch (IOException) { }
        }
    }

    private static bool Valid(RegisteredClient? value) =>
        value is { Credentials: not null, Origin: not null } &&
        value.Credentials.DeviceId != Guid.Empty &&
        value.Credentials.DeviceToken is { Length: 64 } token && token.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        value.Origin.Scheme == Uri.UriSchemeHttps && value.Origin.UserInfo.Length == 0 &&
        value.Origin.AbsolutePath == "/" && value.Origin.Query.Length == 0 && value.Origin.Fragment.Length == 0;
}
