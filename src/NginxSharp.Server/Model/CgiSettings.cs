using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Model;

internal sealed record CgiSettings(string Protocol, Upstreams.UpstreamGroup Group, CgiParameter[] Parameters, TimeSpan ReadTimeout)
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public NextUpstreamConditions NextUpstream { get; init; } = NextUpstreamConditions.Error | NextUpstreamConditions.Timeout;

    public int NextUpstreamTries { get; init; }

    public TimeSpan NextUpstreamTimeout { get; init; }

    /// <summary><c>fastcgi_keep_conn on</c>: ask the application to keep the connection, and reuse it with upstream <c>keepalive</c>.</summary>
    public bool KeepConn { get; init; }
}

internal sealed record CgiParameter(string Name, ComplexValue Value, bool IfNotEmpty);
