using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;
using NginxSharp.Cli;
using NginxSharp.Configuration;
using NginxSharp.Server.Hosting;
using NginxSharp.Server.Model;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Variables;

CommandLine cmd;
try
{
    cmd = CommandLine.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"nginxsharp: {ex.Message}");
    return 1;
}

if (cmd.Help)
{
    PrintVersion();
    Console.Error.Write(CommandLine.Usage);
    return 0;
}

if (cmd.Version)
{
    PrintVersion();
    if (cmd.VersionDetails)
    {
        Console.Error.WriteLine($"built with {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture})");
        Console.Error.WriteLine("TLS SNI support enabled");
        Console.Error.WriteLine($"configure arguments: --prefix={DefaultPrefix()} --conf-path={DefaultConfigFile()} --error-log-path=logs/error.log --pid-path=logs/nginx.pid --with-http_ssl_module --with-http_v2_module --with-http_gzip_static_module --with-http_auth_basic_module");
    }

    return 0;
}

string prefix = Path.GetFullPath(cmd.Prefix ?? DefaultPrefix());
var options = new StartupOptions(prefix, cmd.ConfigFile ?? DefaultConfigFile(), cmd.GlobalDirectives, cmd.ErrorLog);

if (cmd.Test)
{
    return await TestAsync(options, cmd.Dump, cmd.Quiet);
}

if (cmd.Signal is { } signal)
{
    return await SignalAsync(options, signal);
}

return IsServiceProcess() ? await RunAsServiceAsync(options) : await RunAsync(options);

static bool IsServiceProcess() =>
    OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService() ||
    OperatingSystem.IsLinux() && SystemdHelpers.IsSystemdService();

static async Task<int> RunAsServiceAsync(StartupOptions options)
{
    HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        ApplicationName = "nginxsharp",
        ContentRootPath = options.Prefix,
        Args = [],
    });

    if (OperatingSystem.IsWindows())
    {
        _ = builder.Services.AddWindowsService(serviceOptions => serviceOptions.ServiceName = "NginxSharp");
    }

    if (OperatingSystem.IsLinux())
    {
        _ = builder.Services.AddSystemd();
    }

    _ = builder.Services.AddSingleton(options);
    _ = builder.Services.AddHostedService<NginxHostedService>();
    using IHost host = builder.Build();
    try
    {
        await host.RunAsync();
        return 0;
    }
    catch (ConfigException ex)
    {
        Console.Error.WriteLine($"nginxsharp: [emerg] {ex.Message}");
        return 1;
    }
    catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine($"nginxsharp: [emerg] bind() failed ({ex.Message})");
        return 1;
    }
}

static string DefaultPrefix() => Environment.GetEnvironmentVariable("NGINXSHARP_PREFIX") is { Length: > 0 } env
    ? env
    : OperatingSystem.IsLinux()
        ? "/etc/nginxsharp"
        : OperatingSystem.IsWindows()
            ? Directory.GetCurrentDirectory()
            : AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

static string DefaultConfigFile() => OperatingSystem.IsLinux() ? "nginxsharp.conf" : "conf/nginxsharp.conf";

static void PrintVersion() =>
    Console.Error.WriteLine($"nginxsharp version: {HeadersFilter.ProductName}/{HeadersFilter.ProductVersion} (nginx/{VariableRegistry.NginxVersion} compatible)");

static void PrintDiagnostics(IEnumerable<ConfigDiagnostic> diagnostics)
{
    foreach (ConfigDiagnostic d in diagnostics)
    {
        Console.Error.WriteLine($"nginxsharp: {d}");
    }
}

static async Task<int> TestAsync(StartupOptions options, bool dump, bool quiet)
{
    try
    {
        await using RuntimeConfig config = ConfigBootstrap.Load(options, openLogs: false);
        if (!quiet)
        {
            PrintDiagnostics(config.Diagnostics);
        }

        if (!quiet || dump)
        {
            Console.Error.WriteLine($"nginxsharp: the configuration file {options.ConfigPath} syntax is ok");
            Console.Error.WriteLine($"nginxsharp: configuration file {options.ConfigPath} test is successful");
        }

        if (dump)
        {
            Console.Out.Write(ConfigDumper.Dump(config.Document));
        }

        return 0;
    }
    catch (ConfigException ex)
    {
        Console.Error.WriteLine($"nginxsharp: [emerg] {ex.Message}");
        Console.Error.WriteLine($"nginxsharp: configuration file {options.ConfigPath} test failed");
        return 1;
    }
}

static async Task<int> SignalAsync(StartupOptions options, string signal)
{
    try
    {
        string pidPath;
        await using (RuntimeConfig config = ConfigBootstrap.Load(options, openLogs: false))
        {
            pidPath = config.PidPath;
        }

        int pid = ConfigBootstrap.ReadPid(pidPath);
        string response = await ControlChannel.SendAsync(pid, signal, TimeSpan.FromSeconds(signal is "quit" ? 120 : 30));
        if (response.StartsWith("error", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"nginxsharp: [error] {response}");
            return 1;
        }

        return 0;
    }
    catch (ConfigException ex)
    {
        Console.Error.WriteLine($"nginxsharp: [error] {ex.Message}");
        return 1;
    }
    catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"nginxsharp: [error] could not send \"{signal}\" signal to the master process: {ex.Message}");
        return 1;
    }
}

static async Task<int> RunAsync(StartupOptions options)
{
    RuntimeConfig config;
    try
    {
        config = ConfigBootstrap.Load(options, openLogs: true);
    }
    catch (ConfigException ex)
    {
        Console.Error.WriteLine($"nginxsharp: [emerg] {ex.Message}");
        return 1;
    }

    config.ErrorLog = NginxHost.CreateErrorLog(config);
    PrintDiagnostics(config.Diagnostics);
    foreach (ConfigDiagnostic d in config.Diagnostics)
    {
        config.ErrorLog.Log(d.Level, d.Location.Line > 0 ? $"{d.Message} in {d.Location}" : d.Message);
    }

    await using var host = new NginxHost(() => ConfigBootstrap.Load(options, openLogs: true));
    try
    {
        await host.StartAsync(config);
    }
    catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine($"nginxsharp: [emerg] bind() failed ({ex.Message})");
        config.ErrorLog.Log(DiagnosticLevel.Emerg, $"bind() failed ({ex.Message})");
        return 1;
    }

    string pidPath = config.PidPath;
    try
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(pidPath)!);
        await File.WriteAllTextAsync(pidPath, Environment.ProcessId + "\n");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"nginxsharp: [emerg] open() \"{pidPath}\" failed ({ex.Message})");
        return 1;
    }

    var shutdown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    async Task<string> HandleCommandAsync(string command)
    {
        switch (command)
        {
            case "reload":
                return await host.ReloadAsync() is { } error ? "error: " + error : "ok";
            case "reopen":
                host.Reopen();
                return "ok";
            case "stop":
                _ = shutdown.TrySetResult(false);
                return "ok";
            case "quit":
                _ = shutdown.TrySetResult(true);
                return "ok";
            default:
                return $"error: unknown command \"{command}\"";
        }
    }

    await using var control = new ControlChannel(Environment.ProcessId, HandleCommandAsync);
    using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; _ = shutdown.TrySetResult(false); });
    using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; _ = shutdown.TrySetResult(false); });
    using var sigquit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, ctx => { ctx.Cancel = true; _ = shutdown.TrySetResult(true); });
    using PosixSignalRegistration? sighup = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; _ = host.ReloadAsync(); });
    using PosixSignalRegistration? sigusr1 = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create((PosixSignal)10, ctx => { ctx.Cancel = true; host.Reopen(); }) : null;

    bool graceful = await shutdown.Task;
    await host.StopAsync(graceful);
    try
    {
        File.Delete(pidPath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }

    return 0;
}
