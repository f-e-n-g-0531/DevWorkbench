using System.Text;
using DevWorkbench.TaskHost;

if (args.Length != 2 || args[0] != "--data-root")
{
    Console.Error.WriteLine("The acceptance host requires an explicit isolated --data-root.");
    return 1;
}
return await HostApplication.RunAsync(args, [new ControlledTask()]);

sealed class ControlledTask : IWorkTaskHandler
{
    public string Kind => "test.controlled";

    public async Task RunAsync(WorkTaskContext context, CancellationToken cancellationToken)
    {
        context.ReportProgress(37, "Working");
        if (context.Task.InputJson == "\"wait\"")
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        if (context.Task.InputJson == "\"fail\"")
            throw new InvalidOperationException("Controlled failure");

        if (context.Task.InputJson == "\"pages\"")
        {
            for (var i = 0; i < 15; i++)
            {
                using var item = new MemoryStream([(byte)i]);
                await context.PublishEvidenceAsync("log", $"page-{i}", item, cancellationToken);
            }
            return;
        }
        if (context.Snapshot is { } snapshot)
        {
            await context.PublishEvidenceAsync("diff-copy", "input.diff", snapshot.Body, cancellationToken);
        }
        else
        {
            using var log = new MemoryStream(Encoding.UTF8.GetBytes("Completed by the acceptance host."));
            await context.PublishEvidenceAsync("log", "task.log", log, cancellationToken);
        }
    }
}
