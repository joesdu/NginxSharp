namespace NginxSharp.Server.Upstreams;

public sealed record HealthCheckSettings(TimeSpan Interval, TimeSpan Timeout, string Uri, int ExpectedStatus);

internal sealed class HealthCheckRunner : IAsyncDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public HealthCheckRunner(IReadOnlyDictionary<string, UpstreamGroup> groups, Action<string> log)
    {
        _log = log;
        _loop = Task.WhenAll(groups.Values.Where(g => g.HealthCheck is not null)
            .SelectMany(group => group.Peers.Where(peer => !peer.Down)
                .Select(peer => RunAsync(group, peer, group.HealthCheck!, _stop.Token))));
    }

    private async Task RunAsync(UpstreamGroup group, UpstreamPeer peer, HealthCheckSettings check, CancellationToken token)
    {
        var uri = new Uri($"http://{peer.Address}{check.Uri}");
        while (!token.IsCancellationRequested)
        {
            bool healthy;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(check.Timeout);
                try
                {
                    using HttpResponseMessage response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    healthy = (int)response.StatusCode == check.ExpectedStatus;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    healthy = false;
                }
            }

            if (peer.SetHealth(healthy))
            {
                _log($"health check {(healthy ? "passed" : "failed")} for upstream {group.Name} peer {peer.Address}");
            }

            await Task.Delay(check.Interval, token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        finally
        {
            _http.Dispose();
            _stop.Dispose();
        }
    }
}
