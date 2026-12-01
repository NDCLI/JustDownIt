using System.Security.Cryptography;
using System.Text;

namespace JustDownIt.Core.Security;

/// <summary>
/// Encrypts sensitive configuration and download credentials at rest using Windows DPAPI
/// (<see cref="DataProtectionScope.CurrentUser"/>) with seamless backward compatibility for legacy plaintext values.
/// </summary>
public static class SecretProtector
{
    private const string DpapiV1Prefix = "dpapi:v1:";
    private static readonly byte[] Entropy = "JustDownIt.DPAPI.v1"u8.ToArray();

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.StartsWith(DpapiV1Prefix, StringComparison.Ordinal);

    public static string? Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext) || IsProtected(plaintext))
        {
            return plaintext;
        }

        if (!OperatingSystem.IsWindows())
        {
            return plaintext;
        }

        var rawBytes = Encoding.UTF8.GetBytes(plaintext);
        var protectedBytes = ProtectedData.Protect(rawBytes, Entropy, DataProtectionScope.CurrentUser);
        return DpapiV1Prefix + Convert.ToBase64String(protectedBytes);
    }

    public static string? Unprotect(string? storedValue)
    {
        if (string.IsNullOrEmpty(storedValue) || !IsProtected(storedValue))
        {
            return storedValue;
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var payload = storedValue[DpapiV1Prefix.Length..];
            var protectedBytes = Convert.FromBase64String(payload);
            var rawBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(rawBytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Portable data moved to another Windows user profile cannot be decrypted by CurrentUser DPAPI.
            return null;
        }
    }
}
