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
            using var runtime = HostRuntime.Create(profile, taskHandlers);
            if (runtime is null)
            {
                Console.Error.WriteLine("A task host already owns this data directory.");
                return 2;
            }
            return await runtime.RunAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

}
