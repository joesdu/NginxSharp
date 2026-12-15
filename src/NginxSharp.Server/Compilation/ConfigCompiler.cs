using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Logging;
using NginxSharp.Server.Model;
using NginxSharp.Server.Modules.Rewrite;
using NginxSharp.Server.Modules.StaticFiles;
using NginxSharp.Server.Routing;
using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

/// <param name="OpenLogs">Open log files (false for <c>-t</c>).</param>
/// <param name="ErrorLogOverride">Value of <c>-e</c>.</param>
public sealed record CompileOptions(bool OpenLogs = true, string? ErrorLogOverride = null);

/// <summary>Compiles a validated <see cref="ConfigDocument"/> into an immutable <see cref="RuntimeConfig"/>.</summary>
public sealed partial class ConfigCompiler
{
    private readonly ConfigDocument _doc;
    private readonly CompileOptions _options;
    private readonly ServerPaths _paths;
    private readonly VariableRegistry _variables = new();
    private readonly List<ConfigDiagnostic> _diagnostics;
    private readonly Dictionary<string, LogFormat> _logFormats = [with(StringComparer.Ordinal)];
    private readonly Dictionary<Directive, MimeTypes> _mimeCache = [];
    private readonly bool _caseInsensitive = OperatingSystem.IsWindows();
    private AccessLogManager _accessLogs = null!;
    private UpstreamResolver _upstreams = null!;

    private ConfigCompiler(ConfigDocument doc, CompileOptions options)
    {
        _doc = doc;
        _options = options;
        _paths = new ServerPaths(doc.Prefix, doc.ConfPrefix);
        _diagnostics = [.. doc.Diagnostics];
    }

    public static RuntimeConfig Compile(ConfigDocument doc, CompileOptions? options = null) => new ConfigCompiler(doc, options ?? new CompileOptions()).Compile();

    private RuntimeConfig Compile()
    {
        ConfigBlock root = _doc.Root;
        foreach (string name in (string[])["http", "events", "mail", "stream"])
        {
            if (root.All(name).Skip(1).FirstOrDefault() is { } dup)
            {
                throw ConfigException.Duplicate(dup);
            }
        }

        var mainScope = new Scope(root, null);
        string pid = _paths.Resolve(mainScope.String("pid") ?? "logs/nginx.pid");
        List<ErrorLogTarget> errorLogs = ParseErrorLogs(root);
        TimeSpan shutdown = root.Last("worker_shutdown_timeout") is { } wst ? NginxValues.ParseTime(wst) : TimeSpan.FromSeconds(30);

        _accessLogs = new AccessLogManager(_options.OpenLogs);
        IReadOnlyList<Mail.MailSettings> mail;
        HttpConfig? http;
        StreamConfig? stream;
        try
        {
            http = root.First("http") is { } httpDirective ? CompileHttp(httpDirective.Block!) : null;
            stream = root.First("stream") is { } streamDirective ? CompileStream(streamDirective) : null;
            mail = root.First("mail") is { } m ? CompileMail(m, http) : [];
            _upstreams ??= new UpstreamResolver(new Dictionary<string, UpstreamGroup>());
        }
        catch
        {
            _accessLogs.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        return new RuntimeConfig
        {
            Document = _doc,
            Paths = _paths,
            PidPath = pid,
            ErrorLogs = errorLogs,
            ShutdownTimeout = shutdown,
            Http = http,
            Stream = stream,
            MailServers = mail,
            AccessLogs = _accessLogs,
            Upstreams = _upstreams,
            Diagnostics = _diagnostics,
        };
    }

    private List<ErrorLogTarget> ParseErrorLogs(ConfigBlock root)
    {
        if (_options.ErrorLogOverride is { } overridePath)
        {
            return [new ErrorLogTarget(overridePath == "stderr" ? "stderr" : _paths.Resolve(overridePath), DiagnosticLevel.Notice)];
        }

        List<ErrorLogTarget> list = [];
        foreach (Directive d in root.All("error_log"))
        {
            string path = d.Args[0];
            DiagnosticLevel level = d.Args.Count > 1 ? ParseLevel(d, d.Args[1]) : DiagnosticLevel.Error;
            list.Add(new ErrorLogTarget(path is "stderr" || path.Contains(':', StringComparison.Ordinal) && path.StartsWith("syslog", StringComparison.Ordinal) ? path : _paths.Resolve(path), level));
        }

        if (list.Count == 0)
        {
            list.Add(new ErrorLogTarget(_paths.Resolve("logs/error.log"), DiagnosticLevel.Error));
        }

        return list;
    }

    private static DiagnosticLevel ParseLevel(Directive d, string value)
    {
        try
        {
            return ErrorLog.ParseLevel(value);
        }
        catch (ConfigException)
        {
            throw new ConfigException($"invalid log level \"{value}\"", d);
        }
    }

    private void Warn(string message, Directive d) => _diagnostics.Add(new ConfigDiagnostic(DiagnosticLevel.Warn, message, d.Location));

    private HttpConfig CompileHttp(ConfigBlock block)
    {
        var scope = new Scope(block, null);
        ValidateTlsOptions(block);

        // Register the actual instances before resolving sources, including forward references.
        List<Action> compileLookups = [];
        foreach (Directive map in block.All("map"))
        {
            var def = new MapDefinition(MapDefinition.VariableName(map, map.Args[1]));
            _variables.AddMap(def);
            compileLookups.Add(() => def.Compile(map, _variables));
        }

        foreach (Directive geo in block.All("geo"))
        {
            var def = new GeoDefinition();
            _variables.AddGeo(MapDefinition.VariableName(geo, geo.Args[^1]), def);
            compileLookups.Add(() => def.Compile(geo, _variables));
        }

        foreach (Action compile in compileLookups)
        {
            compile();
        }

        CompileRateZones(block);
        CompileConnectionZones(block);
        _ = CompileRateLimit(scope);
        _ = CompileConnectionLimit(scope);
        ValidateCgi(block);
        CompileProxyCaches(scope);
        _ = ParseProxyBuffers(scope);
        _logFormats["combined"] = new LogFormat("combined", LogEscape.Default, ComplexValue.Parse(LogFormat.CombinedFormat, _variables));
        foreach (Directive lf in block.All("log_format"))
        {
            var args = lf.Args.Skip(1).ToList();
            LogEscape escape = LogEscape.Default;
            if (args.Count > 0 && args[0].StartsWith("escape=", StringComparison.Ordinal))
            {
                escape = args[0][7..] switch
                {
                    "default" => LogEscape.Default,
                    "json" => LogEscape.Json,
                    "none" => LogEscape.None,
                    _ => throw ConfigException.InvalidValue(lf, args[0]),
                };
                args.RemoveAt(0);
            }

            if (_logFormats.ContainsKey(lf.Args[0]) && lf.Args[0] != "combined")
            {
                throw new ConfigException($"duplicate \"log_format\" name \"{lf.Args[0]}\"", lf);
            }

            if (lf.Args[0] == "combined")
            {
                throw new ConfigException("duplicate \"log_format\" name \"combined\"", lf);
            }

            _logFormats[lf.Args[0]] = new LogFormat(lf.Args[0], escape, ComplexValue.Parse(string.Concat(args), _variables));
        }

        var upstreams = new Dictionary<string, UpstreamGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (Directive u in block.All("upstream"))
        {
            if (upstreams.ContainsKey(u.Args[0]))
            {
                throw new ConfigException($"duplicate upstream \"{u.Args[0]}\"", u);
            }

            upstreams[u.Args[0]] = CompileUpstream(u, resolver: block.Last("resolver"), resolverTimeout: block.Last("resolver_timeout"));
        }

        _upstreams = new UpstreamResolver(upstreams);

        List<ServerConfig> servers = [];
        foreach (Directive s in block.All("server"))
        {
            servers.Add(CompileServer(s, scope, servers.Count));
        }

        List<ListenGroup> groups = BuildListenGroups(servers);
        foreach (ListenGroup group in groups.Where(g => g.Listen.Http3 && g.Servers.All(s => !s.Http3)))
        {
            Warn($"HTTP/3 is disabled in every server listening on {group.Listen.Key}; the QUIC listener is not opened", block.All("server").ElementAt(group.Servers[0].Index));
        }

        ServerConfig[] quic = [.. servers.Where(s => s.Http3 && s.Listens.Any(l => l.Http3))];
        if (quic.Any(s => s.QuicRetry) && quic.Any(s => !s.QuicRetry))
        {
            Warn("\"quic_retry\" is a process-wide MsQuic setting; it applies to every QUIC listener", block.All("server").ElementAt(quic.First(s => s.QuicRetry).Index));
        }

        return new HttpConfig
        {
            Servers = servers,
            ListenGroups = groups,
            Upstreams = upstreams,
            RateZones = _rateZones,
            ConnectionZones = _connectionZones,
            ProxyCacheZones = _proxyCaches,
            KeepAliveTimeout = scope.Get("keepalive_timeout") is { } kt ? NginxValues.ParseTime(kt) : TimeSpan.FromSeconds(75),
            KeepAliveRequests = scope.Get("keepalive_requests") is { } kr ? NginxValues.ParseInt(kr) : 1000,
            ClientHeaderTimeout = scope.Get("client_header_timeout") is { } cht ? NginxValues.ParseTime(cht) : TimeSpan.FromSeconds(60),
            ClientBodyTimeout = scope.Get("client_body_timeout") is { } cbt ? NginxValues.ParseTime(cbt) : TimeSpan.FromSeconds(60),
            UnderscoresInHeaders = scope.Flag("underscores_in_headers", false),
        };
    }

    /// <param name="resolver">The enclosing block's <c>resolver</c>; one inside the upstream block takes precedence.</param>
    private UpstreamGroup CompileUpstream(Directive u, bool stream = false, Directive? resolver = null, Directive? resolverTimeout = null)
    {
        ConfigBlock block = u.Block!;
        BalancerKind balancer = BalancerKind.RoundRobin;
        ComplexValue? hashKey = null;
        bool consistent = false;
        bool randomTwo = false;
        foreach (Directive d in block.Directives)
        {
            switch (d.Name)
            {
                case "least_conn":
                    balancer = BalancerKind.LeastConn;
                    break;
                case "ip_hash":
                    balancer = BalancerKind.IpHash;
                    break;
                case "hash":
                    balancer = BalancerKind.Hash;
                    hashKey = ComplexValue.Parse(d.Args[0], _variables);
                    consistent = d.Args.Count > 1 && (d.Args[1] == "consistent" ? true : throw ConfigException.InvalidValue(d, d.Args[1]));
                    break;
                case "random":
                    balancer = BalancerKind.Random;
                    randomTwo = d.Args.Count > 0 && (d.Args[0] == "two" ? true : throw ConfigException.InvalidValue(d, d.Args[0]));
                    break;
            }
        }

        List<UpstreamPeer> peers = [];
        List<ResolvedServer> resolved = [];
        foreach (Directive d in block.All("server"))
        {
            bool resolve = false;
            string? unix = d.Args[0].StartsWith("unix:", StringComparison.Ordinal) ? ParseUnixPath(d, d.Args[0]) : null;
            (string host, int port) = unix is not null ? ("", 0) : stream ? ParseStreamEndpoint(d) : ParseHostPort(d, d.Args[0], 80);
            int weight = 1, maxFails = 1;
            var failTimeout = TimeSpan.FromSeconds(10);
            bool backup = false, down = false;
            foreach (string? arg in d.Args.Skip(1))
            {
                int eq = arg.IndexOf('=', StringComparison.Ordinal);
                string key = eq < 0 ? arg : arg[..eq];
                string value = eq < 0 ? "" : arg[(eq + 1)..];
                switch (key)
                {
                    case "weight" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int w) && w > 0:
                        weight = w;
                        break;
                    case "max_fails" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int mf):
                        maxFails = mf;
                        break;
                    case "fail_timeout" when NginxValues.TryParseTime(value, out TimeSpan ft):
                        failTimeout = ft;
                        break;
                    case "backup" when eq < 0:
                        if (balancer is BalancerKind.Hash or BalancerKind.IpHash or BalancerKind.Random)
                        {
                            throw new ConfigException("balancing method does not support parameter \"backup\"", d);
                        }

                        backup = true;
                        break;
                    case "down" when eq < 0:
                        down = true;
                        break;
                    case "resolve" when eq < 0 && unix is null:
                        resolve = !IPAddress.TryParse(host, out _);
                        break;
                    case "max_conns" or "slow_start" or "service" or "route" or "drain" when !stream:
                        Warn($"parameter \"{key}\" of \"server\" directive is not supported and ignored", d);
                        break;
                    default:
                        throw new ConfigException($"invalid parameter \"{arg}\"", d);
                }
            }

            if (resolve)
            {
                resolved.Add(new ResolvedServer(host, port, weight, maxFails, failTimeout, backup, down));
                continue;
            }

            peers.Add(unix is not null
                ? UpstreamPeer.Unix(unix, weight, maxFails, failTimeout, backup, down)
                : new UpstreamPeer(host, port, weight, maxFails, failTimeout, backup, down));
        }

        if (peers.Count == 0 && resolved.Count == 0)
        {
            throw new ConfigException($"no servers are inside upstream", u);
        }

        ResolverSettings? resolverSettings = null;
        if (resolved.Count > 0)
        {
            Directive? use = block.Last("resolver") ?? resolver;
            resolverSettings = use is null
                ? throw new ConfigException($"no resolver defined to resolve \"{resolved[0].Host}\"", block.All("server").First(s => s.Args.Contains("resolve")))
                : ParseResolver(use, block.Last("resolver_timeout") ?? resolverTimeout);
        }

        return new UpstreamGroup(u.Args[0], peers, balancer, hashKey, consistent, randomTwo)
        {
            ResolvedServers = resolved,
            Resolver = resolverSettings,
            Keepalive = block.Last("keepalive") is { } ka ? NginxValues.ParseInt(ka) : 0,
            KeepaliveTimeout = block.Last("keepalive_timeout") is { } kt ? NginxValues.ParseTime(kt) : TimeSpan.FromSeconds(60),
            HealthCheck = ParseHealthCheck(block),
        };
    }

    /// <summary><c>resolver address ... [valid=time] [ipv6=on|off] [status_zone=zone]</c>; names are resolved once, here.</summary>
    private static ResolverSettings ParseResolver(Directive d, Directive? timeout)
    {
        List<IPEndPoint> servers = [];
        TimeSpan? valid = null;
        bool ipv6 = true;
        foreach (string arg in d.Args)
        {
            if (arg.StartsWith("valid=", StringComparison.Ordinal))
            {
                valid = NginxValues.TryParseTime(arg[6..], out TimeSpan v) && v > TimeSpan.Zero ? v : throw ConfigException.InvalidValue(d, arg);
            }
            else if (arg.StartsWith("ipv6=", StringComparison.Ordinal))
            {
                ipv6 = arg[5..] switch { "on" => true, "off" => false, _ => throw ConfigException.InvalidValue(d, arg) };
            }
            else if (arg.StartsWith("ipv4=", StringComparison.Ordinal) || arg.StartsWith("status_zone=", StringComparison.Ordinal))
            {
                if (arg == "ipv4=off")
                {
                    throw new ConfigException("\"ipv4=off\" is not supported", d);
                }
            }
            else
            {
                (string host, int port) = arg.Contains(':') && !arg.StartsWith('[') && arg.IndexOf(':') != arg.LastIndexOf(':')
                    ? (arg, 53) // a bare IPv6 address
                    : ParseHostPort(d, arg, 53);
                IPAddress[] addresses = IPAddress.TryParse(host, out IPAddress? ip) ? [ip] : ResolveResolverHost(d, host);
                servers.AddRange(addresses.Select(a => new IPEndPoint(a, port)));
            }
        }

        if (servers.Count == 0)
        {
            throw new ConfigException("no name servers defined", d);
        }

        TimeSpan wait = timeout is null ? TimeSpan.FromSeconds(30) : NginxValues.ParseTime(timeout);
        return new ResolverSettings(new DnsClient(servers, wait), valid, ipv6);
    }

    private static IPAddress[] ResolveResolverHost(Directive d, string host)
    {
        try
        {
            return Dns.GetHostAddresses(host);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            throw new ConfigException($"host not found in resolver \"{host}\" ({ex.Message})", d);
        }
    }

    private static HealthCheckSettings? ParseHealthCheck(ConfigBlock block)
    {
        Directive? directive = block.Last("health_check");
        if (directive is null)
        {
            return null;
        }

        TimeSpan interval = TimeSpan.FromSeconds(5);
        TimeSpan timeout = TimeSpan.FromSeconds(1);
        string uri = "/";
        int status = 200;
        HashSet<string> seen = [];
        foreach (string arg in directive.Args)
        {
            int equals = arg.IndexOf('=');
            if (equals <= 0 || !seen.Add(arg[..equals]))
            {
                throw ConfigException.InvalidValue(directive, arg);
            }

            string value = arg[(equals + 1)..];
            switch (arg[..equals])
            {
                case "interval" when NginxValues.TryParseTime(value, out TimeSpan period) && period.TotalMilliseconds is >= 1 and <= int.MaxValue:
                    interval = period;
                    break;
                case "timeout" when NginxValues.TryParseTime(value, out TimeSpan duration) && duration.TotalMilliseconds is >= 1 and <= int.MaxValue:
                    timeout = duration;
                    break;
                case "uri" when value.StartsWith('/') && value.Length <= 2048 && value.All(c => c is > ' ' and <= '~' and not '#' and not '\\'):
                    uri = value;
                    break;
                case "status" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int code) && code is >= 100 and <= 599:
                    status = code;
                    break;
                default:
                    throw ConfigException.InvalidValue(directive, arg);
            }
        }

        foreach (Directive peer in block.All("server").Where(s => !s.Args[0].StartsWith("unix:", StringComparison.Ordinal)))
        {
            (string host, _) = ParseHostPort(peer, peer.Args[0], 80);
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            {
                throw ConfigException.InvalidValue(peer, host);
            }
        }

        return new HealthCheckSettings(interval, timeout, uri, status);
    }

    /// <summary>The path of a <c>unix:</c> address. Unix domain sockets are supported on Linux, macOS and Windows 10 1803+.</summary>
    private static string ParseUnixPath(Directive d, string value)
    {
        string path = value[5..];
        return path.Length == 0 || path.Contains('$') || path.Any(char.IsControl) ? throw ConfigException.InvalidValue(d, value) : path;
    }

    private static (string Host, int Port) ParseHostPort(Directive d, string value, int defaultPort)
    {
        if (value.StartsWith("unix:", StringComparison.Ordinal))
        {
            throw new ConfigException($"unix domain sockets are not supported in \"{value}\"", d);
        }

        int bracket = value.LastIndexOf(']');
        int colon = value.LastIndexOf(':');
        if (colon > bracket && value.IndexOf(':', StringComparison.Ordinal) == colon || (bracket > 0 && colon > bracket))
        {
            if (!int.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is <= 0 or > 65535)
            {
                throw new ConfigException($"invalid port in \"{value}\"", d);
            }

            return (value[..colon].Trim('[', ']'), port);
        }

        return (value.Trim('[', ']'), defaultPort);
    }

    private ServerConfig CompileServer(Directive s, Scope httpScope, int index)
    {
        ConfigBlock block = s.Block!;
        Scope scope = httpScope.Child(block);
        ValidateTlsOptions(block);
        var listens = block.All("listen").Select(ParseListen).ToList();
        if (listens.Count == 0)
        {
            listens.Add(new ListenOptions(null, 80, null, false, false, false));
        }

        string[] names = block.All("server_name").SelectMany(d => d.Args).Select(n => n.StartsWith('~') ? n : n.ToLowerInvariant()).ToArray();
        if (names.Length == 0)
        {
            names = [""];
        }

        TlsHandshakePolicy handshake = CompileHandshakePolicy(scope, listens, s);
        var server = new ServerConfig
        {
            Index = index,
            Names = names,
            Listens = listens,
            Tls = listens.Any(l => l.Ssl) ? LoadTls(scope, s) with { Handshake = handshake } : null,
            Http2 = scope.Flag("http2", false),
            Http3 = scope.Flag("http3", true),
            QuicRetry = scope.Flag("quic_retry", false),
            MergeSlashes = scope.Flag("merge_slashes", true),
        };

        if (listens.Any(l => l.Http3) && (server.Tls!.Protocols & SslProtocols.Tls13) == 0)
        {
            throw new ConfigException("QUIC requires TLSv1.3", s);
        }

        server.Rewrite = RewriteProgram.Compile(block, _variables, null);
        List<LocationConfig> top = [];
        foreach (Directive d in block.All("location"))
        {
            LocationConfig loc = CompileLocation(d, scope, null, server);
            if (loc.Kind == LocationKind.Named)
            {
                if (!server.Named.TryAdd(loc.Pattern, loc))
                {
                    throw new ConfigException($"duplicate location \"{loc.Pattern}\"", d);
                }
            }
            else
            {
                top.Add(loc);
            }
        }

        CheckDuplicates(top, s);
        server.Locations = new LocationTree(top, _caseInsensitive);
        server.DefaultLocation = BuildLocation(LocationKind.Server, "", null, scope, block, server);
        return server;
    }

    private void CheckDuplicates(List<LocationConfig> locations, Directive origin)
    {
        StringComparer comparer = _caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        foreach (LocationConfig? l in locations.Where(l => l.Kind is LocationKind.Exact or LocationKind.Prefix or LocationKind.PrefixNoRegex))
        {
            string key = (l.Kind == LocationKind.Exact ? "=" : "") + l.Pattern;
            if (!seen.Add(key))
            {
                throw new ConfigException($"duplicate location \"{l.Pattern}\"", origin);
            }
        }
    }

    private ListenOptions ParseListen(Directive d)
    {
        string value = d.Args[0];
        IPAddress? address = null;
        string? unix = null;
        int port = 80;
        if (value.StartsWith("unix:", StringComparison.Ordinal))
        {
            unix = value[5..];
        }
        else if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int p))
        {
            port = p;
        }
        else
        {
            (string? host, int hp) = ParseHostPort(d, value, 80);
            port = hp;
            if (host != "*")
            {
                address = IPAddress.TryParse(host, out IPAddress? ip) ? ip : ResolveListenHost(d, host);
            }
        }

        if (unix is null && port is <= 0 or > 65535)
        {
            throw new ConfigException($"invalid port in \"{value}\" of the \"listen\" directive", d);
        }

        bool ssl = false, http2 = false, http3 = false, def = false, proxyProtocol = false;
        foreach (string? arg in d.Args.Skip(1))
        {
            string key = arg.Split('=')[0];
            switch (key)
            {
                case "ssl":
                    ssl = true;
                    break;
                case "http2":
                    http2 = true;
                    break;
                case "default_server" or "default":
                    def = true;
                    break;
                case "proxy_protocol" when arg == key:
                    proxyProtocol = true;
                    break;
                case "quic" when arg == key:
                    http3 = true;
                    ssl = true;
                    break;
                case "reuseport" or "deferred" or "bind" or "ipv6only" or "backlog" or "rcvbuf" or "sndbuf" or "accept_filter" or "fastopen" or "so_keepalive" or "setfib":
                    break;
                default:
                    throw new ConfigException($"invalid parameter \"{arg}\"", d);
            }
        }

        if (address is not null && (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) && address.AddressFamily == AddressFamily.InterNetwork)
        {
            address = null;
        }

        if (http3 && (unix is not null || http2 || d.Args.Contains("ssl")))
        {
            throw new ConfigException("quic requires a separate UDP listen without ssl or http2 parameters", d);
        }

        if (http3 && proxyProtocol)
        {
            throw new ConfigException("the \"quic\" and \"proxy_protocol\" parameters cannot be used together", d);
        }

        return new ListenOptions(address, port, unix, ssl, http2, def) { Http3 = http3, ProxyProtocol = proxyProtocol };
    }

    private static IPAddress ResolveListenHost(Directive d, string host)
    {
        try
        {
            IPAddress[] addresses = Dns.GetHostAddresses(host);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            throw new ConfigException($"host not found in \"{host}\" of the \"listen\" directive", d);
        }
    }

    private List<ListenGroup> BuildListenGroups(List<ServerConfig> servers)
    {
        var byKey = new Dictionary<string, (ListenOptions Listen, List<ServerConfig> Servers, ServerConfig? Default)>(StringComparer.OrdinalIgnoreCase);
        foreach (ServerConfig server in servers)
        {
            foreach (ListenOptions listen in server.Listens)
            {
                if (!byKey.TryGetValue(listen.Key, out (ListenOptions Listen, List<ServerConfig> Servers, ServerConfig? Default) entry))
                {
                    entry = (listen, [], null);
                }
                else
                {
                    entry.Listen = entry.Listen with
                    {
                        Ssl = entry.Listen.Ssl || listen.Ssl,
                        Http2 = entry.Listen.Http2 || listen.Http2,
                        ProxyProtocol = entry.Listen.ProxyProtocol || listen.ProxyProtocol,
                    };
                }

                if (!entry.Servers.Contains(server))
                {
                    entry.Servers.Add(server);
                }

                if (listen.DefaultServer)
                {
                    if (entry.Default is not null && entry.Default != server)
                    {
                        throw new ConfigException($"a duplicate default server for {listen.Key}");
                    }

                    entry.Default = server;
                }

                byKey[listen.Key] = entry;
            }
        }

        foreach (var entry in byKey.Values.Where(e => e.Listen.Ssl))
        {
            TlsHandshakePolicy? policy = null;
            foreach (TlsSettings tls in entry.Servers.Select(s => s.Tls).OfType<TlsSettings>())
            {
                policy ??= tls.Handshake;
                if (!policy.Matches(tls.Handshake))
                {
                    throw new ConfigException($"conflicting TLS session or cipher policies for {entry.Listen.Key}");
                }
            }
        }

        return [.. byKey.Values.Select(e => new ListenGroup(e.Listen, e.Servers, e.Default ?? e.Servers[0]))];
    }

    private TlsSettings LoadTls(Scope scope, Directive server)
    {
        IReadOnlyList<Directive> certs = scope.GetAll("ssl_certificate");
        IReadOnlyList<Directive> keys = scope.GetAll("ssl_certificate_key");
        if (certs.Count == 0)
        {
            throw new ConfigException($"no \"ssl_certificate\" is defined for the \"listen ... ssl\" directive", server);
        }

        if (keys.Count < certs.Count)
        {
            throw new ConfigException($"no \"ssl_certificate_key\" is defined for certificate \"{certs[^1].Args[0]}\"", certs[^1]);
        }

        string[] passwords = scope.Get("ssl_password_file") is { } pf ? File.ReadAllLines(_paths.ResolveConf(pf.Args[0])) : [];
        List<X509Certificate2> loaded = [];
        for (int i = 0; i < certs.Count; i++)
        {
            if (certs[i].Args[0].Contains('$', StringComparison.Ordinal))
            {
                throw new ConfigException("variables in \"ssl_certificate\" are not supported", certs[i]);
            }

            loaded.Add(LoadCertificate(certs[i], _paths.ResolveConf(certs[i].Args[0]), _paths.ResolveConf(keys[i].Args[0]), passwords));
        }

        SslProtocols protocols = ParseSslProtocols(scope.Get("ssl_protocols"));
        ClientCertificatePolicy clientPolicy = scope.String("ssl_verify_client") switch
        {
            null or "off" => ClientCertificatePolicy.Off,
            "on" => ClientCertificatePolicy.Required,
            "optional" => ClientCertificatePolicy.Optional,
            "optional_no_ca" => ClientCertificatePolicy.OptionalNoCa,
            var value => throw ConfigException.InvalidValue(scope.Get("ssl_verify_client")!, value),
        };
        X509Certificate2[] authorities = scope.Get("ssl_client_certificate") is { } clientCertificate
            ? LoadClientAuthorities(clientCertificate)
            : [];
        if (clientPolicy is ClientCertificatePolicy.Required or ClientCertificatePolicy.Optional && authorities.Length == 0)
        {
            throw new ConfigException($"no \"ssl_client_certificate\" is defined for \"ssl_verify_client {scope.String("ssl_verify_client")}\"", server);
        }

        int verifyDepth = scope.Get("ssl_verify_depth") is { } depth
            ? NginxValues.ParseInt(depth)
            : 1;
        if (verifyDepth < 0)
        {
            throw ConfigException.InvalidValue(scope.Get("ssl_verify_depth")!, scope.String("ssl_verify_depth")!);
        }

        return new TlsSettings([.. loaded], protocols)
        {
            ClientCertificate = clientPolicy,
            ClientAuthorities = authorities,
            ClientVerifyDepth = verifyDepth,
        };
    }

    /// <summary>An <c>ssl_protocols</c>-style list; SSLv2/SSLv3 are accepted and never enabled. Defaults to TLS 1.2 and 1.3.</summary>
    private static SslProtocols ParseSslProtocols(Directive? directive)
    {
        SslProtocols protocols = SslProtocols.None;
        foreach (string p in directive?.Args ?? ["TLSv1.2", "TLSv1.3"])
        {
#pragma warning disable SYSLIB0039, CA5397
            protocols |= p switch
            {
                "TLSv1" => SslProtocols.Tls,
                "TLSv1.1" => SslProtocols.Tls11,
                "TLSv1.2" => SslProtocols.Tls12,
                "TLSv1.3" => SslProtocols.Tls13,
                "SSLv2" or "SSLv3" => SslProtocols.None,
                _ => throw ConfigException.InvalidValue(directive!, p),
            };
#pragma warning restore SYSLIB0039, CA5397
        }

        return protocols == SslProtocols.None ? SslProtocols.Tls12 | SslProtocols.Tls13 : protocols;
    }

    private X509Certificate2[] LoadClientAuthorities(Directive directive)
    {
        string path = _paths.ResolveConf(directive.Args[0]);
        try
        {
            string text = File.ReadAllText(path);
            const string begin = "-----BEGIN CERTIFICATE-----";
            const string end = "-----END CERTIFICATE-----";
            if (!text.Contains(begin, StringComparison.Ordinal))
            {
                return [X509CertificateLoader.LoadCertificateFromFile(path)];
            }

            List<X509Certificate2> certificates = [];
            int offset = 0;
            while (text.IndexOf(begin, offset, StringComparison.Ordinal) is int start && start >= 0)
            {
                int bodyStart = start + begin.Length;
                int finish = text.IndexOf(end, bodyStart, StringComparison.Ordinal);
                if (finish < 0)
                {
                    throw new CryptographicException("incomplete PEM certificate");
                }

                string base64 = new string(text[bodyStart..finish].Where(c => !char.IsWhiteSpace(c)).ToArray());
                certificates.Add(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(base64)));
                offset = finish + end.Length;
            }

            return certificates.Count > 0 ? [.. certificates] : throw new CryptographicException("no certificate found");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException)
        {
            throw new ConfigException($"cannot load \"{directive.Name}\" \"{path}\" ({ex.Message})", directive);
        }
    }

    private static X509Certificate2 LoadCertificate(Directive d, string certPath, string keyPath, string[] passwords)
    {
        try
        {
            X509Certificate2? cert = null;
            if (passwords.Length > 0)
            {
                foreach (string pw in passwords)
                {
                    try
                    {
                        cert = X509Certificate2.CreateFromEncryptedPemFile(certPath, pw, keyPath);
                        break;
                    }
                    catch (CryptographicException)
                    {
                    }
                }
            }

            cert ??= X509Certificate2.CreateFromPemFile(certPath, keyPath);
            if (OperatingSystem.IsWindows())
            {
                using X509Certificate2 ephemeral = cert;
                return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);
            }

            return cert;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ConfigException($"cannot load certificate \"{certPath}\" with key \"{keyPath}\": {ex.Message}", d);
        }
    }
}
