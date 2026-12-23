using System.IO;

var root = Path.Combine(Path.GetTempPath(), $"DevWorkbench-stash-tests-{Guid.NewGuid():N}");
try
{
    AiDialogChecks.Verify(Path.Combine(root, "ai"));
    ChangeTreeChecks.Verify();
    WindowLayoutChecks.Verify(Path.Combine(root, "layout"));
    FolderDisplayNameChecks.Verify(root);
    FileComparisonChecks.Verify();
    await ReportChecks.TestAsync(Path.Combine(root, "report"));
    await ReviewRegressionChecks.TestAsync(Path.Combine(root, "review"));
    if (args.Contains("--svn")) await SvnChecks.TestAsync(Path.Combine(root, "svn"));
    await RevisionChecks.TestAsync(Path.Combine(root, "history"));
    await BranchDeletionChecks.TestAsync(Path.Combine(root, "branches"));
    await CheckoutStashChecks.TestAsync(Path.Combine(root, "checkout"));
    await OperationFeedbackChecks.TestAsync(Path.Combine(root, "feedback"));
    await DiscardChangesChecks.TestAsync(Path.Combine(root, "discard"));
    await StashActions.TestAsync(Path.Combine(root, "stash"));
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
