using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Model;

[Flags]
public enum NextUpstreamConditions
{
    Off = 0,
    Error = 1,
    Timeout = 2,
    InvalidHeader = 4,
    Http500 = 8,
    Http502 = 16,
    Http503 = 32,
    Http504 = 64,
    Http403 = 128,
    Http404 = 256,
    Http429 = 512,
    NonIdempotent = 1024,
}

public sealed record ProxyRedirectRule(ComplexValue? Prefix, Util.PcreRegex? Regex, ComplexValue Replacement);

/// <summary>Merged <c>proxy_*</c> settings of a location that contains <c>proxy_pass</c>.</summary>
public sealed class ProxySettings
{
    /// <summary>The raw <c>proxy_pass</c> value (may contain variables).</summary>
    public required ComplexValue Target { get; init; }

    /// <summary>Resolved target when <see cref="Target"/> has no variables.</summary>
    public ProxyTarget? StaticTarget { get; init; }

    public required IReadOnlyList<(string Name, ComplexValue Value)> SetHeaders { get; init; }

    public required HashSet<string> HideHeaders { get; init; }

    public Version HttpVersion { get; init; } = System.Net.HttpVersion.Version10;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary><see langword="null"/> means <c>proxy_redirect off</c>.</summary>
    public IReadOnlyList<ProxyRedirectRule>? Redirects { get; init; }

    /// <summary>True when <c>proxy_redirect default</c> is in effect (the implicit default).</summary>
    public bool DefaultRedirect { get; init; } = true;

    public NextUpstreamConditions NextUpstream { get; init; } = NextUpstreamConditions.Error | NextUpstreamConditions.Timeout;

    public int NextUpstreamTries { get; init; }

    public TimeSpan NextUpstreamTimeout { get; init; }

    public bool InterceptErrors { get; init; }

    public bool PassRequestHeaders { get; init; } = true;

    public bool PassRequestBody { get; init; } = true;

    public bool Buffering { get; init; } = true;

    public bool RequestBuffering { get; init; } = true;

    internal const int MemoryLimit = 64 * 1024;
    internal const int PrefixLimit = 1024 * 1024;

    internal int BufferSize { get; init; } = MemoryLimit;

    internal int MaxTempFileSize { get; init; } = PrefixLimit;

    internal string? TempPath { get; init; }

    // Called only on spill, never during config checks or memory-only transfers.
    internal string GetTempDirectory() => TempPath is null ? Path.GetTempPath() : Directory.CreateDirectory(TempPath).FullName;

    public TimeSpan ClientBodyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public bool IgnoreClientAbort { get; init; }

    public bool SslVerify { get; init; }

    public ComplexValue? SetBody { get; init; }

    public ComplexValue? Method { get; init; }

    /// <summary>Location used for URI replacement and the default <c>proxy_redirect</c>.</summary>
    public required LocationKind LocationKind { get; init; }

    public required string LocationPrefix { get; init; }
}

/// <summary>A parsed <c>proxy_pass</c> URL.</summary>
public sealed record ProxyTarget(string Scheme, UpstreamGroup Upstream, string? Uri, string ProxyHost, string ProxyPort)
{
    public string Origin => $"{Scheme}://{ProxyHost}";
}
