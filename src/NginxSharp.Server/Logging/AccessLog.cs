using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Logging;

public enum LogEscape
{
    Default,
    Json,
    None,
}

/// <summary>A compiled <c>log_format</c>.</summary>
public sealed class LogFormat(string name, LogEscape escape, ComplexValue format)
{
    public const string CombinedFormat = "$remote_addr - $remote_user [$time_local] \"$request\" $status $body_bytes_sent \"$http_referer\" \"$http_user_agent\"";

    public string Name { get; } = name;

    public string Render(RequestContext ctx)
    {
        return escape switch
        {
            LogEscape.Json => format.Evaluate(ctx, v => v is null ? "" : JsonEscape(v)),
            LogEscape.None => format.Evaluate(ctx, v => v ?? "-"),
            _ => format.Evaluate(ctx, v => v is null ? "-" : DefaultEscape(v)),
        };
    }

    private static string DefaultEscape(string value)
    {
        bool needs = false;
        foreach (char c in value)
        {
            if (c is '"' or '\\' or < (char)0x20 or >= (char)0x7f)
            {
                needs = true;
                break;
            }
        }

        if (!needs)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 16);
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            if (b is (byte)'"' or (byte)'\\' or < 0x20 or >= 0x7f)
            {
                _ = sb.Append("\\x").Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
            else
            {
                _ = sb.Append((char)b);
            }
        }

        return sb.ToString();
    }

    private static string JsonEscape(string value) => JsonEncodedText.Encode(value).Value;
}

/// <summary>Buffered, background writer for one access log file.</summary>
public sealed class AccessLogWriter : IAsyncDisposable
{
    private readonly Channel<string> _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(65536)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
    });

    private readonly Task _pump;
    private readonly Lock _lock = new();
    private StreamWriter? _writer;
    private volatile bool _reopen;

    public AccessLogWriter(string path, TimeSpan flushInterval)
    {
        Path = path;
        FlushInterval = flushInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : flushInterval;
        _pump = Task.Run(PumpAsync);
    }

    public string Path { get; }

    public TimeSpan FlushInterval { get; }

    public void Write(string line) => _ = _channel.Writer.TryWrite(line);

    public void Reopen() => _reopen = true;

    public async ValueTask DisposeAsync()
    {
        _ = _channel.Writer.TryComplete();
        await _pump.ConfigureAwait(false);
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private async Task PumpAsync()
    {
        ChannelReader<string> reader = _channel.Reader;
        long lastFlush = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            bool more;
            try
            {
                using var cts = new CancellationTokenSource(FlushInterval);
                more = await reader.WaitToReadAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Flush();
                continue;
            }

            if (!more)
            {
                Flush();
                return;
            }

            StreamWriter? writer = EnsureWriter();
            while (reader.TryRead(out string? line))
            {
                try
                {
                    writer?.WriteLine(line);
                }
                catch (IOException)
                {
                }
            }

            if (System.Diagnostics.Stopwatch.GetElapsedTime(lastFlush) >= FlushInterval)
            {
                Flush();
                lastFlush = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }
    }

    private StreamWriter? EnsureWriter()
    {
        lock (_lock)
        {
            if (_reopen)
            {
                _reopen = false;
                _writer?.Dispose();
                _writer = null;
            }

            if (_writer is null)
            {
                try
                {
                    _ = Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                    var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
                    _writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024) { AutoFlush = false };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"nginxsharp: [alert] could not open access log: open() \"{Path}\" failed ({ex.Message})");
                }
            }

            return _writer;
        }
    }

    private void Flush()
    {
        lock (_lock)
        {
            try
            {
                _writer?.Flush();
            }
            catch (IOException)
            {
            }
        }
    }
}

/// <summary>Owns all access log writers of a configuration generation (one per file path).</summary>
public sealed class AccessLogManager : IAsyncDisposable
{
    private readonly Dictionary<string, AccessLogWriter> _writers = [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
    private readonly bool _open;

    public AccessLogManager(bool open) => _open = open;

    /// <summary>Returns the shared writer for <paramref name="path"/>; with <c>open: false</c> (config test) nothing is written.</summary>
    public AccessLogWriter? Get(string path, TimeSpan flush)
    {
        if (!_open)
        {
            return null;
        }

        lock (_writers)
        {
            if (!_writers.TryGetValue(path, out AccessLogWriter? writer))
            {
                writer = new AccessLogWriter(path, flush);
                _writers[path] = writer;
            }

            return writer;
        }
    }

    public void Reopen()
    {
        lock (_writers)
        {
            foreach (AccessLogWriter w in _writers.Values)
            {
                w.Reopen();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        AccessLogWriter[] writers;
        lock (_writers)
        {
            writers = [.. _writers.Values];
            _writers.Clear();
        }

        foreach (AccessLogWriter w in writers)
        {
            await w.DisposeAsync().ConfigureAwait(false);
        }
    }
}
