using System.IO;

var root = Path.Combine(Path.GetTempPath(), $"DevWorkbench-stash-tests-{Guid.NewGuid():N}");
try
{
    ChangeTreeChecks.Verify();
    FileComparisonChecks.Verify();
    await StashActions.TestAsync(root);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL: {error}");
    return 1;
}
finally
{
    if (Directory.Exists(root))
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }
}
