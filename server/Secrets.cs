using System.Security.Cryptography;
using System.Text;

internal sealed class Secrets
{
    private readonly byte[] key;

    internal Secrets(string encoded)
    {
        key = Convert.FromBase64String(encoded);
        if (key.Length != 32)
            throw new InvalidOperationException("DLP_KEY_FILE must contain a base64 encoded 32-byte key.");
    }

    internal byte[] Protect(byte[] plaintext, string purpose)
    {
        var result = new byte[29 + plaintext.Length];
        result[0] = 1;
        var nonce = result.AsSpan(1, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, result.AsSpan(29), result.AsSpan(13, 16), Encoding.UTF8.GetBytes(purpose));
        return result;
    }

    internal byte[] Unprotect(byte[] sealedData, string purpose)
    {
        if (sealedData.Length < 29 || sealedData[0] != 1)
            throw new CryptographicException("Unsupported protected record.");
        var plain = new byte[sealedData.Length - 29];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(sealedData.AsSpan(1, 12), sealedData.AsSpan(29), sealedData.AsSpan(13, 16), plain,
            Encoding.UTF8.GetBytes(purpose));
        return plain;
    }

    internal static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    internal static bool EqualsToken(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Digest(left), Digest(right));
}
