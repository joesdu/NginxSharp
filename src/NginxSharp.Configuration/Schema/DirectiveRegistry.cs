using System.Diagnostics.CodeAnalysis;

namespace NginxSharp.Configuration.Schema;

[Flags]
public enum DirectiveContext
{
    None = 0,
    Main = 1 << 0,
    Events = 1 << 1,
    Http = 1 << 2,
    Server = 1 << 3,
    Location = 1 << 4,
    ServerIf = 1 << 5,
    LocationIf = 1 << 6,
    Upstream = 1 << 7,
    LimitExcept = 1 << 8,
    Mail = 1 << 9,
    MailServer = 1 << 10,
    Stream = 1 << 11,
    StreamServer = 1 << 12,
    StreamUpstream = 1 << 13,
    Any = int.MaxValue,
}

public enum DirectiveSupport
{
    /// <summary>Fully implemented.</summary>
    Implemented,

    /// <summary>Accepted for compatibility; has no effect (e.g. <c>worker_processes</c>).</summary>
    NoOp,

    /// <summary>Recognized nginx directive that is not implemented yet; a warning is emitted and it is ignored.</summary>
    Unsupported,
}

/// <param name="Raw">The block body is not made of directives (<c>map</c>, <c>types</c>, ...).</param>
/// <param name="Repeatable">May appear more than once in the same block.</param>
public sealed record DirectiveSpec(
    string Name,
    DirectiveContext Contexts,
    int MinArgs,
    int MaxArgs,
    bool IsBlock = false,
    bool IsFlag = false,
    bool Raw = false,
    bool Repeatable = false,
    DirectiveSupport Support = DirectiveSupport.Implemented);

/// <summary>Known nginx directives with their contexts and argument shapes.</summary>
public static class DirectiveRegistry
{
    private const int More = int.MaxValue;

    private const DirectiveContext M = DirectiveContext.Main;
    private const DirectiveContext E = DirectiveContext.Events;
    private const DirectiveContext H = DirectiveContext.Http;
    private const DirectiveContext S = DirectiveContext.Server;
    private const DirectiveContext L = DirectiveContext.Location;
    private const DirectiveContext SIF = DirectiveContext.ServerIf;
    private const DirectiveContext LIF = DirectiveContext.LocationIf;
    private const DirectiveContext U = DirectiveContext.Upstream;
    private const DirectiveContext LMT = DirectiveContext.LimitExcept;
    private const DirectiveContext ST = DirectiveContext.Stream;
    private const DirectiveContext STS = DirectiveContext.StreamServer;
    private const DirectiveContext HSL = H | S | L;

    private static readonly Dictionary<string, List<DirectiveSpec>> Specs = Build();

    public static IEnumerable<DirectiveSpec> All => Specs.Values.SelectMany(s => s);

    /// <summary>Finds the spec of <paramref name="name"/> valid in <paramref name="context"/>, or any spec of that name.</summary>
    public static bool TryGet(string name, DirectiveContext context, [NotNullWhen(true)] out DirectiveSpec? spec)
    {
        spec = null;
        if (!Specs.TryGetValue(name, out List<DirectiveSpec>? list))
        {
            return false;
        }

        spec = list.Find(s => (s.Contexts & context) != 0) ?? list[0];
        return true;
    }

    private static Dictionary<string, List<DirectiveSpec>> Build()
    {
        var d = new Dictionary<string, List<DirectiveSpec>>(StringComparer.Ordinal);

        void Put(DirectiveSpec spec)
        {
            if (!d.TryGetValue(spec.Name, out List<DirectiveSpec>? list))
            {
                d[spec.Name] = list = [];
            }

            list.Add(spec);
        }

        void Add(string name, DirectiveContext ctx, int min, int max, bool repeat = false, DirectiveSupport support = DirectiveSupport.Implemented) =>
            Put(new DirectiveSpec(name, ctx, min, max, Repeatable: repeat, Support: support));
        void Flag(string name, DirectiveContext ctx, DirectiveSupport support = DirectiveSupport.Implemented) =>
            Put(new DirectiveSpec(name, ctx, 1, 1, IsFlag: true, Support: support));
        void Block(string name, DirectiveContext ctx, int min, int max, bool raw = false, DirectiveSupport support = DirectiveSupport.Implemented) =>
            Put(new DirectiveSpec(name, ctx, min, max, IsBlock: true, Raw: raw, Repeatable: true, Support: support));
        void NoOp(string name, DirectiveContext ctx, int min, int max, bool repeat = false) => Add(name, ctx, min, max, repeat, DirectiveSupport.NoOp);
        void NoOpFlag(string name, DirectiveContext ctx) => Flag(name, ctx, DirectiveSupport.NoOp);
        void Unsupported(string name, DirectiveContext ctx, int min, int max) => Add(name, ctx, min, max, true, DirectiveSupport.Unsupported);
        void UnsupportedFlag(string name, DirectiveContext ctx) => Flag(name, ctx, DirectiveSupport.Unsupported);

        // core / main
        Add("include", DirectiveContext.Any, 1, 1, repeat: true);
        Add("error_log", M | HSL, 1, More, repeat: true);
        Add("pid", M, 1, 1);
        NoOp("user", M, 1, 2);
        NoOp("worker_processes", M, 1, 1);
        NoOp("worker_rlimit_nofile", M, 1, 1);
        NoOp("worker_cpu_affinity", M, 1, More);
        NoOp("worker_priority", M, 1, 1);
        NoOp("worker_shutdown_timeout", M, 1, 1);
        NoOp("timer_resolution", M, 1, 1);
        NoOp("lock_file", M, 1, 1);
        NoOp("env", M, 1, 1, repeat: true);
        NoOp("working_directory", M, 1, 1);
        NoOp("thread_pool", M, 1, 3, repeat: true);
        NoOpFlag("daemon", M);
        NoOpFlag("master_process", M);
        NoOpFlag("pcre_jit", M);
        Unsupported("load_module", M, 1, 1);
        Block("events", M, 0, 0);
        Block("http", M, 0, 0);
        Block("stream", M, 0, 0);
        Block("server", ST, 0, 0);
        Add("listen", STS, 1, 3, repeat: true);
        Add("proxy_pass", STS, 1, 1);
        const DirectiveContext streamAny = ST | STS;
        Add("ssl_certificate", streamAny, 1, 1, repeat: true);
        Add("ssl_certificate_key", streamAny, 1, 1, repeat: true);
        Add("ssl_password_file", streamAny, 1, 1);
        Add("ssl_protocols", streamAny, 1, More);
        Add("ssl_ciphers", streamAny, 1, 1);
        Flag("ssl_prefer_server_ciphers", streamAny);
        Add("ssl_session_cache", streamAny, 1, 2);
        Add("ssl_session_timeout", streamAny, 1, 1);
        Flag("ssl_session_tickets", streamAny);
        Add("ssl_handshake_timeout", streamAny, 1, 1);
        Add("ssl_client_certificate", streamAny, 1, 1);
        Add("ssl_verify_client", streamAny, 1, 1);
        Add("ssl_verify_depth", streamAny, 1, 1);
        Flag("proxy_ssl", streamAny);
        Flag("proxy_ssl_verify", streamAny);
        Add("proxy_ssl_verify_depth", streamAny, 1, 1);
        Flag("proxy_ssl_server_name", streamAny);
        Add("proxy_ssl_name", streamAny, 1, 1);
        Add("proxy_ssl_trusted_certificate", streamAny, 1, 1);
        Add("proxy_ssl_protocols", streamAny, 1, More);
        Add("proxy_ssl_certificate", streamAny, 1, 1);
        Add("proxy_ssl_certificate_key", streamAny, 1, 1);
        const DirectiveContext mailServer = DirectiveContext.MailServer;
        const DirectiveContext mail = DirectiveContext.Mail | mailServer;
        Block("mail", M, 0, 0);
        Block("server", DirectiveContext.Mail, 0, 0);
        Add("listen", mailServer, 1, 2, repeat: true);
        Add("protocol", mailServer, 1, 1);
        Add("server_name", mail, 1, 1);
        Add("auth_http", mail, 1, 1);
        Add("auth_http_timeout", mail, 1, 1);
        Add("timeout", mail, 1, 1);
        Add("proxy_timeout", mail, 1, 1);
        Flag("proxy", mail);
        Flag("proxy_smtp_auth", mail);
        Add("pop3_capabilities", mail, 1, More);
        Add("imap_capabilities", mail, 1, More);
        Add("smtp_capabilities", mail, 1, More);
        Add("ssl_certificate", mail, 1, 1);
        Add("ssl_certificate_key", mail, 1, 1);
        Add("ssl_protocols", mail, 1, More);

        // events
        NoOp("worker_connections", E, 1, 1);
        NoOp("use", E, 1, 1);
        NoOpFlag("multi_accept", E);
        NoOpFlag("accept_mutex", E);
        NoOp("accept_mutex_delay", E, 1, 1);
        NoOp("worker_aio_requests", E, 1, 1);

        // http core
        Block("server", H, 0, 0);
        Block("location", S | L, 1, 2);
        Block("types", HSL, 0, 0, raw: true);
        Block("upstream", H | ST, 1, 1);
        Block("map", H, 2, 2, raw: true);
        Block("geo", H, 1, 2, raw: true);
        Block("split_clients", H, 2, 2, raw: true, support: DirectiveSupport.Unsupported);
        Block("charset_map", H, 2, 2, raw: true, support: DirectiveSupport.Unsupported);
        Block("if", S | L, 1, More);
        Block("limit_except", L, 1, More);

        Add("listen", S, 1, More, repeat: true);
        Add("server_name", S, 1, More, repeat: true);
        Add("root", HSL | LIF, 1, 1);
        Add("alias", L, 1, 1);
        Add("index", HSL, 1, More, repeat: true);
        Add("try_files", S | L, 2, More);
        Add("error_page", HSL | LIF, 2, More, repeat: true);
        Flag("recursive_error_pages", HSL);
        Add("internal", L, 0, 0);
        Add("default_type", HSL, 1, 1);
        Add("client_max_body_size", HSL, 1, 1);
        Add("keepalive_timeout", HSL | U, 1, 2);
        Add("keepalive_requests", HSL | U, 1, 1);
        Add("client_header_timeout", H | S, 1, 1);
        Add("client_body_timeout", HSL, 1, 1);
        Add("send_timeout", HSL, 1, 1);
        Add("server_tokens", HSL, 1, 1);
        Flag("absolute_redirect", HSL);
        Flag("port_in_redirect", HSL);
        Flag("server_name_in_redirect", HSL);
        Flag("log_not_found", HSL);
        Flag("etag", HSL);
        Add("if_modified_since", HSL, 1, 1);
        Flag("merge_slashes", H | S);
        Flag("underscores_in_headers", H | S);
        Flag("ignore_invalid_headers", H | S);
        Flag("chunked_transfer_encoding", HSL);
        Add("charset", HSL | LIF, 1, 1);
        Add("charset_types", HSL, 1, More);
        Add("override_charset", HSL | LIF, 1, 1, support: DirectiveSupport.NoOp);
        Add("source_charset", HSL | LIF, 1, 1, support: DirectiveSupport.NoOp);
        Flag("http2", H | S);
        NoOpFlag("sendfile", HSL | LIF);
        NoOpFlag("tcp_nopush", HSL);
        NoOpFlag("tcp_nodelay", HSL);
        NoOpFlag("reset_timedout_connection", HSL);
        NoOpFlag("log_subrequest", HSL);
        NoOpFlag("msie_padding", HSL);
        NoOpFlag("server_name_in_redirect_compat", HSL);
        NoOp("sendfile_max_chunk", HSL, 1, 1);
        NoOp("client_body_buffer_size", HSL, 1, 1);
        NoOp("client_header_buffer_size", H | S, 1, 1);
        NoOp("large_client_header_buffers", H | S, 2, 2);
        NoOp("client_body_temp_path", HSL, 1, 4);
        NoOp("client_body_in_file_only", HSL, 1, 1);
        NoOp("server_names_hash_bucket_size", H, 1, 1);
        NoOp("server_names_hash_max_size", H, 1, 1);
        NoOp("types_hash_max_size", HSL, 1, 1);
        NoOp("types_hash_bucket_size", HSL, 1, 1);
        NoOp("variables_hash_max_size", H, 1, 1);
        NoOp("variables_hash_bucket_size", H, 1, 1);
        NoOp("map_hash_max_size", H, 1, 1);
        NoOp("map_hash_bucket_size", H, 1, 1);
        NoOp("proxy_headers_hash_max_size", HSL, 1, 1);
        NoOp("proxy_headers_hash_bucket_size", HSL, 1, 1);
        NoOp("output_buffers", HSL, 2, 2);
        NoOp("postpone_output", HSL, 1, 1);
        NoOp("directio", HSL, 1, 1);
        NoOp("aio", HSL, 1, 1);
        NoOp("lingering_close", HSL, 1, 1);
        NoOp("lingering_time", HSL, 1, 1);
        NoOp("lingering_timeout", HSL, 1, 1);
        NoOp("open_file_cache", HSL, 1, 2);
        NoOp("open_file_cache_valid", HSL, 1, 1);
        NoOp("open_file_cache_min_uses", HSL, 1, 1);
        NoOp("open_file_cache_errors", HSL, 1, 1);
        // Used by "server ... resolve" in upstream blocks; other lookups use the system resolver.
        Add("resolver", H | U | ST | DirectiveContext.StreamUpstream, 1, More);
        Add("resolver_timeout", H | U | ST | DirectiveContext.StreamUpstream, 1, 1);
        NoOp("resolver", S | L | STS, 1, More);
        NoOp("resolver_timeout", S | L | STS, 1, 1);
        NoOp("http2_max_concurrent_streams", H | S, 1, 1);
        NoOp("http2_recv_buffer_size", H, 1, 1);
        NoOp("http2_chunk_size", HSL, 1, 1);
        Add("limit_rate", HSL | LIF, 1, 1);
        Add("limit_rate_after", HSL | LIF, 1, 1);

        // rewrite module
        Add("rewrite", S | SIF | L | LIF, 2, 3, repeat: true);
        Add("return", S | SIF | L | LIF, 1, 2, repeat: true);
        Add("set", S | SIF | L | LIF, 2, 2, repeat: true);
        Add("break", S | SIF | L | LIF, 0, 0, repeat: true);
        Flag("rewrite_log", H | S | SIF | L | LIF);
        Flag("uninitialized_variable_warn", H | S | SIF | L | LIF);

        // access / auth
        Add("allow", HSL | LMT, 1, 1, repeat: true);
        Add("deny", HSL | LMT, 1, 1, repeat: true);
        Add("auth_basic", HSL | LMT, 1, 1);
        Add("auth_basic_user_file", HSL | LMT, 1, 1);
        Add("satisfy", HSL, 1, 1);

        // static / autoindex
        Flag("autoindex", HSL);
        Flag("autoindex_exact_size", HSL);
        Flag("autoindex_localtime", HSL);
        Add("autoindex_format", HSL, 1, 1);
        UnsupportedFlag("gzip_static", HSL);

        // headers / expires
        Add("add_header", HSL | LIF, 2, 3, repeat: true);
        Add("expires", HSL | LIF, 1, 2);

        // gzip
        Flag("gzip", HSL | LIF);
        Add("gzip_types", HSL, 1, More);
        Add("gzip_min_length", HSL, 1, 1);
        Add("gzip_comp_level", HSL, 1, 1);
        Flag("gzip_vary", HSL);
        Add("gzip_proxied", HSL, 1, More);
        Add("gzip_disable", HSL, 1, More);
        Add("gzip_http_version", HSL, 1, 1);
        NoOp("gzip_buffers", HSL, 2, 2);

        // response body filters
        Add("sub_filter", HSL, 2, 2, repeat: true);
        Flag("sub_filter_once", HSL);
        Add("sub_filter_types", HSL, 1, More);
        Flag("ssi", HSL | LIF);

        // logging
        Add("log_format", H, 2, More, repeat: true);
        Add("access_log", HSL | LIF | LMT, 1, More, repeat: true);
        NoOp("open_log_file_cache", HSL, 1, 4);

        // ssl
        Add("ssl_certificate", H | S, 1, 1, repeat: true);
        Add("ssl_certificate_key", H | S, 1, 1, repeat: true);
        Add("ssl_password_file", H | S, 1, 1);
        Add("ssl_protocols", H | S, 1, More);
        Add("ssl_ciphers", H | S, 1, 1);
        Flag("ssl_prefer_server_ciphers", H | S);
        Add("ssl_session_cache", H | S, 1, 2);
        Add("ssl_session_timeout", H | S, 1, 1);
        Flag("ssl_session_tickets", H | S);
        NoOp("ssl_dhparam", H | S, 1, 1);
        NoOp("ssl_ecdh_curve", H | S, 1, 1);
        NoOp("ssl_buffer_size", H | S, 1, 1);
        UnsupportedFlag("ssl_stapling", H | S);
        UnsupportedFlag("ssl_stapling_verify", H | S);
        Unsupported("ssl_trusted_certificate", H | S, 1, 1);
        Add("ssl_client_certificate", H | S, 1, 1);
        Add("ssl_verify_client", H | S, 1, 1);
        Add("ssl_verify_depth", H | S, 1, 1);
        NoOpFlag("ssl", H | S);

        // upstream
        Add("server", U | DirectiveContext.StreamUpstream, 1, More, repeat: true);
        Add("least_conn", U | DirectiveContext.StreamUpstream, 0, 0);
        Add("ip_hash", U, 0, 0);
        Add("hash", U, 1, 2);
        Add("random", U, 0, 2);
        Add("keepalive", U, 1, 1);
        NoOp("keepalive_time", U | HSL, 1, 1);
        NoOp("zone", U, 1, 2);
        Add("health_check", U, 0, More);

        // proxy
        Add("proxy_pass", L | LIF | LMT, 1, 1);
        Add("proxy_set_header", HSL, 2, 2, repeat: true);
        Add("proxy_hide_header", HSL, 1, 1, repeat: true);
        Add("proxy_pass_header", HSL, 1, 1, repeat: true);
        Add("proxy_http_version", HSL, 1, 1);
        Add("proxy_connect_timeout", HSL, 1, 1);
        Add("proxy_read_timeout", HSL, 1, 1);
        Add("proxy_send_timeout", HSL, 1, 1);
        Add("proxy_redirect", HSL, 1, 2, repeat: true);
        Add("proxy_next_upstream", HSL, 1, More);
        Add("proxy_next_upstream_tries", HSL, 1, 1);
        Add("proxy_next_upstream_timeout", HSL, 1, 1);
        Flag("proxy_intercept_errors", HSL);
        Flag("proxy_pass_request_headers", HSL);
        Flag("proxy_pass_request_body", HSL);
        Add("proxy_set_body", HSL, 1, 1);
        Add("proxy_method", HSL, 1, 1);
        Flag("proxy_ssl_verify", HSL);
        Flag("proxy_ssl_server_name", HSL);
        Add("proxy_ssl_name", HSL, 1, 1);
        Flag("proxy_buffering", HSL);
        Flag("proxy_request_buffering", HSL);
        Flag("proxy_ignore_client_abort", HSL);
        Add("proxy_buffer_size", HSL, 1, 1);
        Add("proxy_buffers", HSL, 2, 2);
        NoOp("proxy_busy_buffers_size", HSL, 1, 1);
        Add("proxy_max_temp_file_size", HSL, 1, 1);
        NoOp("proxy_temp_file_write_size", HSL, 1, 1);
        Add("proxy_temp_path", HSL, 1, 1);
        Unsupported("proxy_ignore_headers", HSL, 1, More);
        Unsupported("proxy_cookie_domain", HSL, 1, 2);
        Unsupported("proxy_cookie_path", HSL, 1, 2);
        Unsupported("proxy_ssl_certificate", HSL, 1, 1);
        Unsupported("proxy_ssl_certificate_key", HSL, 1, 1);
        Unsupported("proxy_ssl_trusted_certificate", HSL, 1, 1);
        Unsupported("proxy_ssl_protocols", HSL, 1, More);
        Unsupported("proxy_ssl_ciphers", HSL, 1, 1);
        Unsupported("proxy_ssl_session_reuse", HSL, 1, 1);
        Add("proxy_cache_path", H, 2, More, repeat: true);
        Add("proxy_cache", HSL, 1, 1);
        Add("proxy_cache_key", HSL, 1, 1);
        Add("proxy_cache_valid", HSL, 1, More);
        Add("proxy_cache_bypass", HSL, 1, More, repeat: true);
        Add("proxy_no_cache", HSL, 1, More, repeat: true);
        Add("proxy_cache_use_stale", HSL, 1, More);
        Flag("proxy_cache_lock", HSL);
        Add("proxy_cache_lock_timeout", HSL, 1, 1);
        Unsupported("proxy_cache_methods", HSL, 1, More);
        Unsupported("proxy_cache_min_uses", HSL, 1, 1);
        Flag("proxy_cache_revalidate", HSL);
        Flag("proxy_cache_background_update", HSL);

        Add("limit_req_zone", H, 3, 4, repeat: true);
        Add("limit_req", HSL, 1, 3, repeat: true);
        Add("limit_req_status", HSL, 1, 1);
        Add("limit_req_log_level", HSL, 1, 1);
        Flag("limit_req_dry_run", HSL);
        Add("limit_conn_zone", H, 2, 2, repeat: true);
        Add("limit_conn", HSL, 2, 2, repeat: true);
        Add("limit_conn_status", HSL, 1, 1);
        Add("limit_conn_log_level", HSL, 1, 1);
        Add("real_ip_header", HSL, 1, 1);
        Add("set_real_ip_from", HSL, 1, 1, repeat: true);
        Flag("real_ip_recursive", HSL);
        Add("fastcgi_pass", L | LIF, 1, 1);
        Add("fastcgi_param", HSL, 2, 3, repeat: true);
        Add("fastcgi_read_timeout", HSL, 1, 1);
        Add("uwsgi_pass", L | LIF, 1, 1);
        Add("uwsgi_param", HSL, 2, 3, repeat: true);
        Add("uwsgi_read_timeout", HSL, 1, 1);
        foreach (string gateway in (string[])["fastcgi", "uwsgi"])
        {
            Add(gateway + "_connect_timeout", HSL, 1, 1);
            Add(gateway + "_send_timeout", HSL, 1, 1);
            Add(gateway + "_next_upstream", HSL, 1, More);
            Add(gateway + "_next_upstream_tries", HSL, 1, 1);
            Add(gateway + "_next_upstream_timeout", HSL, 1, 1);
        }

        Flag("fastcgi_keep_conn", HSL);
        Unsupported("scgi_pass", L | LIF, 1, 1);
        Add("grpc_pass", L | LIF, 1, 1);
        Add("grpc_set_header", HSL, 2, 2, repeat: true);
        Add("grpc_connect_timeout", HSL, 1, 1);
        Add("grpc_next_upstream", HSL, 1, More);
        Add("grpc_next_upstream_tries", HSL, 1, 1);
        Add("grpc_next_upstream_timeout", HSL, 1, 1);
        Add("stub_status", S | L, 0, 1);
        Add("prometheus_metrics", L, 0, 0);
        Unsupported("mirror", HSL, 1, 1);
        Unsupported("auth_request", HSL, 1, 1);
        Unsupported("auth_request_set", HSL, 2, 2);
        Unsupported("secure_link", HSL, 1, 1);
        Unsupported("secure_link_md5", HSL, 1, 1);
        Unsupported("valid_referers", S | L, 1, More);
        Unsupported("dav_methods", HSL, 1, More);
        Unsupported("image_filter", L, 1, 3);
        Unsupported("mp4", L, 0, 0);
        Unsupported("flv", L, 0, 0);
        Flag("http3", H | S);
        Flag("quic_retry", H | S);
        Unsupported("add_trailer", HSL | LIF, 2, 3);

        return d;
    }
}
