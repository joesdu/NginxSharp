using System.Security.Cryptography.X509Certificates;
using NginxSharp.Configuration;
using NginxSharp.Server.Logging;
using NginxSharp.Server.Routing;
using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Model;

/// <summary>The settings of the <c>http</c> block, compiled.</summary>
public sealed class HttpConfig
{
    public required IReadOnlyList<ServerConfig> Servers { get; init; }

    public required IReadOnlyList<ListenGroup> ListenGroups { get; init; }

    public required IReadOnlyDictionary<string, UpstreamGroup> Upstreams { get; init; }

    internal IReadOnlyDictionary<string, Modules.RateZone> RateZones { get; init; } = new Dictionary<string, Modules.RateZone>();
    internal IReadOnlyDictionary<string, Modules.ConnectionZone> ConnectionZones { get; init; } = new Dictionary<string, Modules.ConnectionZone>();
    internal IReadOnlyDictionary<string, Modules.Proxy.ProxyCacheZone> ProxyCacheZones { get; init; } = new Dictionary<string, Modules.Proxy.ProxyCacheZone>();

    /// <summary>Carries zone state (rate limits, connection counts, cache entries) over a reload when a zone is unchanged.</summary>
    internal void InheritLimits(HttpConfig previous)
    {
        foreach ((string name, Modules.Proxy.ProxyCacheZone zone) in ProxyCacheZones)
        {
            if (previous.ProxyCacheZones.TryGetValue(name, out Modules.Proxy.ProxyCacheZone? old))
            {
                zone.Inherit(old);
            }
        }

        foreach ((string name, Modules.RateZone zone) in RateZones)
        {
            if (previous.RateZones.TryGetValue(name, out Modules.RateZone? old))
            {
                zone.Inherit(old);
            }
        }

        foreach ((string name, Modules.ConnectionZone zone) in ConnectionZones)
        {
            if (previous.ConnectionZones.TryGetValue(name, out Modules.ConnectionZone? old))
            {
                zone.Inherit(old);
            }
        }
    }

    public TimeSpan KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(75);

    public int KeepAliveRequests { get; init; } = 1000;

    public TimeSpan ClientHeaderTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ClientBodyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public bool UnderscoresInHeaders { get; init; }

    /// <summary>Finds the listen group for a connection's local endpoint (exact address first, then wildcard).</summary>
    public ListenGroup? FindGroup(System.Net.IPAddress local, int port, string? unixPath) => FindGroup(local, port, unixPath, false);

    internal ListenGroup? FindGroup(System.Net.IPAddress local, int port, string? unixPath, bool http3)
    {
        ListenGroup? wildcard = null;
        foreach (ListenGroup group in ListenGroups)
        {
            ListenOptions l = group.Listen;
            if (l.Http3 != http3)
            {
                continue;
            }
            if (unixPath is not null)
            {
                if (l.UnixPath == unixPath)
                {
                    return group;
                }

                continue;
            }

            if (l.UnixPath is not null || l.Port != port)
            {
                continue;
            }

            if (l.IsWildcard)
            {
                if (wildcard is null || (l.Address ?? System.Net.IPAddress.Any).AddressFamily == local.AddressFamily)
                {
                    wildcard = group;
                }
            }
            else if (l.Address!.Equals(local))
            {
                return group;
            }
        }

        return wildcard;
    }
}

public sealed record ErrorLogTarget(string Path, DiagnosticLevel Level);

/// <summary>A complete, immutable configuration generation. Swapped atomically on reload.</summary>
public sealed class RuntimeConfig : IAsyncDisposable
{
    public required ConfigDocument Document { get; init; }

    public required ServerPaths Paths { get; init; }

    public required string PidPath { get; init; }

    public required IReadOnlyList<ErrorLogTarget> ErrorLogs { get; init; }

    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public HttpConfig? Http { get; init; }

    public StreamConfig? Stream { get; init; }

    internal IReadOnlyList<Mail.MailSettings> MailServers { get; init; } = [];

    public required AccessLogManager AccessLogs { get; init; }

    public required IReadOnlyList<ConfigDiagnostic> Diagnostics { get; init; }

    public ErrorLog ErrorLog { get; set; } = ErrorLog.Console;

    public required UpstreamResolver Upstreams { get; init; }

    public UpstreamClients Clients { get; } = new();

    /// <summary>Work that outlives a request, such as cache background updates.</summary>
    internal BackgroundWork Background { get; } = new();

    internal HealthCheckRunner? HealthChecks { get; set; }

    internal Hosting.StreamProxyHost? StreamHost { get; set; }

    /// <summary>Keeps the addresses of <c>server ... resolve</c> current.</summary>
    internal DnsRefresher? DnsRefresher { get; set; }

    /// <summary>Stops the background work that probes or re-resolves upstreams.</summary>
    internal async ValueTask StopHealthChecksAsync()
    {
        if (HealthChecks is { } healthChecks)
        {
            HealthChecks = null;
            await healthChecks.DisposeAsync();
        }

        if (DnsRefresher is { } refresher)
        {
            DnsRefresher = null;
            await refresher.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopHealthChecksAsync();
        if (StreamHost is { } streamHost)
        {
            StreamHost = null;
            await streamHost.StopAsync(ShutdownTimeout);
        }

        await Background.DisposeAsync();
        await AccessLogs.DisposeAsync();
        Clients.Dispose();
        foreach (UpstreamGroup group in Upstreams.All)
        {
            group.CloseIdle();
        }

        foreach (TlsSettings tls in (Http?.Servers.Select(s => s.Tls).OfType<TlsSettings>() ?? []).Concat(MailServers.Select(s => s.Tls).OfType<TlsSettings>())
            .Concat(Stream?.Servers.Select(s => s.Tls).OfType<TlsSettings>() ?? []).Distinct())
        {
            foreach (X509Certificate2 certificate in tls.Certificates.Concat(tls.ClientAuthorities))
            {
                certificate.Dispose();
            }
        }
        if (!ReferenceEquals(ErrorLog, ErrorLog.Console))
        {
            ErrorLog.Dispose();
        }
    }
}
