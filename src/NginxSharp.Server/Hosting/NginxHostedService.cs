using Microsoft.Extensions.Hosting;
using NginxSharp.Configuration;
using NginxSharp.Server.Logging;
using NginxSharp.Server.Model;

namespace NginxSharp.Server.Hosting;

/// <summary>Adapts the nginxsharp host to Windows Service and systemd lifetimes.</summary>
public sealed class NginxHostedService(StartupOptions options, IHostApplicationLifetime applicationLifetime) : IHostedService
{
    private NginxHost? _host;
    private ControlChannel? _control;
    private string? _pidPath;
    private bool _graceful = true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        RuntimeConfig config = ConfigBootstrap.Load(options, openLogs: true);
        NginxHost? host = null;
        ControlChannel? control = null;
        try
        {
            config.ErrorLog = NginxHost.CreateErrorLog(config);
            LogDiagnostics(config);

            host = new NginxHost(() => ConfigBootstrap.Load(options, openLogs: true));
            await host.StartAsync(config, cancellationToken);
            _host = host;
            _pidPath = config.PidPath;
            await WritePidAsync(_pidPath, cancellationToken);
            control = new ControlChannel(Environment.ProcessId, HandleCommandAsync);
            _control = control;
        }
        catch
        {
            if (control is not null)
            {
                await control.DisposeAsync();
            }

            if (host is not null)
            {
                await host.DisposeAsync();
            }
            else
            {
                await config.DisposeAsync();
            }

            DeletePid();
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_host is null)
        {
            return;
        }

        if (_control is not null)
        {
            await _control.DisposeAsync();
            _control = null;
        }

        try
        {
            await _host.StopAsync(_graceful);
        }
        finally
        {
            await _host.DisposeAsync();
            _host = null;
            DeletePid();
        }
    }

    private async Task<string> HandleCommandAsync(string command)
    {
        switch (command)
        {
            case "reload":
                return await _host!.ReloadAsync() is { } error ? "error: " + error : "ok";
            case "reopen":
                _host!.Reopen();
                return "ok";
            case "stop":
                _graceful = false;
                applicationLifetime.StopApplication();
                return "ok";
            case "quit":
                _graceful = true;
                applicationLifetime.StopApplication();
                return "ok";
            default:
                return $"error: unknown command \"{command}\"";
        }
    }

    private static void LogDiagnostics(RuntimeConfig config)
    {
        foreach (ConfigDiagnostic diagnostic in config.Diagnostics)
        {
            Console.Error.WriteLine(diagnostic);
            config.ErrorLog.Log(diagnostic.Level,
                diagnostic.Location.Line > 0 ? $"{diagnostic.Message} in {diagnostic.Location}" : diagnostic.Message);
        }
    }

    private static async Task WritePidAsync(string pidPath, CancellationToken cancellationToken)
    {
        try
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(pidPath)!);
            await File.WriteAllTextAsync(pidPath, Environment.ProcessId + "\n", cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigException($"open() \"{pidPath}\" failed ({ex.Message})");
        }
    }

    private void DeletePid()
    {
        if (_pidPath is null)
        {
            return;
        }

        try
        {
            File.Delete(_pidPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
