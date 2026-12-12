using System.Globalization;
using NginxSharp.Configuration;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Logging;

/// <summary>Writes nginx-formatted error log lines: <c>2026/12/12 10:00:00 [error] 1234#5: *6 message, client: ...</c>.</summary>
public sealed class ErrorLog : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<Sink> _sinks;

    public ErrorLog(IEnumerable<(string Path, DiagnosticLevel Level)> targets)
    {
        _sinks = [.. targets.Select(t => new Sink(t.Path, t.Level))];
        foreach (Sink sink in _sinks)
        {
            sink.Open();
        }
    }

    public static ErrorLog Console { get; } = new([("stderr", DiagnosticLevel.Notice)]);

    public DiagnosticLevel MinimumLevel => _sinks.Count == 0 ? DiagnosticLevel.Emerg : _sinks.Min(s => s.Level);

    public bool IsEnabled(DiagnosticLevel level) => level >= MinimumLevel;

    public static DiagnosticLevel ParseLevel(string value)
    {
        return value switch
        {
            "debug" => DiagnosticLevel.Debug,
            "info" => DiagnosticLevel.Info,
            "notice" => DiagnosticLevel.Notice,
            "warn" => DiagnosticLevel.Warn,
            "error" => DiagnosticLevel.Error,
            "crit" => DiagnosticLevel.Crit,
            "alert" => DiagnosticLevel.Alert,
            "emerg" => DiagnosticLevel.Emerg,
            _ => throw new ConfigException($"invalid log level \"{value}\""),
        };
    }

    public void Log(DiagnosticLevel level, string message, RequestContext? ctx = null)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        string line = Format(level, message, ctx);
        lock (_lock)
        {
            foreach (Sink sink in _sinks)
            {
                if (level >= sink.Level)
                {
                    sink.Write(line);
                }
            }
        }
    }

    public void Reopen()
    {
        lock (_lock)
        {
            foreach (Sink sink in _sinks)
            {
                sink.Open();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (Sink sink in _sinks)
            {
                sink.Close();
            }
        }
    }

    public static string Format(DiagnosticLevel level, string message, RequestContext? ctx)
    {
        string now = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        string head = $"{now} [{level.ToString().ToLowerInvariant()}] {Environment.ProcessId}#{Environment.CurrentManagedThreadId}: ";
        if (ctx is null)
        {
            return head + message;
        }

        string host = ctx.Request.Host.HasValue ? $", host: \"{ctx.Request.Host.Value}\"" : "";
        return $"{head}*{ctx.RequestNumber} {message}, client: {ctx.RemoteAddress}, server: {ctx.Server?.PrimaryName}, request: \"{ctx.Request.Method} {ctx.RequestUri} {ctx.Request.Protocol}\"{host}";
    }

    private sealed class Sink(string path, DiagnosticLevel level)
    {
        private TextWriter? _writer;

        public DiagnosticLevel Level { get; } = level;

        public void Open()
        {
            Close();
            if (path is "stderr" || path.StartsWith("syslog:", StringComparison.Ordinal) || path.StartsWith("memory:", StringComparison.Ordinal))
            {
                _writer = System.Console.Error;
                return;
            }

            try
            {
                _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                _writer = new StreamWriter(stream) { AutoFlush = true };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Console.Error.WriteLine($"nginxsharp: [alert] could not open error log file: open() \"{path}\" failed ({ex.Message})");
                _writer = System.Console.Error;
            }
        }

        public void Write(string line)
        {
            try
            {
                _writer?.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }

        public void Close()
        {
            if (_writer is not null && _writer != System.Console.Error)
            {
                _writer.Dispose();
            }

            _writer = null;
        }
    }
}
