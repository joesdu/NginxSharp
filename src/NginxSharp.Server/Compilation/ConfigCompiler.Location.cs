using System.Net;
using System.Text.RegularExpressions;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Logging;
using NginxSharp.Server.Model;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Modules.Proxy;
using NginxSharp.Server.Modules.Rewrite;
using NginxSharp.Server.Modules.StaticFiles;
using NginxSharp.Server.Routing;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private static readonly string[] DefaultCharsetTypes = ["text/html", "text/xml", "text/plain", "text/vnd.wap.wml", "application/javascript", "application/rss+xml"];

    private static readonly HashSet<string> HttpMethods =
    [
with(StringComparer.Ordinal),         "GET", "HEAD", "POST", "PUT", "DELETE", "MKCOL", "COPY", "MOVE", "OPTIONS", "PROPFIND", "PROPPATCH", "LOCK", "UNLOCK", "PATCH",
    ];

    private static (LocationKind Kind, string Pattern) ParseLocationArgs(Directive d)
    {
        if (d.Args.Count == 2)
        {
            LocationKind kind = d.Args[0] switch
            {
                "=" => LocationKind.Exact,
                "~" => LocationKind.Regex,
                "~*" => LocationKind.RegexCaseless,
                "^~" => LocationKind.PrefixNoRegex,
                _ => throw new ConfigException($"invalid location modifier \"{d.Args[0]}\"", d),
            };
            return (kind, d.Args[1]);
        }

        string arg = d.Args[0];
        if (arg.StartsWith('@'))
        {
            return (LocationKind.Named, arg);
        }

        if (arg.StartsWith("^~", StringComparison.Ordinal) && arg.Length > 2)
        {
            return (LocationKind.PrefixNoRegex, arg[2..]);
        }

        if (arg.StartsWith("~*", StringComparison.Ordinal) && arg.Length > 2)
        {
            return (LocationKind.RegexCaseless, arg[2..]);
        }

        if (arg.StartsWith('~') && arg.Length > 1)
        {
            return (LocationKind.Regex, arg[1..]);
        }

        if (arg.StartsWith('=') && arg.Length > 1)
        {
            return (LocationKind.Exact, arg[1..]);
        }

        return (LocationKind.Prefix, arg);
    }

    private LocationConfig CompileLocation(Directive d, Scope parentScope, LocationConfig? parent, ServerConfig server)
    {
        (LocationKind kind, string? pattern) = ParseLocationArgs(d);
        if (parent is not null)
        {
            if (parent.Kind == LocationKind.Exact)
            {
                throw new ConfigException($"location \"{pattern}\" cannot be inside the exact location \"{parent.Pattern}\"", d);
            }

            if (parent.Kind == LocationKind.Named || kind == LocationKind.Named)
            {
                throw new ConfigException($"named location \"{(kind == LocationKind.Named ? pattern : parent.Pattern)}\" can be on the server level only", d);
            }

            if (kind is LocationKind.Prefix or LocationKind.PrefixNoRegex or LocationKind.Exact && !parent.IsRegex &&
                !pattern.StartsWith(parent.Pattern, _caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new ConfigException($"location \"{pattern}\" is outside location \"{parent.Pattern}\"", d);
            }
        }

        PcreRegex? regex = kind is LocationKind.Regex or LocationKind.RegexCaseless
            ? NginxRegex.Create(pattern, kind == LocationKind.RegexCaseless || _caseInsensitive, d)
            : null;
        Scope scope = parentScope.Child(d.Block!);
        LocationConfig loc = BuildLocation(kind, pattern, regex, scope, d.Block!, server);
        loc.Rewrite = RewriteProgram.Compile(d.Block!, _variables, ifDirective => CompileIfLocation(ifDirective, scope, loc, server));

        List<LocationConfig> nested = [];
        foreach (Directive child in d.Block!.All("location"))
        {
            nested.Add(CompileLocation(child, scope, loc, server));
        }

        if (nested.Count > 0)
        {
            CheckDuplicates(nested, d);
            loc.Nested = new LocationTree(nested, _caseInsensitive);
        }

        return loc;
    }

    /// <summary>An <c>if</c> block inside a location becomes an anonymous location when it holds non-rewrite directives.</summary>
    private LocationConfig? CompileIfLocation(Directive ifDirective, Scope locationScope, LocationConfig parent, ServerConfig server)
    {
        ConfigBlock block = ifDirective.Block!;
        if (block.Directives.All(x => RewriteProgram.IsRewriteDirective(x.Name)))
        {
            return null;
        }

        LocationConfig loc = BuildLocation(LocationKind.If, parent.Pattern, parent.Regex, locationScope.Child(block), block, server, parent);
        return loc;
    }

    private LocationConfig BuildLocation(LocationKind kind, string pattern, PcreRegex? regex, Scope scope, ConfigBlock own, ServerConfig server, LocationConfig? ifParent = null)
    {
        (ComplexValue? root, ComplexValue? alias) = ResolveRoot(scope, own);
        LocationKind effectiveKind = ifParent?.Kind ?? kind;
        TryFilesRule? tryFiles = own.Last("try_files") is { } tf ? ParseTryFiles(tf) : null;
        if (tryFiles is null && ifParent is not null)
        {
            tryFiles = ifParent.TryFiles;
        }

        var loc = new LocationConfig
        {
            Kind = kind,
            Pattern = pattern,
            Regex = regex,
            Server = server,
            Root = root ?? ComplexValue.Literal("html"),
            Alias = alias,
            HasRegexAlias = alias is not null && effectiveKind is LocationKind.Regex or LocationKind.RegexCaseless,
            Index = [.. (scope.GetAll("index") is { Count: > 0 } idx ? idx.SelectMany(i => i.Args) : ["index.html"]).Select(i => ComplexValue.Parse(i, _variables))],
            TryFiles = tryFiles,
            Autoindex = scope.Flag("autoindex", false),
            AutoindexExactSize = scope.Flag("autoindex_exact_size", true),
            AutoindexLocaltime = scope.Flag("autoindex_localtime", false),
            AutoindexFormat = scope.String("autoindex_format") ?? "html",
            ErrorPages = ParseErrorPages(scope),
            RecursiveErrorPages = scope.Flag("recursive_error_pages", false),
            Internal = own.First("internal") is not null || (ifParent?.Internal ?? false),
            StubStatus = ParseStubStatus(scope),
            PrometheusMetrics = own.First("prometheus_metrics") is not null || ifParent?.PrometheusMetrics == true,
            Types = ResolveTypes(scope),
            DefaultType = scope.String("default_type") ?? "text/plain",
            ClientMaxBodySize = scope.Get("client_max_body_size") is { } cmbs ? NginxValues.ParseSize(cmbs) : 1024 * 1024,
            RateLimit = CompileRateLimit(scope),
            ConnectionLimit = CompileConnectionLimit(scope),
            LimitRate = ParseLimitRate(scope, "limit_rate"),
            LimitRateAfter = ParseLimitRate(scope, "limit_rate_after"),
            RealIp = Modules.RealIp.RealIpSettings.Compile(scope),
            AccessRules = ParseAccessRules(scope.GetAll("allow", "deny")),
            AuthBasic = ParseAuthBasic(scope),
            SatisfyAny = scope.Get("satisfy") is { } sat && (sat.Args[0] switch { "any" => true, "all" => false, _ => throw ConfigException.InvalidValue(sat, sat.Args[0]) }),
            LimitExcept = own.Last("limit_except") is { } le ? ParseLimitExcept(le, scope) : ifParent?.LimitExcept,
            AddHeaders = [.. scope.GetAll("add_header").Select(h => new HeaderRule(h.Args[0], ComplexValue.Parse(h.Args[1], _variables), h.Args.Count == 3 && (h.Args[2] == "always" ? true : throw ConfigException.InvalidValue(h, h.Args[2]))))],
            Expires = scope.Get("expires") is { } ex ? ParseExpires(ex) : null,
            Gzip = ParseGzip(scope),
            ResponseFilters = ParseResponseFilters(scope),
            AccessLogs = ParseAccessLogs(scope),
            Proxy = ParseProxy(scope, own, effectiveKind, ifParent?.Pattern ?? pattern, ifParent),
            Grpc = ParseGrpc(scope, own, effectiveKind, ifParent?.Pattern ?? pattern, ifParent),
            Cgi = ParseCgi(scope, own, ifParent),
            ProxyCache = ParseProxyCache(scope, $"{string.Join(' ', server.Names)}|{string.Join(' ', server.Listens.Select(l => l.Key))}|{kind}|{pattern}"),
            ServerTokens = scope.String("server_tokens") ?? "on",
            Etag = scope.Flag("etag", true),
            IfModifiedSince = scope.String("if_modified_since") switch
            {
                null or "exact" => IfModifiedSinceMode.Exact,
                "before" => IfModifiedSinceMode.Before,
                "off" => IfModifiedSinceMode.Off,
                var v => throw ConfigException.InvalidValue(scope.Get("if_modified_since")!, v),
            },
            Charset = scope.String("charset") is { } cs && cs != "off" ? cs : null,
            CharsetTypes = new HashSet<string>(scope.GetAll("charset_types") is { Count: > 0 } ct ? ct.SelectMany(c => c.Args) : DefaultCharsetTypes, StringComparer.OrdinalIgnoreCase),
            LogNotFound = scope.Flag("log_not_found", true),
            AbsoluteRedirect = scope.Flag("absolute_redirect", true),
            PortInRedirect = scope.Flag("port_in_redirect", true),
            ServerNameInRedirect = scope.Flag("server_name_in_redirect", false),
            ChunkedTransferEncoding = scope.Flag("chunked_transfer_encoding", true),
            SendTimeout = scope.Get("send_timeout") is { } st ? NginxValues.ParseTime(st) : TimeSpan.FromSeconds(60),
        };
        if (loc.Cgi is not null && (loc.Proxy is not null || loc.Grpc is not null || loc.StubStatus || loc.PrometheusMetrics))
        {
            throw new ConfigException("CGI conflicts with another content handler", scope.Get(loc.Cgi.Protocol + "_pass")!);
        }

        if (loc.PrometheusMetrics && (loc.StubStatus || loc.Proxy is not null || loc.Grpc is not null))
        {
            throw new ConfigException("\"prometheus_metrics\" conflicts with another content handler", scope.Get("prometheus_metrics")!);
        }

        return loc;
    }

    private (ComplexValue? Root, ComplexValue? Alias) ResolveRoot(Scope scope, ConfigBlock own)
    {
        if (own.Last("root") is { } r && own.Last("alias") is { } a)
        {
            throw new ConfigException($"\"alias\" directive is duplicate, \"root\" directive was specified earlier", a.Location.Line > r.Location.Line ? a : r);
        }

        for (Scope? s = scope; s is not null; s = s.Parent)
        {
            if (s.Block.Last("alias") is { } alias)
            {
                return (null, ComplexValue.Parse(alias.Args[0], _variables));
            }

            if (s.Block.Last("root") is { } root)
            {
                return (ComplexValue.Parse(root.Args[0], _variables), null);
            }
        }

        return (null, null);
    }

    private MimeTypes ResolveTypes(Scope scope)
    {
        for (Scope? s = scope; s is not null; s = s.Parent)
        {
            var blocks = s.Block.All("types").ToList();
            if (blocks.Count == 0)
            {
                continue;
            }

            if (!_mimeCache.TryGetValue(blocks[0], out MimeTypes? types))
            {
                types = MimeTypes.Parse(new ConfigBlock([.. blocks.SelectMany(b => b.Block!.Directives)]));
                _mimeCache[blocks[0]] = types;
            }

            return types;
        }

        return MimeTypes.Default;
    }

    private TryFilesRule ParseTryFiles(Directive d)
    {
        ComplexValue[] candidates = d.Args.Take(d.Args.Count - 1).Select(a => ComplexValue.Parse(a, _variables)).ToArray();
        string last = d.Args[^1];
        int? status = null;
        string? named = null;
        if (last.StartsWith('=') && last.Length > 1)
        {
            status = NginxValues.ParseStatus(d, last[1..]);
        }
        else if (last.StartsWith('@'))
        {
            named = last;
        }

        return new TryFilesRule(candidates, ComplexValue.Parse(last, _variables), status, named);
    }

    private Dictionary<int, ErrorPage> ParseErrorPages(Scope scope)
    {
        var result = new Dictionary<int, ErrorPage>();
        foreach (Directive d in scope.GetAll("error_page"))
        {
            var args = d.Args.ToList();
            var uri = ComplexValue.Parse(args[^1], _variables);
            args.RemoveAt(args.Count - 1);
            int? overrideStatus = null;
            bool useResponse = false;
            if (args.Count > 0 && args[^1].StartsWith('='))
            {
                string o = args[^1];
                args.RemoveAt(args.Count - 1);
                if (o == "=")
                {
                    useResponse = true;
                }
                else
                {
                    overrideStatus = NginxValues.ParseStatus(d, o[1..]);
                }
            }

            if (args.Count == 0)
            {
                throw ConfigException.InvalidArgs(d);
            }

            foreach (string? code in args)
            {
                int status = NginxValues.ParseStatus(d, code);
                if (status is < 300 or > 599)
                {
                    throw new ConfigException($"value \"{code}\" must be between 300 and 599", d);
                }

                result[status] = new ErrorPage(uri, overrideStatus, useResponse);
            }
        }

        return result;
    }

    private static AccessRule[] ParseAccessRules(IReadOnlyList<Directive> directives)
    {
        List<AccessRule> rules = [];
        foreach (Directive d in directives)
        {
            bool allow = d.Name == "allow";
            string value = d.Args[0];
            if (value == "all")
            {
                rules.Add(new AccessRule(allow, null, false));
            }
            else if (value == "unix:")
            {
                rules.Add(new AccessRule(allow, null, true));
            }
            else if (IPNetwork.TryParse(value, out IPNetwork network))
            {
                rules.Add(new AccessRule(allow, network, false));
            }
            else if (IPAddress.TryParse(value, out IPAddress? ip))
            {
                rules.Add(new AccessRule(allow, new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128), false));
            }
            else if (value.Contains('/', StringComparison.Ordinal) && IpLiteral.TryParseLooseNetwork(value, out IPNetwork loose))
            {
                rules.Add(new AccessRule(allow, loose, false));
            }
            else
            {
                throw new ConfigException($"invalid parameter \"{value}\"", d);
            }
        }

        return [.. rules];
    }

    private AuthBasicSettings? ParseAuthBasic(Scope scope)
    {
        Directive? realm = scope.Get("auth_basic");
        if (realm is null || realm.Args[0] == "off")
        {
            return null;
        }

        Directive? file = scope.Get("auth_basic_user_file");
        return new AuthBasicSettings(ComplexValue.Parse(realm.Args[0], _variables), file is null ? null : _paths.ResolveConf(file.Args[0]));
    }

    private LimitExceptRule ParseLimitExcept(Directive d, Scope locationScope)
    {
        var methods = new HashSet<string>(StringComparer.Ordinal);
        foreach (string m in d.Args)
        {
            if (!HttpMethods.Contains(m))
            {
                throw new ConfigException($"invalid method \"{m}\"", d);
            }

            _ = methods.Add(m);
        }

        Scope scope = locationScope.Child(d.Block!);
        ConfigBlock own = d.Block!;
        AccessRule[] rules = ParseAccessRules([.. own.Directives.Where(x => x.Name is "allow" or "deny")]);
        AuthBasicSettings? auth = own.Last("auth_basic") is not null ? ParseAuthBasic(scope) ?? new AuthBasicSettings(null, null) : null;
        return new LimitExceptRule(methods, rules, auth);
    }

    private static bool ParseStubStatus(Scope scope)
    {
        if (scope.Get("stub_status") is not { } directive)
        {
            return false;
        }

        return directive.Args.Count == 0 ? true : directive.Args[0] == "on" ? true : throw ConfigException.InvalidValue(directive, directive.Args[0]);
    }

    private static ExpiresRule ParseExpires(Directive d)
    {
        var args = d.Args.ToList();
        bool modified = false;
        if (args[0] == "modified")
        {
            modified = true;
            args.RemoveAt(0);
            if (args.Count == 0)
            {
                throw ConfigException.InvalidArgs(d);
            }
        }

        string value = args[0];
        switch (value)
        {
            case "off":
                return new ExpiresRule(ExpiresKind.Off, TimeSpan.Zero);
            case "epoch":
                return new ExpiresRule(ExpiresKind.Epoch, TimeSpan.Zero);
            case "max":
                return new ExpiresRule(ExpiresKind.Max, TimeSpan.Zero);
        }

        if (value.StartsWith('@'))
        {
            return NginxValues.TryParseTime(value[1..], out TimeSpan at) && at < TimeSpan.FromDays(1)
                ? new ExpiresRule(ExpiresKind.Daily, at)
                : throw ConfigException.InvalidValue(d, value);
        }

        bool negative = value.StartsWith('-');
        string text = value.TrimStart('-', '+');
        if (!NginxValues.TryParseTime(text, out TimeSpan time))
        {
            throw ConfigException.InvalidValue(d, value);
        }

        return new ExpiresRule(modified ? ExpiresKind.Modified : ExpiresKind.Access, negative ? -time : time);
    }

    private ResponseFilterSettings ParseResponseFilters(Scope scope)
    {
        IReadOnlyList<Directive> rules = scope.GetAll("sub_filter");
        if (rules.Count > ResponseBodyFilter.MaxRules)
        {
            throw new ConfigException($"too many \"sub_filter\" directives (maximum {ResponseBodyFilter.MaxRules})", rules[ResponseBodyFilter.MaxRules]);
        }

        SubFilterRule[] filters = rules.Select(d =>
        {
            if (d.Args[0].Length == 0 || d.Args[0].Length > ResponseBodyFilter.MaxRuleTextLength || d.Args[1].Length > ResponseBodyFilter.MaxRuleTextLength)
            {
                throw new ConfigException($"\"sub_filter\" arguments must be no more than {ResponseBodyFilter.MaxRuleTextLength} characters", d);
            }

            return new SubFilterRule(ComplexValue.Parse(d.Args[0], _variables), ComplexValue.Parse(d.Args[1], _variables));
        }).ToArray();

        IReadOnlyList<Directive> typeDirectives = scope.GetAll("sub_filter_types");
        IEnumerable<string> types = typeDirectives.Count == 0 ? ["text/html"] : typeDirectives.SelectMany(d => d.Args);
        string[] typeArray = types.ToArray();
        if (typeArray.Length > ResponseBodyFilter.MaxTypes)
        {
            throw new ConfigException($"too many \"sub_filter_types\" values (maximum {ResponseBodyFilter.MaxTypes})", typeDirectives[0]);
        }

        var typeSet = new HashSet<string>(typeArray.Select(t => t.ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
        return new ResponseFilterSettings(filters, scope.Flag("sub_filter_once", true), typeSet, typeSet.Contains("*"), scope.Flag("ssi", false));
    }

    private GzipSettings ParseGzip(Scope scope)
    {
        if (!scope.Flag("gzip", false))
        {
            return GzipSettings.Disabled;
        }

        var types = scope.GetAll("gzip_types").SelectMany(d => d.Args).ToList();
        Regex? disable = null;
        bool msie6 = false;
        var disableArgs = scope.GetAll("gzip_disable").SelectMany(d => d.Args).ToList();
        var patterns = disableArgs.Where(a => a != "msie6").ToList();
        msie6 = disableArgs.Contains("msie6");
        if (patterns.Count > 0)
        {
            disable = NginxRegex.Create(string.Join('|', patterns.Select(p => $"(?:{p})")), true, scope.Get("gzip_disable"));
        }

        return new GzipSettings(
            Enabled: true,
            Types: new HashSet<string>(types.Where(t => t != "*"), StringComparer.OrdinalIgnoreCase),
            AllTypes: types.Contains("*"),
            MinLength: scope.Get("gzip_min_length") is { } ml ? NginxValues.ParseSize(ml) : 20,
            Level: scope.Get("gzip_comp_level") is { } cl ? NginxValues.ParseInt(cl) : 1,
            Vary: scope.Flag("gzip_vary", false),
            Proxied: new HashSet<string>(scope.GetAll("gzip_proxied") is { Count: > 0 } gp ? gp.SelectMany(d => d.Args) : ["off"], StringComparer.Ordinal),
            Disable: disable,
            DisableMsie6: msie6,
            RequireHttp11: (scope.String("gzip_http_version") ?? "1.1") == "1.1");
    }

    private AccessLogTarget[] ParseAccessLogs(Scope scope)
    {
        IReadOnlyList<Directive> directives = scope.GetAll("access_log");
        if (directives.Count == 0)
        {
            string path = _paths.Resolve("logs/access.log");
            return [new AccessLogTarget(_accessLogs.Get(path, TimeSpan.FromSeconds(1)), _logFormats["combined"], null)];
        }

        List<AccessLogTarget> targets = [];
        foreach (Directive d in directives)
        {
            if (d.Args[0] == "off")
            {
                if (d.Args.Count > 1)
                {
                    throw ConfigException.InvalidArgs(d);
                }

                continue;
            }

            if (d.Args[0].StartsWith("syslog:", StringComparison.Ordinal))
            {
                Warn("syslog logging is not supported, access_log ignored", d);
                continue;
            }

            bool hasFormat = d.Args.Count > 1 && !d.Args[1].Contains('=', StringComparison.Ordinal);
            string formatName = hasFormat ? d.Args[1] : "combined";
            if (!_logFormats.TryGetValue(formatName, out LogFormat? format))
            {
                throw new ConfigException($"unknown log format \"{formatName}\"", d);
            }

            var flush = TimeSpan.FromSeconds(1);
            ComplexValue? condition = null;
            foreach (string? arg in d.Args.Skip(hasFormat ? 2 : 1))
            {
                if (arg.StartsWith("flush=", StringComparison.Ordinal) && NginxValues.TryParseTime(arg[6..], out TimeSpan f))
                {
                    flush = f;
                }
                else if (arg.StartsWith("if=", StringComparison.Ordinal))
                {
                    condition = ComplexValue.Parse(arg[3..], _variables);
                }
                else if (arg.StartsWith("buffer=", StringComparison.Ordinal) || arg == "gzip" || arg.StartsWith("gzip=", StringComparison.Ordinal))
                {
                }
                else
                {
                    throw new ConfigException($"invalid parameter \"{arg}\"", d);
                }
            }

            string path = _paths.Resolve(d.Args[0]);
            targets.Add(new AccessLogTarget(_accessLogs.Get(path, flush), format, condition));
        }

        return [.. targets];
    }

    private ProxySettings? ParseProxy(Scope scope, ConfigBlock own, LocationKind kind, string pattern, LocationConfig? ifParent)
    {
        (int bufferSize, int maxTempFileSize, string? tempPath) = ParseProxyBuffers(scope);
        Directive? pass = own.Last("proxy_pass");
        if (pass is null)
        {
            return ifParent?.Proxy;
        }

        if (kind == LocationKind.Server)
        {
            throw new ConfigException("\"proxy_pass\" directive is not allowed here", pass);
        }

        var targetValue = ComplexValue.Parse(pass.Args[0], _variables);
        ProxyTarget? target = null;
        if (targetValue.IsConstant)
        {
            (ProxyTarget? parsed, string? error) = _upstreams.Parse(targetValue.Constant!);
            target = parsed ?? throw new ConfigException(error!, pass);
            if (target.Uri is not null && (kind is LocationKind.Regex or LocationKind.RegexCaseless or LocationKind.Named || ifParent is not null))
            {
                throw new ConfigException("\"proxy_pass\" cannot have URI part in location given by regular expression, or inside named location, or inside \"if\" statement, or inside \"limit_except\" block", pass);
            }
        }
        else if (!pass.Args[0].StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !pass.Args[0].StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !pass.Args[0].StartsWith('$'))
        {
            throw new ConfigException($"invalid URL prefix in \"{pass.Args[0]}\"", pass);
        }

        List<(string Name, ComplexValue Value)> headers =
        [
            ("Host", ComplexValue.Parse("$proxy_host", _variables)),
            ("Connection", ComplexValue.Literal("close")),
        ];
        foreach (Directive h in scope.GetAll("proxy_set_header"))
        {
            var value = ComplexValue.Parse(h.Args[1], _variables);
            int existing = headers.FindIndex(x => x.Name.Equals(h.Args[0], StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                headers[existing] = (h.Args[0], value);
            }
            else
            {
                headers.Add((h.Args[0], value));
            }
        }

        Version version = scope.String("proxy_http_version") switch
        {
            null or "1.0" => System.Net.HttpVersion.Version10,
            "1.1" => System.Net.HttpVersion.Version11,
            "2" or "2.0" => System.Net.HttpVersion.Version20,
            var v => throw ConfigException.InvalidValue(scope.Get("proxy_http_version")!, v),
        };

        string prefix = kind is LocationKind.Prefix or LocationKind.PrefixNoRegex or LocationKind.Exact ? pattern : "/";
        return new ProxySettings
        {
            Target = targetValue,
            StaticTarget = target,
            SetHeaders = headers,
            HideHeaders = ProxyHandler.BuildHiddenHeaders(scope.GetAll("proxy_hide_header").Select(d => d.Args[0]), scope.GetAll("proxy_pass_header").Select(d => d.Args[0])),
            HttpVersion = version,
            ConnectTimeout = scope.Get("proxy_connect_timeout") is { } ct ? NginxValues.ParseTime(ct) : TimeSpan.FromSeconds(60),
            ReadTimeout = scope.Get("proxy_read_timeout") is { } rt ? NginxValues.ParseTime(rt) : TimeSpan.FromSeconds(60),
            SendTimeout = scope.Get("proxy_send_timeout") is { } st ? NginxValues.ParseTime(st) : TimeSpan.FromSeconds(60),
            Redirects = ParseProxyRedirects(scope, target, prefix),
            NextUpstream = ParseNextUpstream(scope.Get("proxy_next_upstream")),
            NextUpstreamTries = scope.Get("proxy_next_upstream_tries") is { } tries ? NginxValues.ParseInt(tries) : 0,
            NextUpstreamTimeout = scope.Get("proxy_next_upstream_timeout") is { } nt ? NginxValues.ParseTime(nt) : TimeSpan.Zero,
            InterceptErrors = scope.Flag("proxy_intercept_errors", false),
            PassRequestHeaders = scope.Flag("proxy_pass_request_headers", true),
            PassRequestBody = scope.Flag("proxy_pass_request_body", true),
            Buffering = scope.Flag("proxy_buffering", true),
            RequestBuffering = scope.Flag("proxy_request_buffering", true),
            BufferSize = bufferSize,
            MaxTempFileSize = maxTempFileSize,
            TempPath = tempPath,
            ClientBodyTimeout = scope.Get("client_body_timeout") is { } bt ? NginxValues.ParseTime(bt) : TimeSpan.FromSeconds(60),
            IgnoreClientAbort = scope.Flag("proxy_ignore_client_abort", false),
            SslVerify = scope.Flag("proxy_ssl_verify", false),
            SetBody = scope.Get("proxy_set_body") is { } sb ? ComplexValue.Parse(sb.Args[0], _variables) : null,
            Method = scope.Get("proxy_method") is { } pm ? ComplexValue.Parse(pm.Args[0], _variables) : null,
            LocationKind = kind,
            LocationPrefix = prefix,
        };
    }

    private (int Memory, int MaxFile, string? Path) ParseProxyBuffers(Scope scope)
    {
        // One spool rather than nginx's pool: the nearest scope sets the threshold, with the pool taking precedence.
        int memory = ProxySettings.MemoryLimit;
        int? poolSize = null;
        foreach (Directive d in scope.GetAll("proxy_buffer_size", "proxy_buffers"))
        {
            bool pool = d.Name == "proxy_buffers";
            int count = pool ? NginxValues.ParseInt(d) : 1;
            long size = NginxValues.ParseSize(d, pool ? 1 : 0);
            if (pool && (count < 2 || !d.Args[0].All(char.IsAsciiDigit)))
            {
                throw ConfigException.InvalidValue(d, d.Args[0]);
            }

            if (size == 0 || size > long.MaxValue / count)
            {
                throw ConfigException.InvalidValue(d, d.Args[^1]);
            }

            int threshold = (int)Math.Min(count * size, ProxySettings.MemoryLimit);
            if (pool)
            {
                poolSize = threshold;
            }
            else
            {
                memory = threshold;
            }
        }

        int maxFile = scope.Get("proxy_max_temp_file_size") is { } limit
            ? (int)Math.Min(NginxValues.ParseSize(limit), ProxySettings.PrefixLimit)
            : ProxySettings.PrefixLimit;
        string? path = null;
        if (scope.Get("proxy_temp_path") is { } temp)
        {
            string value = temp.Args[0];
            if (string.IsNullOrWhiteSpace(value) || value.Contains('$') || value.Any(char.IsControl))
            {
                throw ConfigException.InvalidValue(temp, value);
            }

            try
            {
                path = _paths.Resolve(value);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw ConfigException.InvalidValue(temp, value);
            }
        }

        return (poolSize ?? memory, maxFile, path);
    }

    private List<ProxyRedirectRule>? ParseProxyRedirects(Scope scope, ProxyTarget? target, string locationPrefix)
    {
        IReadOnlyList<Directive> directives = scope.GetAll("proxy_redirect");
        ProxyRedirectRule? defaultRule = target is null ? null : new ProxyRedirectRule(null, null, ComplexValue.Literal(target.Uri is null ? "/" : locationPrefix));
        if (directives.Count == 0)
        {
            return defaultRule is null ? [] : [defaultRule];
        }

        List<ProxyRedirectRule> rules = [];
        foreach (Directive d in directives)
        {
            switch (d.Args[0])
            {
                case "off" when d.Args.Count == 1:
                    return null;
                case "default" when d.Args.Count == 1:
                    if (defaultRule is null)
                    {
                        throw new ConfigException("\"proxy_redirect default\" cannot be used with \"proxy_pass\" directive with variables", d);
                    }

                    rules.Add(defaultRule);
                    break;
                default:
                    if (d.Args.Count != 2)
                    {
                        throw ConfigException.InvalidArgs(d);
                    }

                    string redirect = d.Args[0];
                    var replacement = ComplexValue.Parse(d.Args[1], _variables);
                    if (redirect.StartsWith('~'))
                    {
                        bool caseless = redirect.StartsWith("~*", StringComparison.Ordinal);
                        rules.Add(new ProxyRedirectRule(null, NginxRegex.Create(redirect[(caseless ? 2 : 1)..], caseless, d), replacement));
                    }
                    else
                    {
                        rules.Add(new ProxyRedirectRule(ComplexValue.Parse(redirect, _variables), null, replacement));
                    }

                    break;
            }
        }

        return rules;
    }

    private static NextUpstreamConditions ParseNextUpstream(Directive? d)
    {
        if (d is null)
        {
            return NextUpstreamConditions.Error | NextUpstreamConditions.Timeout;
        }

        NextUpstreamConditions result = NextUpstreamConditions.Off;
        foreach (string arg in d.Args)
        {
            result |= arg switch
            {
                "off" => NextUpstreamConditions.Off,
                "error" => NextUpstreamConditions.Error,
                "timeout" => NextUpstreamConditions.Timeout,
                "invalid_header" => NextUpstreamConditions.InvalidHeader,
                "http_500" => NextUpstreamConditions.Http500,
                "http_502" => NextUpstreamConditions.Http502,
                "http_503" => NextUpstreamConditions.Http503,
                "http_504" => NextUpstreamConditions.Http504,
                "http_403" => NextUpstreamConditions.Http403,
                "http_404" => NextUpstreamConditions.Http404,
                "http_429" => NextUpstreamConditions.Http429,
                "non_idempotent" => NextUpstreamConditions.NonIdempotent,
                "updating" => NextUpstreamConditions.Off,
                _ => throw new ConfigException($"invalid value \"{arg}\"", d),
            };
        }

        return d.Args.Contains("off") ? NextUpstreamConditions.Off : result;
    }
}
