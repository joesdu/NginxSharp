using System.Net;
using System.Text.RegularExpressions;
using NginxSharp.Server.Logging;
using NginxSharp.Server.Modules.Rewrite;
using NginxSharp.Server.Modules.StaticFiles;
using NginxSharp.Server.Routing;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Model;

public enum LocationKind
{
    /// <summary>Server-level configuration used when no location matches.</summary>
    Server,
    Exact,
    Prefix,
    PrefixNoRegex,
    Regex,
    RegexCaseless,
    Named,
    If,
}

public sealed record ErrorPage(ComplexValue Uri, int? OverrideStatus, bool UseResponseStatus);

public sealed record TryFilesRule(ComplexValue[] Candidates, ComplexValue Fallback, int? FallbackStatus, string? FallbackNamed);

public sealed record AccessRule(bool Allow, IPNetwork? Network, bool Unix);

public sealed record AuthBasicSettings(ComplexValue? Realm, string? UserFile);

public sealed record LimitExceptRule(HashSet<string> Methods, AccessRule[] Rules, AuthBasicSettings? Auth);

public sealed record HeaderRule(string Name, ComplexValue Value, bool Always);

public enum ExpiresKind
{
    Off,
    Epoch,
    Max,
    Access,
    Modified,
    Daily,
}

public sealed record ExpiresRule(ExpiresKind Kind, TimeSpan Time);

public sealed record GzipSettings(
    bool Enabled,
    HashSet<string> Types,
    bool AllTypes,
    long MinLength,
    int Level,
    bool Vary,
    HashSet<string> Proxied,
    Regex? Disable,
    bool DisableMsie6,
    bool RequireHttp11)
{
    public static GzipSettings Disabled { get; } = new(false, [], false, 20, 1, false, ["off"], null, false, true);
}

public sealed record AccessLogTarget(AccessLogWriter? Writer, LogFormat Format, ComplexValue? Condition);

public enum IfModifiedSinceMode
{
    Exact,
    Before,
    Off,
}

/// <summary>Fully merged, immutable configuration of one location (or of a server when no location matches).</summary>
public sealed class LocationConfig
{
    public required LocationKind Kind { get; init; }

    /// <summary>The URI prefix, exact URI, regex source or <c>@name</c>.</summary>
    public required string Pattern { get; init; }

    public Util.PcreRegex? Regex { get; init; }

    public LocationTree? Nested { get; set; }

    public ServerConfig Server { get; set; } = null!;

    public RewriteProgram Rewrite { get; set; } = RewriteProgram.Empty;

    public ComplexValue Root { get; init; } = ComplexValue.Literal("html");

    public ComplexValue? Alias { get; init; }

    public ComplexValue[] Index { get; init; } = [];

    public TryFilesRule? TryFiles { get; init; }

    public bool Autoindex { get; init; }

    public bool AutoindexExactSize { get; init; } = true;

    public bool AutoindexLocaltime { get; init; }

    public string AutoindexFormat { get; init; } = "html";

    public IReadOnlyDictionary<int, ErrorPage> ErrorPages { get; init; } = new Dictionary<int, ErrorPage>();

    public bool RecursiveErrorPages { get; init; }

    public bool Internal { get; init; }

    public bool StubStatus { get; init; }

    internal bool PrometheusMetrics { get; init; }

    public MimeTypes Types { get; init; } = MimeTypes.Default;

    public string DefaultType { get; init; } = "text/plain";

    public long ClientMaxBodySize { get; init; } = 1024 * 1024;

    internal Modules.RateLimitSettings? RateLimit { get; init; }

    internal Modules.ConnectionLimitSettings? ConnectionLimit { get; init; }

    public long LimitRate { get; init; }

    public long LimitRateAfter { get; init; }

    internal Modules.RealIp.RealIpSettings? RealIp { get; init; }

    public AccessRule[] AccessRules { get; init; } = [];

    public AuthBasicSettings? AuthBasic { get; init; }

    public bool SatisfyAny { get; init; }

    public LimitExceptRule? LimitExcept { get; init; }

    public HeaderRule[] AddHeaders { get; init; } = [];

    public ExpiresRule? Expires { get; init; }

    public GzipSettings Gzip { get; init; } = GzipSettings.Disabled;

    public ResponseFilterSettings ResponseFilters { get; init; } = ResponseFilterSettings.Disabled;

    public AccessLogTarget[] AccessLogs { get; init; } = [];

    public ProxySettings? Proxy { get; init; }

    public GrpcSettings? Grpc { get; init; }

    internal CgiSettings? Cgi { get; init; }

    internal Modules.Proxy.ProxyCacheSettings? ProxyCache { get; init; }

    public string ServerTokens { get; init; } = "on";

    public bool Etag { get; init; } = true;

    public IfModifiedSinceMode IfModifiedSince { get; init; } = IfModifiedSinceMode.Exact;

    public string? Charset { get; init; }

    public HashSet<string> CharsetTypes { get; init; } = [];

    public bool LogNotFound { get; init; } = true;

    public bool AbsoluteRedirect { get; init; } = true;

    public bool PortInRedirect { get; init; } = true;

    public bool ServerNameInRedirect { get; init; }

    public bool ChunkedTransferEncoding { get; init; } = true;

    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public bool HasRegexAlias { get; init; }

    public bool IsRegex => Kind is LocationKind.Regex or LocationKind.RegexCaseless;

    public override string ToString()
    {
        return Kind switch
        {
            LocationKind.Exact => $"location = {Pattern}",
            LocationKind.PrefixNoRegex => $"location ^~ {Pattern}",
            LocationKind.Regex => $"location ~ {Pattern}",
            LocationKind.RegexCaseless => $"location ~* {Pattern}",
            LocationKind.Server => "server",
            LocationKind.If => "if",
            _ => $"location {Pattern}",
        };
    }
}
