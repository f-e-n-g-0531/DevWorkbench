namespace DevWorkbench.Desktop;

internal enum VcsOperationResult { Succeeded, Failed, TimedOut, Canceled, NeedsAttention }

internal sealed class VcsAttentionException(string message) : System.IO.IOException(message);

internal sealed record VcsOperationEntry(DateTimeOffset Time, string Repository, string RepositoryPath,
    string Operation, VcsOperationResult Result, string Message)
{
    public string LocalTime => Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string ResultLabel => Result switch
    {
        VcsOperationResult.Succeeded => UiText.Get("成功"),
        VcsOperationResult.Failed => UiText.Get("失败"),
        VcsOperationResult.TimedOut => UiText.Get("超时"),
        VcsOperationResult.Canceled => UiText.Get("已取消"),
        VcsOperationResult.NeedsAttention => UiText.Get("需处理"),
        _ => ""
    };
}
