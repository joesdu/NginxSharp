using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NginxSharp.Configuration;
using NginxSharp.Server.Logging;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Routing;

namespace NginxSharp.Server.Hosting;

/// <summary>A socket Kestrel binds, derived from the <c>listen</c> directives.</summary>
public sealed record Binding(IPAddress? Address, int Port, string? UnixPath, bool Ssl, bool Http2, bool Http3, SslProtocols Protocols)
{
    public Binding(IPAddress? address, int port, string? unixPath, bool ssl, bool http2, SslProtocols protocols)
        : this(address, port, unixPath, ssl, http2, false, protocols) { }

    public bool ProxyProtocol { get; init; }

    public bool RequestClientCertificate { get; init; }

    public override string ToString() => UnixPath is not null ? $"unix:{UnixPath}" : $"{Model.ListenOptions.FormatAddress(Address ?? IPAddress.Any)}:{Port}";
}

/// <summary>Owns the Kestrel server, swaps configurations on reload and rebinds sockets when <c>listen</c> changes.</summary>
public sealed class NginxHost : IAsyncDisposable
{
    private readonly Func<RuntimeConfig> _loader;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ConfigHolder? _holder;
    private WebApplication? _app;
    private Mail.MailHost? _mail;
    private List<Binding> _bindings = [];

    /// <param name="loader">Loads and compiles the configuration from disk (used on reload).</param>
    public NginxHost(Func<RuntimeConfig> loader) => _loader = loader;

    public RuntimeConfig Current => _holder?.Current ?? throw new InvalidOperationException("not started");

    public IReadOnlyList<Binding> Bindings => _bindings;

    public static ErrorLog CreateErrorLog(RuntimeConfig config) => new(config.ErrorLogs.Select(e => (e.Path, e.Level)));

    public async Task StartAsync(RuntimeConfig config, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _holder = new ConfigHolder(config);
            await StartAppAsync(config, cancellationToken);
            StartHealthChecks(config);
            IEnumerable<string> endpoints = _bindings.Select(b => b.ToString())
                .Concat(config.MailServers.Select(m => $"{m.Protocol}:{m.Endpoint}"))
                .Concat(config.Stream?.Servers.Select(s => s.Listen.ToString()) ?? []);
            config.ErrorLog.Log(DiagnosticLevel.Notice, $"{Modules.HeadersFilter.ProductName}/{Modules.HeadersFilter.ProductVersion} started, listening on {string.Join(", ", endpoints)}");
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    /// <summary>Re-reads the configuration. On failure the running configuration is kept.</summary>
    /// <returns><see langword="null"/> on success, otherwise the error message.</returns>
    public async Task<string?> ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            RuntimeConfig old = Current;
            old.ErrorLog.Log(DiagnosticLevel.Notice, "signal process started: reload");
            RuntimeConfig next;
            try
            {
                next = _loader();
                next.ErrorLog = CreateErrorLog(next);
            }
            catch (ConfigException ex)
            {
                old.ErrorLog.Log(DiagnosticLevel.Emerg, ex.Message);
                return ex.Message;
            }

            foreach (ConfigDiagnostic d in next.Diagnostics)
            {
                next.ErrorLog.Log(d.Level, d.Location.Line > 0 ? $"{d.Message} in {d.Location}" : d.Message);
            }

            if (old.Http is { } previous)
            {
                next.Http?.InheritLimits(previous);
            }

            List<Binding> bindings = ComputeBindings(next);
            if (ApplyQuicRetry(next, bindings) is { } quicError)
            {
                next.ErrorLog.Log(DiagnosticLevel.Emerg, $"{quicError}, keeping the previous configuration");
                _ = ApplyQuicRetry(old, _bindings);
                await next.DisposeAsync();
                return quicError;
            }

            if (bindings.SequenceEqual(_bindings) &&
                old.MailServers.Select(m => m.Endpoint).SequenceEqual(next.MailServers.Select(m => m.Endpoint)) &&
                StreamEquivalent(old.Stream, next.Stream))
            {
                next.StreamHost = old.StreamHost;
                old.StreamHost = null;
                _holder!.Current = next;
            }
            else
            {
                await StopAppAsync(old.ShutdownTimeout);
                _holder!.Current = next;
                try
                {
                    await StartAppAsync(next, CancellationToken.None);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
                {
                    next.ErrorLog.Log(DiagnosticLevel.Emerg, $"bind() failed ({ex.Message}), keeping the previous configuration");
                    _holder.Current = old;
                    await StartAppAsync(old, CancellationToken.None);
                    await next.DisposeAsync();
                    return ex.Message;
                }
            }

            await old.StopHealthChecksAsync();
            StartHealthChecks(next);
            next.ErrorLog.Log(DiagnosticLevel.Notice, "reconfiguring");
            _ = DisposeLaterAsync(old);
            return null;
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    private static bool StreamEquivalent(StreamConfig? left, StreamConfig? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.Servers.Select(s => s.Listen).SequenceEqual(right.Servers.Select(s => s.Listen));
    }

    private static void StartHealthChecks(RuntimeConfig config)
    {
        if (config.Http?.Upstreams.Values.Any(g => g.HealthCheck is not null) == true)
        {
            config.HealthChecks = new Upstreams.HealthCheckRunner(config.Http.Upstreams, message => config.ErrorLog.Log(DiagnosticLevel.Notice, message));
        }

        IEnumerable<Upstreams.UpstreamGroup> groups = (config.Http?.Upstreams.Values ?? [])
            .Concat(config.Stream?.Servers.Select(s => s.ProxyPass.Upstream).OfType<Upstreams.UpstreamGroup>() ?? []);
        var refresher = new Upstreams.DnsRefresher(groups, (message, failed) => config.ErrorLog.Log(failed ? DiagnosticLevel.Error : DiagnosticLevel.Notice, message));
        if (!refresher.IsEmpty)
        {
            config.DnsRefresher = refresher;
        }
    }

    public void Reopen()
    {
        RuntimeConfig config = Current;
        config.ErrorLog.Reopen();
        config.AccessLogs.Reopen();
        config.ErrorLog.Log(DiagnosticLevel.Notice, "reopening logs");
    }

    public async Task StopAsync(bool graceful)
    {
        await _gate.WaitAsync();
        try
        {
            RuntimeConfig? config = _holder?.Current;
            config?.ErrorLog.Log(DiagnosticLevel.Notice, graceful ? "gracefully shutting down" : "exiting");
            if (config is not null)
            {
                await config.StopHealthChecksAsync();
            }
            await StopAppAsync(graceful ? config?.ShutdownTimeout ?? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(1));
            config?.ErrorLog.Log(DiagnosticLevel.Notice, "exit");
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAppAsync(TimeSpan.FromSeconds(1));
        if (_holder?.Current is { } config)
        {
            await config.DisposeAsync();
        }

        _gate.Dispose();
    }

    private static async Task DisposeLaterAsync(RuntimeConfig config)
    {
        await Task.Delay(config.ShutdownTimeout + TimeSpan.FromSeconds(5));
        await config.DisposeAsync();
    }

    /// <summary>
    /// Maps listen groups to sockets. As in nginx, a wildcard listen on a port absorbs specific addresses on the
    /// same port (requests are dispatched by local address). <c>[::]</c> is dual-stack in Kestrel, so it absorbs <c>0.0.0.0</c> too.
    /// </summary>
    public static List<Binding> ComputeBindings(RuntimeConfig config)
    {
        IReadOnlyList<ListenGroup> groups = config.Http?.ListenGroups ?? [];
        List<Binding> result = [];
        foreach (ListenGroup? unix in groups.Where(g => g.Listen.UnixPath is not null))
        {
            result.Add(new Binding(null, 0, unix.Listen.UnixPath, unix.Listen.Ssl, unix.Listen.Http2 || unix.Servers.Any(s => s.Http2), unix.Listen.Http3, Protocols(unix))
            {
                ProxyProtocol = unix.Listen.ProxyProtocol,
                RequestClientCertificate = NeedsClientCertificate(unix),
            });
        }

        foreach (IGrouping<(int Port, bool Http3), ListenGroup>? byPort in groups.Where(g => g.Listen.UnixPath is null && (!g.Listen.Http3 || g.Servers.Any(s => s.Http3))).GroupBy(g => (g.Listen.Port, g.Listen.Http3)).OrderBy(g => g.Key))
        {
            var list = byPort.ToList();
            ListenGroup? v6Any = list.FirstOrDefault(g => g.Listen.Address?.Equals(IPAddress.IPv6Any) == true);
            ListenGroup? v4Any = list.FirstOrDefault(g => g.Listen.Address is null);
            bool ssl = list.Any(g => g.Listen.Ssl);
            bool h2 = list.Any(g => g.Listen.Http2 || g.Servers.Any(s => s.Http2));
            bool h3 = list.Any(g => g.Listen.Http3);
            SslProtocols protocols = list.Where(g => g.Listen.Ssl).Select(Protocols).FirstOrDefault(SslProtocols.Tls12 | SslProtocols.Tls13);
            if (v6Any is not null || v4Any is not null)
            {
                result.Add(new Binding(v6Any is not null ? IPAddress.IPv6Any : null, byPort.Key.Port, null, ssl, h2, h3, protocols)
                {
                    ProxyProtocol = list.Any(g => g.Listen.ProxyProtocol),
                    RequestClientCertificate = list.Any(NeedsClientCertificate),
                });
                continue;
            }

            foreach (ListenGroup? g in list)
            {
                result.Add(new Binding(g.Listen.Address, g.Listen.Port, null, g.Listen.Ssl, g.Listen.Http2 || g.Servers.Any(s => s.Http2), g.Listen.Http3, Protocols(g))
                {
                    ProxyProtocol = g.Listen.ProxyProtocol,
                    RequestClientCertificate = NeedsClientCertificate(g),
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Applies <c>quic_retry</c> to MsQuic before QUIC listeners accept connections. The setting is process-wide, so
    /// it is on when any server serving HTTP/3 asks for it. Returns an error when it was asked for and cannot be applied.
    /// </summary>
    private static string? ApplyQuicRetry(RuntimeConfig config, IReadOnlyList<Binding> bindings)
    {
        if (!bindings.Any(b => b.Http3) || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            return null;
        }

        bool retry = config.Http?.Servers.Any(s => s.QuicRetry && s.Http3 && s.Listens.Any(l => l.Http3)) == true;
        string? error = Util.MsQuicSettings.SetRetry(retry);
        return retry && error is not null ? $"\"quic_retry\" cannot be applied: {error}" : null;
    }

    private static SslProtocols Protocols(Routing.ListenGroup g) => g.DefaultServer.Tls?.Protocols ?? g.Servers.Select(s => s.Tls?.Protocols).FirstOrDefault(p => p is not null) ?? SslProtocols.Tls12 | SslProtocols.Tls13;

    private static bool NeedsClientCertificate(Routing.ListenGroup g) => g.Listen.Ssl && g.Servers.Any(s => s.Tls is { ClientCertificate: not ClientCertificatePolicy.Off });

    private async Task StartAppAsync(RuntimeConfig config, CancellationToken cancellationToken)
    {
        List<Binding> bindings = ComputeBindings(config);
        try
        {
            if (config.MailServers.Count > 0)
            {
                _mail = new Mail.MailHost(() => Current);
                _mail.Start();
            }

            if (config.Stream is { } stream)
            {
                StreamProxyHost host = new(() => Current);
                host.Start(stream);
                config.StreamHost = host;
            }

            if (ApplyQuicRetry(config, bindings) is { } quicError)
            {
                throw new InvalidOperationException(quicError);
            }

            if (bindings.Count > 0 || _mail is null)
            {
                await StartHttpAsync(config, bindings, cancellationToken);
            }

            _bindings = bindings;
        }
        catch
        {
            await StopAppAsync(TimeSpan.FromSeconds(1));
            throw;
        }
    }

    private async Task StartHttpAsync(RuntimeConfig config, List<Binding> bindings, CancellationToken cancellationToken)
    {
        HttpConfig? http = config.Http;
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = config.Paths.Prefix });
        _ = builder.Logging.ClearProviders();
        _ = builder.Logging.AddProvider(new ErrorLogLoggerProvider(() => _holder!.Current.ErrorLog));
        _ = builder.Logging.SetMinimumLevel(LogLevel.Warning);
        _ = builder.WebHost.UseKestrelCore();
        if (bindings.Any(b => b.Http3))
        {
            _ = builder.WebHost.UseKestrelHttpsConfiguration().UseQuic();
        }

        CleartextHttp2? cleartext = bindings.Any(b => !b.Ssl && b.Http2) ? new CleartextHttp2() : null;
        if (cleartext is not null)
        {
            _ = builder.Services.AddSingleton<Microsoft.AspNetCore.Connections.IConnectionListenerFactory>(cleartext);
        }
        _ = builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = config.ShutdownTimeout);
        _ = builder.WebHost.ConfigureKestrel(options =>
        {
            if (cleartext is not null)
            {
                options.Listen(cleartext, cleartext.Configure);
                options.AllowAlternateSchemes = bindings.Any(b => b.ProxyProtocol && !b.Ssl && b.Http2);
            }

            options.AddServerHeader = false;
            options.AllowSynchronousIO = false;
            options.Limits.MaxRequestBodySize = null;
            options.Limits.MinRequestBodyDataRate = null;
            options.Limits.MinResponseDataRate = null;
            if (http is not null)
            {
                options.Limits.KeepAliveTimeout = http.KeepAliveTimeout > TimeSpan.Zero ? http.KeepAliveTimeout : TimeSpan.FromMilliseconds(1);
                options.Limits.RequestHeadersTimeout = http.ClientHeaderTimeout;
            }

            foreach (Binding binding in bindings)
            {
                void Configure(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen)
                {
                    listen.Protocols = binding.Http3 ? HttpProtocols.Http3 :
                        binding.Ssl && binding.Http2 ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http1;
                    if (binding.ProxyProtocol)
                    {
                        // A wildcard socket can serve both plain and PROXY addresses, even after a hot reload.
                        _ = listen.Use(next => connection =>
                        {
                            HttpConfig? current = Current.Http;
                            return current is not null && FindGroup(current, connection.LocalEndPoint, binding)?.Listen.ProxyProtocol == true
                                ? ProxyProtocol.AcceptAsync(connection, next, current.ClientHeaderTimeout)
                                : next(connection);
                        });
                    }

                    if (!binding.Ssl && binding.Http2)
                    {
                        _ = listen.Use(next => connection =>
                        {
                            HttpConfig current = Current.Http!;
                            ListenGroup? group = FindGroup(current, connection.LocalEndPoint, binding);
                            return group is not null && (group.Listen.Http2 || group.Servers.Any(s => s.Http2))
                                ? cleartext!.DispatchAsync(connection, next, current.ClientHeaderTimeout)
                                : next(connection);
                        });
                    }

                    if (binding.Ssl)
                    {
                        _ = listen.UseHttps(new HttpsConnectionAdapterOptions
                        {
                            SslProtocols = binding.Protocols,
                            OnAuthenticate = binding.Http3 ? null : (connection, options) =>
                            {
                                ListenGroup? group = FindGroup(Current.Http!, connection.LocalEndPoint, binding);
                                TlsSettings? tls = group?.DefaultServer.Tls ?? group?.Servers.Select(s => s.Tls).FirstOrDefault(t => t is not null);
                                if (tls is null)
                                {
                                    throw new AuthenticationException("no TLS policy for this listener");
                                }

                                tls.Handshake.Apply(options);
                            },
                            // Host routing can select different trust roots on a shared TLS listener.
                            // Enforce the selected policy before rewrite, including on reused connections.
                            ClientCertificateMode = binding.RequestClientCertificate ? ClientCertificateMode.AllowCertificate : ClientCertificateMode.NoCertificate,
                            ClientCertificateValidation = binding.RequestClientCertificate ? AcceptClientCertificate : null,
                            ServerCertificateSelector = (connection, sni) => SelectCertificate(connection?.LocalEndPoint, binding, sni),
                        });
                    }
                }

                if (binding.UnixPath is not null)
                {
                    if (File.Exists(binding.UnixPath))
                    {
                        File.Delete(binding.UnixPath);
                    }

                    options.ListenUnixSocket(binding.UnixPath, Configure);
                }
                else
                {
                    options.Listen(binding.Address ?? IPAddress.Any, binding.Port, Configure);
                }
            }
        });

        WebApplication app = builder.Build();
        var dispatcher = new RequestDispatcher(_holder!);
        app.Run(dispatcher.HandleAsync);
        _app = app;
        await app.StartAsync(cancellationToken);
    }

    private static Routing.ListenGroup? FindGroup(HttpConfig http, EndPoint? local, Binding binding)
    {
        IPAddress ip = (local as IPEndPoint)?.Address ?? binding.Address ?? IPAddress.Any;
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        return http.FindGroup(ip, (local as IPEndPoint)?.Port ?? binding.Port, binding.UnixPath, binding.Http3);
    }

    private X509Certificate2? SelectCertificate(EndPoint? local, Binding binding, string? sni)
    {
        ListenGroup? group = Current.Http is { } http ? FindGroup(http, local, binding) : null;
        if (group is null)
        {
            return null;
        }

        ServerConfig server = group.Find(sni?.TrimEnd('.').ToLowerInvariant()).Server;
        return server.Tls?.Certificates.FirstOrDefault()
            ?? group.DefaultServer.Tls?.Certificates.FirstOrDefault()
            ?? group.Servers.Select(s => s.Tls?.Certificates.FirstOrDefault()).FirstOrDefault(c => c is not null);
    }

    private static bool AcceptClientCertificate(X509Certificate2 certificate, X509Chain? chain, System.Net.Security.SslPolicyErrors errors) => certificate.RawData.Length > 0;

    private async Task StopAppAsync(TimeSpan timeout)
    {
        if (_holder?.Current.StreamHost is { } streamHost)
        {
            _holder.Current.StreamHost = null;
            await streamHost.StopAsync(timeout);
        }

        if (_mail is { } mail)
        {
            _mail = null;
            await mail.StopAsync();
        }

        WebApplication? app = _app;
        _app = null;
        if (app is null)
        {
            return;
        }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await app.StopAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        await app.DisposeAsync();
    }
}

/// <summary>Routes Kestrel/ASP.NET Core warnings and errors to the nginx error log.</summary>
internal sealed class ErrorLogLoggerProvider(Func<ErrorLog> log) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(log);

    public void Dispose()
    {
    }

    private sealed class Logger(Func<ErrorLog> log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            DiagnosticLevel level = logLevel switch
            {
                LogLevel.Warning => DiagnosticLevel.Warn,
                LogLevel.Error => DiagnosticLevel.Error,
                _ => DiagnosticLevel.Crit,
            };
            string message = formatter(state, exception);
            if (exception is not null)
            {
                message += $" ({exception.GetType().Name}: {exception.Message})";
            }

            log().Log(level, message);
        }
    }
}
