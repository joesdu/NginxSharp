using System.Diagnostics;
using System.Net;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Upstreams;

public enum BalancerKind
{
    RoundRobin,
    LeastConn,
    IpHash,
    Hash,
    Random,
}

/// <summary>One <c>server</c> entry of an upstream, together with its passive health state.</summary>
public sealed class UpstreamPeer(string host, int port, int weight, int maxFails, TimeSpan failTimeout, bool backup, bool down)
{
    private readonly Lock _lock = new();
    private int _active;
    private int _healthy = 1;

    public string Host { get; } = host;

    public int Port { get; } = port;

    public string Address { get; } = host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? $"[{host}]:{port}" : $"{host}:{port}";

    /// <summary>The socket path of a <c>unix:</c> server; <see cref="Host"/> is then a name only the upstream clients resolve.</summary>
    public string? UnixPath { get; init; }

    /// <summary>The peer as nginx reports it in <c>$upstream_addr</c> and error messages.</summary>
    public string Name => UnixPath is null ? Address : "unix:" + UnixPath;

    /// <summary>A peer connecting to a unix domain socket.</summary>
    public static UpstreamPeer Unix(string path, int weight = 1, int maxFails = 1, TimeSpan? failTimeout = null, bool backup = false, bool down = false) =>
        new(UpstreamClients.UnixHost(path), 80, weight, maxFails, failTimeout ?? TimeSpan.FromSeconds(10), backup, down) { UnixPath = path };

    public int Weight { get; } = weight;

    public int MaxFails { get; } = maxFails;

    public TimeSpan FailTimeout { get; } = failTimeout;

    public bool Backup { get; } = backup;

    public bool Down { get; } = down;

    internal int CurrentWeight { get; set; }

    internal int EffectiveWeight { get; set; } = weight;

    internal int Fails { get; private set; }

    internal long Checked { get; set; }

    internal long Accessed { get; private set; }

    public int Active => Volatile.Read(ref _active);

    internal bool IsAvailable(long now, bool single)
    {
        if (Down || Volatile.Read(ref _healthy) == 0)
        {
            return false;
        }

        if (single || MaxFails == 0)
        {
            return true;
        }

        lock (_lock)
        {
            return Fails < MaxFails || Stopwatch.GetElapsedTime(Checked, now) > FailTimeout;
        }
    }

    internal void Acquire() => _ = Interlocked.Increment(ref _active);

    internal bool SetHealth(bool healthy) => Interlocked.Exchange(ref _healthy, healthy ? 1 : 0) != (healthy ? 1 : 0);

    /// <summary>Releases the peer and records the outcome (like <c>ngx_http_upstream_free_round_robin_peer</c>).</summary>
    public void Release(bool failed)
    {
        _ = Interlocked.Decrement(ref _active);
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (failed)
            {
                Fails++;
                Accessed = now;
                Checked = now;
                if (MaxFails > 0)
                {
                    EffectiveWeight = Math.Max(0, EffectiveWeight - (Weight / MaxFails));
                }
            }
            else if (Accessed < Checked)
            {
                Fails = 0;
            }
        }
    }

    public override string ToString() => Name;
}

/// <summary>A <c>server name:port resolve</c> entry: its addresses come from DNS and change at run time.</summary>
internal sealed record ResolvedServer(string Host, int Port, int Weight, int MaxFails, TimeSpan FailTimeout, bool Backup, bool Down);

/// <summary>A <c>resolver</c>: its client and the <c>valid=</c> override of record TTLs.</summary>
internal sealed record ResolverSettings(DnsClient Client, TimeSpan? Valid, bool Ipv6);

/// <summary>An <c>upstream</c> block (or the implicit single-server upstream of <c>proxy_pass http://host:port</c>).</summary>
public sealed class UpstreamGroup
{
    private readonly Lock _lock = new();
    private readonly UpstreamPeer[] _static;
    private UpstreamPeer[] _primary;
    private UpstreamPeer[] _backup;
    private (uint Hash, UpstreamPeer Peer)[]? _ring;
    private Dictionary<(ResolvedServer Server, IPAddress Address), UpstreamPeer> _resolved = [];

    public UpstreamGroup(string name, IReadOnlyList<UpstreamPeer> peers, BalancerKind balancer, ComplexValue? hashKey = null, bool consistent = false, bool randomTwo = false, bool isImplicit = false)
    {
        Name = name;
        _static = [.. peers];
        Balancer = balancer;
        HashKey = hashKey;
        Consistent = consistent;
        RandomTwo = randomTwo;
        IsImplicit = isImplicit;
        (_primary, _backup, _ring) = Arrange(_static);
    }

    /// <summary><c>server name resolve</c> entries whose addresses <see cref="UpdateResolved"/> keeps current.</summary>
    internal IReadOnlyList<ResolvedServer> ResolvedServers { get; init; } = [];

    /// <summary>The <c>resolver</c> used for <see cref="ResolvedServers"/>.</summary>
    internal ResolverSettings? Resolver { get; init; }

    private (UpstreamPeer[], UpstreamPeer[], (uint, UpstreamPeer)[]?) Arrange(IEnumerable<UpstreamPeer> peers)
    {
        UpstreamPeer[] primary = [.. peers.Where(p => !p.Backup)];
        UpstreamPeer[] backup = [.. peers.Where(p => p.Backup)];
        return (primary, backup, Balancer == BalancerKind.Hash && Consistent ? BuildRing(primary) : null);
    }

    /// <summary>
    /// Replaces the peers of resolved servers. An address that is still present keeps its peer, and with it its
    /// failure state and active connections; servers missing from <paramref name="results"/> keep their peers.
    /// </summary>
    internal bool UpdateResolved(IReadOnlyDictionary<ResolvedServer, IPAddress[]> results)
    {
        lock (_lock)
        {
            Dictionary<(ResolvedServer, IPAddress), UpstreamPeer> next = [];
            foreach (ResolvedServer server in ResolvedServers)
            {
                IEnumerable<IPAddress> addresses = results.TryGetValue(server, out IPAddress[]? found)
                    ? found
                    : _resolved.Keys.Where(k => k.Server == server).Select(k => k.Address);
                foreach (IPAddress address in addresses.Distinct())
                {
                    next[(server, address)] = _resolved.TryGetValue((server, address), out UpstreamPeer? existing)
                        ? existing
                        : new UpstreamPeer(address.ToString(), server.Port, server.Weight, server.MaxFails, server.FailTimeout, server.Backup, server.Down);
                }
            }

            if (next.Count == _resolved.Count && next.Keys.All(_resolved.ContainsKey))
            {
                return false;
            }

            _resolved = next;
            (_primary, _backup, _ring) = Arrange(_static.Concat(next.Values));
            return true;
        }
    }

    public string Name { get; }

    public BalancerKind Balancer { get; }

    public ComplexValue? HashKey { get; }

    public bool Consistent { get; }

    public bool RandomTwo { get; }

    public bool IsImplicit { get; }

    public int Keepalive { get; init; }

    /// <summary>Upstream <c>keepalive_timeout</c>: how long an idle kept connection may be reused.</summary>
    public TimeSpan KeepaliveTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private IdleConnections? _idle;

    /// <summary>Kept connections of protocols NginxSharp frames itself (FastCGI); HTTP uses the client's own pool.</summary>
    internal IdleConnections Idle => LazyInitializer.EnsureInitialized(ref _idle, () => new IdleConnections(Keepalive, KeepaliveTimeout));

    internal void CloseIdle() => _idle?.Dispose();

    public HealthCheckSettings? HealthCheck { get; init; }

    public IReadOnlyList<UpstreamPeer> Peers => [.. _primary, .. _backup];

    public int PeerCount => _primary.Length + _backup.Length;

    /// <summary>Selects the next peer not in <paramref name="tried"/>; returns <see langword="null"/> when no live peer is left ("no live upstreams").</summary>
    public UpstreamPeer? Select(RequestContext ctx, IReadOnlySet<UpstreamPeer> tried)
    {
        long now = Stopwatch.GetTimestamp();
        (UpstreamPeer[] primary, UpstreamPeer[] backup) = (_primary, _backup);
        bool single = primary.Length + backup.Length == 1;
        UpstreamPeer? peer = Select(primary, true, ctx, tried, now, single) ?? Select(backup, false, ctx, tried, now, single);
        peer?.Acquire();
        return peer;
    }

    /// <summary>Selects a peer for a stream connection without HTTP request context.</summary>
    internal UpstreamPeer? SelectStream(IReadOnlySet<UpstreamPeer>? tried = null)
    {
        long now = Stopwatch.GetTimestamp();
        bool Usable(UpstreamPeer p) => tried?.Contains(p) != true && p.IsAvailable(now, PeerCount == 1);
        UpstreamPeer? Pick(UpstreamPeer[] peers) => Balancer == BalancerKind.LeastConn
            ? LeastConn(peers, Usable, now) : RoundRobin(peers, Usable, now);

        lock (_lock)
        {
            UpstreamPeer? peer = Pick(_primary) ?? Pick(_backup);
            peer?.Acquire();
            return peer;
        }
    }

    private UpstreamPeer? Select(UpstreamPeer[] peers, bool primary, RequestContext ctx, IReadOnlySet<UpstreamPeer> tried, long now, bool single)
    {
        if (peers.Length == 0)
        {
            return null;
        }

        bool Usable(UpstreamPeer p) => !tried.Contains(p) && p.IsAvailable(now, single);

        lock (_lock)
        {
            switch (Balancer)
            {
                case BalancerKind.IpHash when primary:
                    {
                        byte[] bytes = ctx.RemoteAddress.GetAddressBytes();
                        Span<byte> key = bytes.Length == 4 ? bytes.AsSpan(0, 3) : bytes.AsSpan();
                        uint hash = 89u;
                        for (int attempt = 0; attempt < 20; attempt++)
                        {
                            foreach (byte b in key)
                            {
                                hash = ((hash * 113) + b) % 6271;
                            }

                            UpstreamPeer p = ByWeight(peers, hash);
                            if (Usable(p))
                            {
                                return p;
                            }
                        }

                        return RoundRobin(peers, Usable, now);
                    }

                case BalancerKind.Hash when primary && HashKey is not null:
                    {
                        uint hash = Crc32.Compute(HashKey.Evaluate(ctx));
                        if (_ring is { Length: > 0 } ring)
                        {
                            int index = Array.BinarySearch(ring, (hash, null!), RingComparer.Instance);
                            index = index < 0 ? ~index : index;
                            for (int i = 0; i < ring.Length; i++)
                            {
                                UpstreamPeer p = ring[(index + i) % ring.Length].Peer;
                                if (Usable(p))
                                {
                                    return p;
                                }
                            }

                            return null;
                        }

                        for (int attempt = 0; attempt < 20; attempt++)
                        {
                            UpstreamPeer p = ByWeight(peers, hash);
                            if (Usable(p))
                            {
                                return p;
                            }

                            hash = Crc32.Compute(hash.ToString(System.Globalization.CultureInfo.InvariantCulture) + HashKey.Raw);
                        }

                        return RoundRobin(peers, Usable, now);
                    }

                case BalancerKind.LeastConn:
                    return LeastConn(peers, Usable, now);

                case BalancerKind.Random:
                    {
                        UpstreamPeer[] candidates = peers.Where(Usable).ToArray();
                        if (candidates.Length == 0)
                        {
                            return null;
                        }

                        UpstreamPeer first = ByWeight(candidates, (uint)Random.Shared.Next());
                        if (!RandomTwo || candidates.Length == 1)
                        {
                            return first;
                        }

                        UpstreamPeer second = ByWeight(candidates, (uint)Random.Shared.Next());
                        return (long)second.Active * first.Weight < (long)first.Active * second.Weight ? second : first;
                    }

                default:
                    return RoundRobin(peers, Usable, now);
            }
        }
    }

    /// <summary>nginx's smooth weighted round-robin.</summary>
    private static UpstreamPeer? RoundRobin(IEnumerable<UpstreamPeer> peers, Func<UpstreamPeer, bool> usable, long now)
    {
        UpstreamPeer? best = null;
        int total = 0;
        foreach (UpstreamPeer p in peers)
        {
            if (!usable(p))
            {
                continue;
            }

            p.CurrentWeight += p.EffectiveWeight;
            total += p.EffectiveWeight;
            if (p.EffectiveWeight < p.Weight)
            {
                p.EffectiveWeight++;
            }

            if (best is null || p.CurrentWeight > best.CurrentWeight)
            {
                best = p;
            }
        }

        if (best is null)
        {
            return null;
        }

        best.CurrentWeight -= total;
        if (Stopwatch.GetElapsedTime(best.Checked, now) > best.FailTimeout)
        {
            best.Checked = now;
        }

        return best;
    }

    private static UpstreamPeer? LeastConn(UpstreamPeer[] peers, Func<UpstreamPeer, bool> usable, long now)
    {
        UpstreamPeer? best = null;
        List<UpstreamPeer> ties = [];
        foreach (UpstreamPeer p in peers)
        {
            if (!usable(p))
            {
                continue;
            }

            if (best is null || (long)p.Active * best.Weight < (long)best.Active * p.Weight)
            {
                best = p;
                ties.Clear();
                ties.Add(p);
            }
            else if ((long)p.Active * best.Weight == (long)best.Active * p.Weight)
            {
                ties.Add(p);
            }
        }

        return RoundRobin(ties, _ => true, now);
    }

    private static UpstreamPeer ByWeight(UpstreamPeer[] peers, uint hash)
    {
        int total = peers.Sum(p => p.Weight);
        int w = (int)(hash % (uint)Math.Max(1, total));
        foreach (UpstreamPeer p in peers)
        {
            w -= p.Weight;
            if (w < 0)
            {
                return p;
            }
        }

        return peers[^1];
    }

    private static (uint, UpstreamPeer)[] BuildRing(UpstreamPeer[] peers)
    {
        List<(uint, UpstreamPeer)> points = [];
        foreach (UpstreamPeer p in peers)
        {
            for (int i = 0; i < 160 * p.Weight; i++)
            {
                points.Add((Crc32.Compute($"{p.Address}\0{i}"), p));
            }
        }

        points.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return [.. points];
    }

    private sealed class RingComparer : IComparer<(uint Hash, UpstreamPeer Peer)>
    {
        public static readonly RingComparer Instance = new();

        public int Compare((uint Hash, UpstreamPeer Peer) x, (uint Hash, UpstreamPeer Peer) y) => x.Hash.CompareTo(y.Hash);
    }
}

internal static class Crc32
{
    private static readonly uint[] Table = CreateTable();

    public static uint Compute(string text)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in System.Text.Encoding.UTF8.GetBytes(text))
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] CreateTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0u; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
