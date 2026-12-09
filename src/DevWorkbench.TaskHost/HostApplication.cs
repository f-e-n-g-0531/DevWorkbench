using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

public static class HostApplication
{
    public static async Task<int> RunAsync(string[] args, IEnumerable<IWorkTaskHandler> taskHandlers)
    {
        if (args.Length != 0 && (args.Length != 2 || args[0] != "--data-root"))
        {
            Console.Error.WriteLine("Usage: DevWorkbench.TaskHost [--data-root <absolute path>]");
            return 1;
        }

        try
        {
            var profile = new HostProfile(args.Length == 2 ? args[1] : null);
            using var instanceLock = TryLock(profile);
            if (instanceLock is null)
            {
                Console.Error.WriteLine("A task host already owns this data directory.");
                return 2;
            }

            var handlers = taskHandlers.ToDictionary(handler => handler.Kind, StringComparer.Ordinal);
            var state = new StateStore(profile.DataRoot);
            var files = new FileStore(state, profile.DataRoot);
            state.RecoverTasks();
            var workspaces = new WorkspaceService(state);
            var queue = new TaskQueue(state, workspaces, files, handlers);
            using var stop = new CancellationTokenSource();
            var info = new HostInfo(Wire.Version, Guid.NewGuid(), handlers.Keys.Order(StringComparer.Ordinal).ToArray());
            var server = new HostServer(profile, state, workspaces, files, queue, info, stop);

            var workers = Enumerable.Range(0, 16).Select(_ => server.ServeAsync()).Append(queue.RunAsync(stop.Token)).ToArray();
            await Task.WhenAny(workers).ConfigureAwait(false);
            stop.Cancel();
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static FileStream? TryLock(HostProfile profile)
    {
        try
        {
            return new FileStream(Path.Combine(profile.DataRoot, ".host.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return null;
        }
    }
}
