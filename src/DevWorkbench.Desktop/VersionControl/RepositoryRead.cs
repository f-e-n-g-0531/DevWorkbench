using System.ComponentModel;
using System.IO;
using System.Xml;

namespace DevWorkbench.Desktop;

// Owned by one UI surface. A superseded read may finish, but must never publish its result.
internal sealed class RepositoryRead
{
    private CancellationTokenSource? _request;
    private bool _closed;
    internal bool IsBusy => _request is not null;

    internal void Close()
    {
        _closed = true;
        Cancel();
    }

    internal void Cancel()
    {
        var pending = _request;
        _request = null;
        _ = pending?.CancelAsync();
    }

    internal async Task RunAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> show, Action<string> error,
        bool defer = false)
    {
        if (_closed)
            return;
        Cancel();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _request = request;
        try
        {
            // Keep the first click immediate. Superseded selections can cancel before a process starts.
            if (defer)
                await Task.Delay(110, request.Token);
            var result = await Task.Run(() => read(request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (ReferenceEquals(_request, request))
                show(result);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_request, request))
                error(UiText.Get("读取超时，请刷新重试。"));
        }
        catch (Exception problem) when (problem is IOException or InvalidDataException or UnauthorizedAccessException
            or Win32Exception or XmlException)
        {
            if (ReferenceEquals(_request, request))
                error(problem.Message);
        }
        finally
        {
            if (ReferenceEquals(_request, request))
                _request = null;
        }
    }
}
