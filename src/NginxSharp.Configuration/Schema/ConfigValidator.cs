using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Configuration.Schema;

/// <summary>Checks directive names, contexts and argument counts the way nginx does at startup.</summary>
public static class ConfigValidator
{
    public static void Validate(ConfigBlock root, List<ConfigDiagnostic> diagnostics) => ValidateBlock(root, DirectiveContext.Main, diagnostics);

    private static bool CannotBeSafelyIgnored(string name) =>
        name.StartsWith("proxy_cache", StringComparison.Ordinal) ||
        name.StartsWith("limit_conn", StringComparison.Ordinal) ||
        name is "proxy_no_cache" or
            "ssl_client_certificate" or "ssl_trusted_certificate" or "ssl_verify_client" or "ssl_verify_depth" or
            "auth_request" or "auth_request_set" or "secure_link" or "secure_link_md5" or
            "scgi_pass" or
            "stub_status" or "mirror" or "http3" or "quic_retry";

    private static void ValidateBlock(ConfigBlock block, DirectiveContext context, List<ConfigDiagnostic> diagnostics)
    {
        HashSet<string> seen = [];
        foreach (Directive d in block.Directives)
        {
            if (!DirectiveRegistry.TryGet(d.Name, context, out DirectiveSpec? spec))
            {
                throw new ConfigException($"unknown directive \"{d.Name}\"", d);
            }

            if ((spec.Contexts & context) == 0)
            {
                throw new ConfigException($"\"{d.Name}\" directive is not allowed here", d);
            }

            if (spec.IsBlock != d.IsBlock)
            {
                throw new ConfigException(spec.IsBlock ? $"directive \"{d.Name}\" has no opening \"{{\"" : $"directive \"{d.Name}\" is not terminated by \";\"", d);
            }

            if (d.Args.Count < spec.MinArgs || d.Args.Count > spec.MaxArgs)
            {
                throw ConfigException.InvalidArgs(d);
            }

            if (spec.IsFlag && d.Args[0] is not ("on" or "off"))
            {
                throw new ConfigException($"invalid value \"{d.Args[0]}\" in \"{d.Name}\" directive, it must be \"on\" or \"off\"", d);
            }

            if (d.Name == "server_tokens" && d.Args[0].Any(c => c is < ' ' or > '~'))
            {
                throw new ConfigException("\"server_tokens\" must contain only printable ASCII characters", d);
            }

            if (!spec.Repeatable && !seen.Add(d.Name))
            {
                throw ConfigException.Duplicate(d);
            }

            if (spec.Support == DirectiveSupport.Unsupported)
            {
                if (CannotBeSafelyIgnored(d.Name))
                {
                    throw new ConfigException($"\"{d.Name}\" directive is not supported and cannot be safely ignored", d);
                }

                diagnostics.Add(new ConfigDiagnostic(DiagnosticLevel.Warn, $"\"{d.Name}\" directive is not supported by NginxSharp yet and is ignored", d.Location));
            }

            if (d.Block is null || spec.Raw)
            {
                continue;
            }

            DirectiveContext child = d.Name switch
            {
                "events" => DirectiveContext.Events,
                "http" => DirectiveContext.Http,
                "stream" => DirectiveContext.Stream,
                "mail" => DirectiveContext.Mail,
                "server" when context == DirectiveContext.Mail => DirectiveContext.MailServer,
                "server" when context == DirectiveContext.Stream => DirectiveContext.StreamServer,
                "server" => DirectiveContext.Server,
                "location" => DirectiveContext.Location,
                "upstream" when context == DirectiveContext.Stream => DirectiveContext.StreamUpstream,
                "upstream" => DirectiveContext.Upstream,
                "limit_except" => DirectiveContext.LimitExcept,
                "if" when context == DirectiveContext.Server => DirectiveContext.ServerIf,
                "if" => DirectiveContext.LocationIf,
                _ => DirectiveContext.None,
            };

            if (child == DirectiveContext.None)
            {
                continue;
            }

            ValidateBlock(d.Block, child, diagnostics);
        }
    }
}
