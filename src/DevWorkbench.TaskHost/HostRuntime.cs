using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

/// <summary>
/// Composition root for the task host. It owns the lifetime of the assembled services
/// and keeps process-level orchestration out of the request entry point.
/// </summary>
internal sealed class HostRuntime : IDisposable
{
    private readonly FileStream instanceLock;
    private readonly CancellationTokenSource stop;
    private readonly HostServer server;
    private readonly TaskQueue queue;

    private HostRuntime(FileStream instanceLock, CancellationTokenSource stop, HostServer server, TaskQueue queue)
    {
        this.instanceLock = instanceLock;
        this.stop = stop;
        this.server = server;
        this.queue = queue;
    }

    internal static HostRuntime? Create(HostProfile profile, IEnumerable<IWorkTaskHandler> taskHandlers)
    {
        var instanceLock = TryLock(profile);
        if (instanceLock is null)
            return null;

        try
        {
            var handlers = taskHandlers.ToDictionary(handler => handler.Kind, StringComparer.Ordinal);
            var state = new StateStore(profile.DataRoot);
            var files = new FileStore(state, profile.DataRoot);
            state.RecoverTasks();
            var workspaces = new WorkspaceService(state);
            var queue = new TaskQueue(state, workspaces, files, handlers);
            var stop = new CancellationTokenSource();
            var info = new HostInfo(Wire.Version, Guid.NewGuid(), handlers.Keys.Order(StringComparer.Ordinal).ToArray());
            var server = new HostServer(profile, state, workspaces, files, queue, info, stop);
            return new HostRuntime(instanceLock, stop, server, queue);
        }
        catch
        {
            instanceLock.Dispose();
            throw;
        }
    }

    internal async Task<int> RunAsync()
    {
        var workers = Enumerable.Range(0, 16)
            .Select(_ => server.ServeAsync())
            .Append(queue.RunAsync(stop.Token))
            .ToArray();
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

    public void Dispose()
    {
        stop.Dispose();
        instanceLock.Dispose();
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
