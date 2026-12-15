using System.Net;

namespace NginxSharp.Server.Upstreams;

/// <summary>
/// Re-resolves <c>server ... resolve</c> entries of one configuration generation: each group is looked up again when
/// the shortest TTL (or the resolver's <c>valid=</c>) expires. A failed lookup keeps the last known addresses.
/// </summary>
internal sealed class DnsRefresher : IAsyncDisposable
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _loops;
    private readonly Action<string, bool> _log;

    /// <param name="log">Receives a message and whether it reports a failure.</param>
    public DnsRefresher(IEnumerable<UpstreamGroup> groups, Action<string, bool> log)
    {
        _log = log;
        _loops = [.. groups.Where(g => g.ResolvedServers.Count > 0 && g.Resolver is not null).Distinct().Select(g => RunAsync(g, _stop.Token))];
    }

    public bool IsEmpty => _loops.Length == 0;

    private async Task RunAsync(UpstreamGroup group, CancellationToken token)
    {
        ResolverSettings resolver = group.Resolver!;
        try
        {
            while (!token.IsCancellationRequested)
            {
                Dictionary<ResolvedServer, IPAddress[]> results = [];
                TimeSpan wait = MaxInterval;
                foreach (ResolvedServer server in group.ResolvedServers)
                {
                    try
                    {
                        (IPAddress[] addresses, TimeSpan ttl) = await resolver.Client.ResolveAsync(server.Host, resolver.Ipv6, token);
                        results[server] = addresses;
                        wait = Min(wait, addresses.Length == 0 ? RetryInterval : resolver.Valid ?? ttl);
                        if (addresses.Length == 0)
                        {
                            _log($"\"{server.Host}\" in upstream \"{group.Name}\" has no addresses", true);
                        }
                    }
                    catch (DnsException ex)
                    {
                        wait = Min(wait, RetryInterval);
                        _log($"\"{server.Host}\" in upstream \"{group.Name}\" {ex.Message}", true);
                    }
                }

                if (group.UpdateResolved(results))
                {
                    _log($"upstream \"{group.Name}\" resolved to {string.Join(", ", group.Peers.Select(p => p.Name))}", false);
                }

                await Task.Delay(wait < MinInterval ? MinInterval : wait, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => right < left ? right : left;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_loops);
        _stop.Dispose();
    }
}
