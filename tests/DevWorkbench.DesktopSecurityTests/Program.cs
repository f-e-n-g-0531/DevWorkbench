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

    var path = Path.Combine(profile.DataRoot, "desktop-ai-review.dat");
    Require(session.ReadAiReviewSettings() == new AiReviewSettings(),
        "A missing settings file did not return an empty configuration.");
    Require(!File.Exists(path), "Reading missing AI settings created a file.");

    session.RememberAiReviewSettings(settings);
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

    var malformedBase64 = Encoding.UTF8.GetBytes("not-base64");
    RequireDamaged(session, path, malformedBase64, apiKey, "Malformed base64");

    var invalidCiphertext = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(128)));
    try
    {
        RequireDamaged(session, path, invalidCiphertext, apiKey, "Invalid ciphertext");
    }
    finally
    {
        CryptographicOperations.ZeroMemory(invalidCiphertext);
    }

    var invalidJson = Encoding.UTF8.GetBytes(
        $"{{\"Endpoint\":\"https://api.example.invalid/v1/chat/completions\",\"Model\":\"test-model\",\"ApiKey\":\"{apiKey}\"");
    byte[]? protectedInvalidJson = null;
    try
    {
        protectedInvalidJson = ProtectedData.Protect(invalidJson, null, DataProtectionScope.CurrentUser);
        RequireDamaged(session, path, protectedInvalidJson, apiKey, "Invalid JSON");
    }
    finally
    {
        if (protectedInvalidJson is not null)
            CryptographicOperations.ZeroMemory(protectedInvalidJson);
        CryptographicOperations.ZeroMemory(invalidJson);
    }
    Console.WriteLine("PASS: damaged settings fail explicitly without exposing or overwriting the saved bytes");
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

static void RequireDamaged(DesktopSession session, string path, byte[] contents, string apiKey, string description)
{
    File.WriteAllBytes(path, contents);
    var original = File.ReadAllBytes(path);
    try
    {
        session.ReadAiReviewSettings();
        throw new InvalidOperationException($"{description} did not throw InvalidDataException.");
    }
    catch (InvalidDataException error)
    {
        Require(error.Message.Contains("配置损坏或无法解密", StringComparison.Ordinal)
            && error.Message.Contains("重新配置", StringComparison.Ordinal),
            $"{description} did not report an actionable damaged-configuration error.");
        Require(!error.ToString().Contains(apiKey, StringComparison.Ordinal),
            $"{description} exposed the API key in an exception.");
    }
    Require(original.AsSpan().SequenceEqual(File.ReadAllBytes(path)),
        $"{description} changed the saved configuration bytes.");
}
static bool Contains(byte[] haystack, byte[] needle) =>
    haystack.AsSpan().IndexOf(needle) >= 0;

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
