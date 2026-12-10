namespace DevWorkbench.Desktop;

internal enum VcsOperationResult { Succeeded, Failed, TimedOut, Canceled }

internal sealed record VcsOperationEntry(DateTimeOffset Time, string Repository, string RepositoryPath,
    string Operation, VcsOperationResult Result, string Message)
{
    public string LocalTime => Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string ResultLabel => Result switch
    {
        VcsOperationResult.Succeeded => "成功",
        VcsOperationResult.Failed => "失败",
        VcsOperationResult.TimedOut => "超时",
        VcsOperationResult.Canceled => "已取消",
        _ => ""
    };
}
