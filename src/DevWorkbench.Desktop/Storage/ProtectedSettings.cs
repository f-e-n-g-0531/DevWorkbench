using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace DevWorkbench.Desktop;

internal static class ProtectedSettings
{
    internal static T? Read<T>(string path, string errorMessage) where T : class
    {
        byte[]? encrypted = null;
        byte[]? plaintext = null;
        try
        {
            encrypted = Convert.FromBase64String(File.ReadAllText(path));
            plaintext = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<T>(plaintext) ?? throw new InvalidDataException(errorMessage);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is FormatException or CryptographicException or JsonException)
        {
            throw new InvalidDataException(errorMessage, error);
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    internal static void Write<T>(string path, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[]? encrypted = null;
        try
        {
            encrypted = ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
            PreferenceFile.Write(path, Convert.ToBase64String(encrypted));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }
}
