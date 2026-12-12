using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace NginxSharp.Server.Hosting;

// Kestrel selects a single cleartext parser at endpoint build time. Build the second
// pipeline on a socketless endpoint and dispatch the original connection to it.
internal sealed class CleartextHttp2 : EndPoint, IConnectionListenerFactory, IConnectionListenerFactorySelector, IConnectionListener
{
    private ConnectionDelegate? _http2;
    public EndPoint EndPoint => this;
    public override string ToString() => "h2c";

    public bool CanBind(EndPoint endpoint) => ReferenceEquals(endpoint, this);

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default) => new(this);

    public ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default) => new((ConnectionContext?)null);

    public ValueTask UnbindAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public void Configure(ListenOptions options)
    {
        options.Protocols = HttpProtocols.Http2;
        _ = options.Use(next => _http2 = next);
    }

    public async Task DispatchAsync(ConnectionContext connection, ConnectionDelegate http1, TimeSpan timeout)
    {
        bool h2;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed))
        {
            deadline.CancelAfter(timeout < TimeSpan.FromSeconds(10) ? timeout : TimeSpan.FromSeconds(10));
            try
            {
                h2 = await IsHttp2Async(connection, deadline.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                connection.Abort();
                return;
            }
        }

        await (h2 ? _http2! : http1)(connection);
    }

    private static async ValueTask<bool> IsHttp2Async(ConnectionContext connection, CancellationToken token)
    {
        PipeReader input = connection.Transport.Input;
        while (true)
        {
            ReadResult read = await input.ReadAsync(token);
            ReadOnlySequence<byte> buffer = read.Buffer;
            bool? match = Matches(buffer);
            // Never consume or leave examined bytes behind for the selected parser.
            input.AdvanceTo(buffer.Start, match.HasValue ? buffer.Start : buffer.End);
            if (read.IsCanceled || (!match.HasValue && read.IsCompleted))
            {
                throw new EndOfStreamException();
            }

            if (match.HasValue)
            {
                return match.Value;
            }
        }
    }

    private static bool? Matches(ReadOnlySequence<byte> bytes)
    {
        ReadOnlySpan<byte> preface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;
        var reader = new SequenceReader<byte>(bytes);
        foreach (byte expected in preface)
        {
            if (!reader.TryRead(out byte b))
            {
                return null;
            }

            if (b != expected)
            {
                return false;
            }
        }

        return true;
    }
}
