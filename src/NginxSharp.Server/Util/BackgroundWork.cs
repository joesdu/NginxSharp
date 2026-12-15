namespace NginxSharp.Server.Util;

/// <summary>Bounded fire-and-forget work owned by one configuration generation (cancelled when it is disposed).</summary>
internal sealed class BackgroundWork(int limit = 64) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private int _running;
    private TaskCompletionSource? _idle;

    /// <summary>Starts <paramref name="work"/> unless the limit is reached or the owner is stopping.</summary>
    public bool TryStart(Func<CancellationToken, Task> work)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _running >= limit)
            {
                return false;
            }

            _running++;
        }

        CancellationToken token = _stop.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await work(token);
            }
            catch (Exception)
            {
                // Work items log their own failures; nothing may escape a fire-and-forget task.
            }
            finally
            {
                lock (_gate)
                {
                    if (--_running == 0)
                    {
                        _idle?.TrySetResult();
                    }
                }
            }
        }, CancellationToken.None);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        Task idle;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            _stop.Cancel();
            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_running == 0)
            {
                _idle.TrySetResult();
            }

            idle = _idle.Task;
        }

        try
        {
            await idle.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // Cancelled work that ignores the token is abandoned.
        }
    }
}
