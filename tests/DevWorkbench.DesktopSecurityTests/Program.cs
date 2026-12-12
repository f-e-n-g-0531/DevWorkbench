using System.IO;
using System.Security.Cryptography;
using System.Text;
using DevWorkbench.Client;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

var root = Path.Combine(Path.GetTempPath(), $"DevWorkbench-ai-security-{Guid.NewGuid():N}");
try
{
    var profile = new HostProfile(root);
    var session = new DesktopSession(profile);
    var apiKey = $"test-only-{Guid.NewGuid():N}";
    var settings = new AiReviewSettings(
        "https://api.example.invalid/v1/chat/completions", "test-model", apiKey);

    session.RememberAiReviewSettings(settings);
    var path = Path.Combine(profile.DataRoot, "desktop-ai-review.dat");
    Require(File.Exists(path), "AI settings were not persisted.");

    var encoded = File.ReadAllText(path);
    var ciphertext = Convert.FromBase64String(encoded);
    Require(!Contains(ciphertext, Encoding.UTF8.GetBytes(apiKey)),
        "The encrypted settings contain the API key in plaintext.");
    Require(!Contains(File.ReadAllBytes(path), Encoding.UTF8.GetBytes(apiKey)),
        "The settings file contains the API key in plaintext.");
    Require(Directory.EnumerateFiles(profile.DataRoot, "*", SearchOption.AllDirectories)
            .All(file => !Contains(File.ReadAllBytes(file), Encoding.UTF8.GetBytes(apiKey))),
        "An AI settings file contains the API key in plaintext.");

    var loaded = session.ReadAiReviewSettings();
    Require(loaded == settings, "DPAPI round-trip did not preserve the AI settings.");
    Console.WriteLine("PASS: CurrentUser DPAPI round-trip keeps the API key out of persisted files");

    var blockedPath = path + ".blocked";
    Directory.CreateDirectory(blockedPath);
    var blockedSettings = settings with { ApiKey = apiKey };
    try
    {
        File.Move(path, Path.Combine(blockedPath, "existing.dat"));
        Directory.Move(blockedPath, path);
        try
        {
            session.RememberAiReviewSettings(blockedSettings);
            throw new InvalidOperationException("Expected the blocked settings path to fail.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Require(!error.ToString().Contains(apiKey, StringComparison.Ordinal),
                "A persistence exception exposed the API key.");
        }
    }
    finally
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
    Console.WriteLine("PASS: persistence failures do not expose the API key");

    File.WriteAllText(path, "not-base64");
    Require(session.ReadAiReviewSettings() == new AiReviewSettings(),
        "Malformed base64 did not fall back to an empty configuration.");

    File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(128)));
    Require(session.ReadAiReviewSettings() == new AiReviewSettings(),
        "Damaged DPAPI ciphertext did not fall back to an empty configuration.");

    var invalidJson = Encoding.UTF8.GetBytes("{\"Endpoint\":");
    try
    {
        File.WriteAllText(path, Convert.ToBase64String(
            ProtectedData.Protect(invalidJson, null, DataProtectionScope.CurrentUser)));
    }
    finally
    {
        CryptographicOperations.ZeroMemory(invalidJson);
    }
    Require(session.ReadAiReviewSettings() == new AiReviewSettings(),
        "Invalid decrypted settings did not fall back to an empty configuration.");
    Console.WriteLine("PASS: damaged ciphertext safely falls back without returning sensitive data");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL: desktop AI security test ({error.GetType().Name}).");
    return 1;
}
finally
{
    if (Directory.Exists(root))
        Directory.Delete(root, recursive: true);
}

static bool Contains(byte[] haystack, byte[] needle) =>
    haystack.AsSpan().IndexOf(needle) >= 0;

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
