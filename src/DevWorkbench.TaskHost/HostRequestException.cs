namespace DevWorkbench.TaskHost;

internal sealed class HostRequestException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}
