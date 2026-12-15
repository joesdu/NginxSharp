using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Upstreams;

namespace NginxSharp.Server.Modules.Cgi;

/// <summary>
/// FastCGI responder and uWSGI gateway. The request body is buffered so an attempt can be repeated on the next server
/// (<c>*_next_upstream</c>); the response is streamed once its header block is complete and valid. A failure after that
/// point cannot be repeated or turned into an error page, so the client connection is aborted, as nginx does.
/// </summary>
internal static partial class CgiHandler
{
    private const byte Version = 1;
    private const byte BeginRequest = 1;
    private const byte EndRequest = 3;
    private const byte Params = 4;
    private const byte Stdin = 5;
    private const byte Stdout = 6;
    private const byte Stderr = 7;
    private const ushort RequestId = 1;
    private const int MaxContentLength = ushort.MaxValue;
    private const int MaxHeader = 64 * 1024;

    private static readonly HashSet<string> IdempotentMethods = ["GET", "HEAD", "OPTIONS", "TRACE", "PUT", "DELETE"];

    public static async Task<PhaseResult> HandleAsync(RequestContext ctx, CgiSettings settings)
    {
        if (ctx.Request.ContentLength is null &&
            ctx.Http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            return new Finish(StatusCodes.Status411LengthRequired);
        }

        if (ctx.Request.ContentLength > 0)
        {
            // Like fastcgi_request_buffering on: read the whole body first, so every attempt can send it again.
            ctx.Request.EnableBuffering(64 * 1024, ctx.Location.ClientMaxBodySize > 0 ? ctx.Location.ClientMaxBodySize : long.MaxValue);
            await ctx.Request.Body.CopyToAsync(Stream.Null, ctx.Http.RequestAborted);
        }

        HashSet<UpstreamPeer> tried = [];
        List<string> addrs = [];
        List<string> statuses = [];
        long started = Stopwatch.GetTimestamp();
        ctx.ProxyHost = settings.Group.Name;
        while (true)
        {
            UpstreamPeer? peer = settings.Group.Select(ctx, tried);
            if (peer is null)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"no live upstreams while connecting to upstream, upstream: \"{settings.Protocol}://{settings.Group.Name}\"", ctx);
                addrs.Add(settings.Group.Name);
                statuses.Add("502");
                SetVariables(ctx, addrs, statuses);
                return new Finish(StatusCodes.Status502BadGateway);
            }

            _ = tried.Add(peer);
            addrs.Add(peer.Name);
            ctx.ProxyPort = peer.UnixPath is null ? peer.Port.ToString(CultureInfo.InvariantCulture) : "";
            Attempt attempt = await OpenAsync(ctx, settings, peer);
            if (attempt.Exchange is not { } exchange)
            {
                peer.Release(!ctx.Aborted);
                if (ctx.Aborted)
                {
                    ctx.Status = 499;
                    return Handled.Instance;
                }

                bool timeout = attempt.Failure == NextUpstreamConditions.Timeout;
                statuses.Add(timeout ? "504" : "502");
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"{attempt.Message}, upstream: \"{settings.Protocol}://{peer.Name}\"", ctx);
                if (CanRetry(ctx, settings, attempt.Failure, attempt.Sent, tried.Count, started))
                {
                    continue;
                }

                SetVariables(ctx, addrs, statuses);
                return new Finish(timeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway);
            }

            await using (exchange)
            {
                int status = exchange.Head.Status;
                statuses.Add(status.ToString(CultureInfo.InvariantCulture));
                NextUpstreamConditions condition = status switch
                {
                    500 => NextUpstreamConditions.Http500,
                    503 => NextUpstreamConditions.Http503,
                    403 => NextUpstreamConditions.Http403,
                    404 => NextUpstreamConditions.Http404,
                    429 => NextUpstreamConditions.Http429,
                    _ => NextUpstreamConditions.Off,
                };
                if (condition != NextUpstreamConditions.Off && CanRetry(ctx, settings, condition, sent: true, tried.Count, started))
                {
                    peer.Release(status is 500 or 503 or 429);
                    continue;
                }

                SetVariables(ctx, addrs, statuses);
                bool failed = false;
                try
                {
                    await exchange.CopyToAsync(ctx);
                }
                catch (OperationCanceledException) when (ctx.Aborted)
                {
                    ctx.Status = 499;
                }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or OperationCanceledException)
                {
                    failed = true;
                    string reason = ex is OperationCanceledException ? "upstream timed out while reading response" : ex.Message;
                    ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"{reason}, upstream: \"{settings.Protocol}://{peer.Name}\"", ctx);
                    if (!ctx.Response.HasStarted)
                    {
                        ctx.Response.Clear();
                        peer.Release(true);
                        return new Finish(ex is OperationCanceledException ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway);
                    }

                    ctx.Http.Abort();
                }

                peer.Release(failed);
                return Handled.Instance;
            }
        }
    }

    private static void SetVariables(RequestContext ctx, List<string> addrs, List<string> statuses)
    {
        ctx.UpstreamAddr = string.Join(", ", addrs);
        ctx.UpstreamStatus = string.Join(", ", statuses);
    }

    /// <summary>nginx's rule: a request that may have reached the server is repeated only if it is idempotent or <c>non_idempotent</c> is set.</summary>
    private static bool CanRetry(RequestContext ctx, CgiSettings settings, NextUpstreamConditions condition, bool sent, int tries, long started) =>
        settings.NextUpstream.HasFlag(condition) && !ctx.Aborted &&
        (settings.NextUpstreamTries == 0 || tries < settings.NextUpstreamTries) &&
        (settings.NextUpstreamTimeout <= TimeSpan.Zero || Stopwatch.GetElapsedTime(started) < settings.NextUpstreamTimeout) &&
        (!sent || IdempotentMethods.Contains(ctx.Method) || settings.NextUpstream.HasFlag(NextUpstreamConditions.NonIdempotent));

    private sealed record Attempt(Exchange? Exchange, NextUpstreamConditions Failure, bool Sent, string? Message);

    /// <summary>Connects (or reuses a kept connection), sends the request and reads the response header block.</summary>
    private static async Task<Attempt> OpenAsync(RequestContext ctx, CgiSettings settings, UpstreamPeer peer)
    {
        bool keep = settings.KeepConn && settings.Protocol == "fastcgi";
        bool pooled = keep && settings.Group.Keepalive > 0;
        while (true)
        {
            Socket? socket = pooled ? settings.Group.Idle.Rent(peer) : null;
            bool reused = socket is not null;
            bool sent = false;
            Exchange? exchange = null;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Http.RequestAborted);
            try
            {
                if (socket is null)
                {
                    cts.CancelAfter(settings.ConnectTimeout);
                    socket = await UpstreamClients.ConnectSocketAsync(peer.Host, peer.Port, cts.Token);
                }

                exchange = new Exchange(ctx, settings, peer, socket, cts, keep && pooled);
                sent = true;
                await exchange.SendAsync();
                await exchange.ReadHeaderAsync();
                return new Attempt(exchange, NextUpstreamConditions.Off, true, null);
            }
            catch (Exception ex) when (reused && exchange?.ReceivedAny == false && !ctx.Aborted &&
                ex is IOException or SocketException or OperationCanceledException && !cts.IsCancellationRequested)
            {
                // The server closed an idle kept connection: not a failure of the peer, try a new connection.
                await exchange.DisposeAsync();
                pooled = false;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidDataException)
            {
                if (exchange is not null)
                {
                    await exchange.DisposeAsync();
                }
                else
                {
                    socket?.Dispose();
                    cts.Dispose();
                }

                return ex switch
                {
                    OperationCanceledException => new Attempt(null, NextUpstreamConditions.Timeout, sent, sent
                        ? "upstream timed out while reading response header from upstream"
                        : "upstream timed out while connecting to upstream"),
                    InvalidDataException => new Attempt(null, NextUpstreamConditions.InvalidHeader, sent, $"upstream sent invalid header ({ex.Message})"),
                    _ => new Attempt(null, NextUpstreamConditions.Error, sent, sent ? ex.Message : $"connect() failed ({ex.Message})"),
                };
            }
        }
    }

    private static byte[] BuildBeginRequest(bool keep) =>
    [
        0, 1, // FCGI_RESPONDER
        keep ? (byte)1 : (byte)0, // FCGI_KEEP_CONN
        0, 0, 0, 0, 0,
    ];

    private static IEnumerable<(byte[] Key, byte[] Value)> Encode(CgiParameter[] parameters, RequestContext ctx)
    {
        foreach (CgiParameter parameter in parameters)
        {
            // Frame the body using Kestrel's actual length, never an expression supplied by a client.
            if (parameter.Name == "CONTENT_LENGTH") continue;
            string value = parameter.Value.Evaluate(ctx);
            if (parameter.IfNotEmpty && value.Length == 0) continue;
            if (value.Contains('\0')) throw new InvalidDataException("invalid CGI parameter");
            yield return (Encoding.UTF8.GetBytes(parameter.Name), Encoding.UTF8.GetBytes(value));
        }

        if (ctx.Request.ContentLength is { } length)
        {
            yield return ("CONTENT_LENGTH"u8.ToArray(), Encoding.ASCII.GetBytes(length.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private static async Task WriteParamsAsync(NetworkStream stream, CgiParameter[] parameters, RequestContext ctx, CancellationToken token)
    {
        List<byte> record = [];
        foreach ((byte[] name, byte[] bytes) in Encode(parameters, ctx))
        {
            int size = EncodedLength(name.Length) + EncodedLength(bytes.Length) + name.Length + bytes.Length;
            if (size > MaxContentLength)
            {
                throw new InvalidDataException("FastCGI parameter is too large");
            }

            if (record.Count + size > MaxContentLength)
            {
                await WriteRecordAsync(stream, Params, record.ToArray(), token);
                record.Clear();
            }

            AddLength(record, name.Length);
            AddLength(record, bytes.Length);
            record.AddRange(name);
            record.AddRange(bytes);
        }

        if (record.Count > 0)
        {
            await WriteRecordAsync(stream, Params, record.ToArray(), token);
        }

        await WriteRecordAsync(stream, Params, Array.Empty<byte>(), token);
    }

    private static async Task WriteRecordAsync(NetworkStream stream, byte type, ReadOnlyMemory<byte> content, CancellationToken token)
    {
        if (content.Length > MaxContentLength)
        {
            throw new InvalidDataException("FastCGI record is too large");
        }

        byte[] header = new byte[8];
        header[0] = Version;
        header[1] = type;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), RequestId);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)content.Length);
        await stream.WriteAsync(header, token);
        if (content.Length > 0)
        {
            await stream.WriteAsync(content, token);
        }
    }

    private static int EncodedLength(int length) => length < 128 ? 1 : 4;

    private static void AddLength(List<byte> destination, int length)
    {
        if (length < 128)
        {
            destination.Add((byte)length);
            return;
        }

        uint encoded = (uint)length | 0x80000000;
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, encoded);
        destination.AddRange(bytes);
    }

    /// <summary>The upstream closed the connection before the response was complete.</summary>
    private sealed class UpstreamClosedException(string message) : IOException(message);

    /// <summary>One request on one connection: send, read the header block, then stream the body.</summary>
    private sealed class Exchange(RequestContext ctx, CgiSettings settings, UpstreamPeer peer, Socket socket, CancellationTokenSource cts, bool keep) : IAsyncDisposable
    {
        private readonly NetworkStream _stream = new(socket, ownsSocket: false);
        private readonly byte[] _record = new byte[8];
        private int _remaining;
        private int _padding;
        private bool _ended;
        private bool _complete;

        private bool Uwsgi => settings.Protocol == "uwsgi";

        /// <summary>Whether any response byte arrived; until then a kept connection may simply have been closed by the server.</summary>
        public bool ReceivedAny { get; private set; }

        public CgiResponse Head { get; private set; } = null!;

        public async Task SendAsync()
        {
            cts.CancelAfter(settings.SendTimeout);
            if (Uwsgi)
            {
                await WriteUwsgiAsync(_stream, settings.Parameters, ctx, cts.Token);
            }
            else
            {
                await WriteRecordAsync(_stream, BeginRequest, BuildBeginRequest(keep), cts.Token);
                await WriteParamsAsync(_stream, settings.Parameters, ctx, cts.Token);
            }

            Stream body = ctx.Request.Body;
            if (ctx.Request.ContentLength > 0)
            {
                body.Position = 0;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxContentLength);
                try
                {
                    int read;
                    while ((read = await body.ReadAsync(buffer.AsMemory(0, MaxContentLength), cts.Token)) > 0)
                    {
                        cts.CancelAfter(settings.SendTimeout);
                        if (Uwsgi) await _stream.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                        else await WriteRecordAsync(_stream, Stdin, buffer.AsMemory(0, read), cts.Token);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (!Uwsgi)
            {
                await WriteRecordAsync(_stream, Stdin, Array.Empty<byte>(), cts.Token);
            }
        }

        public async Task ReadHeaderAsync()
        {
            using var head = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            while (!HeaderComplete(head))
            {
                if (head.Length > MaxHeader)
                {
                    throw new InvalidDataException("too big header");
                }

                int read = await ReadAsync(buffer);
                if (read == 0)
                {
                    break;
                }

                head.Write(buffer, 0, read);
            }

            Head = ParseResponse(head.ToArray(), allowHttp: Uwsgi);
            if (Head.Status is 204 or 304 && !Head.Body.IsEmpty)
            {
                throw new InvalidDataException("body in a response without content");
            }
        }

        private static bool HeaderComplete(MemoryStream head)
        {
            ReadOnlySpan<byte> bytes = head.GetBuffer().AsSpan(0, (int)head.Length);
            return bytes.IndexOf("\n\n"u8) >= 0 || bytes.IndexOf("\n\r\n"u8) >= 0;
        }

        /// <summary>Sends the response to the client while it arrives.</summary>
        public async Task CopyToAsync(RequestContext target)
        {
            CgiResponse response = Head;
            target.Status = target.Response.StatusCode = response.Status;
            foreach ((string name, string value) in response.Headers)
            {
                target.Response.Headers.Append(name, value);
            }

            bool bodyless = response.Status is 204 or 304 || target.Method == "HEAD";
            if (response.Status != 204)
            {
                target.Response.ContentLength = response.Length;
            }

            long written = 0;
            async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
            {
                if (bodyless || data.IsEmpty)
                {
                    return;
                }

                written += data.Length;
                if (response.Length is { } limit && written > limit)
                {
                    throw new InvalidDataException("upstream sent more data than specified in \"Content-Length\" header");
                }

                await target.Response.Body.WriteAsync(data, target.Http.RequestAborted);
            }

            await WriteAsync(response.Body);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int read;
                while ((read = await ReadAsync(buffer)) > 0)
                {
                    await WriteAsync(buffer.AsMemory(0, read));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (!bodyless && response.Length is { } length && written != length)
            {
                throw new UpstreamClosedException("upstream prematurely closed connection while reading upstream");
            }

            _complete = true;
        }

        /// <summary>Reads response payload (FastCGI stdout or the uWSGI stream); 0 at its end.</summary>
        private async ValueTask<int> ReadAsync(Memory<byte> buffer)
        {
            if (_ended)
            {
                return 0;
            }

            if (Uwsgi)
            {
                cts.CancelAfter(settings.ReadTimeout);
                int count = await _stream.ReadAsync(buffer, cts.Token);
                _ended = count == 0;
                ReceivedAny |= count > 0;
                return count;
            }

            while (true)
            {
                if (_remaining > 0)
                {
                    cts.CancelAfter(settings.ReadTimeout);
                    int count = await _stream.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining)], cts.Token);
                    if (count == 0)
                    {
                        throw new UpstreamClosedException("upstream prematurely closed FastCGI stdout");
                    }

                    _remaining -= count;
                    if (_remaining == 0)
                    {
                        await SkipAsync(_padding);
                    }

                    return count;
                }

                await ReadExactAsync(_record, "FastCGI record header");
                ReceivedAny = true;
                byte type = _record[1];
                int length = BinaryPrimitives.ReadUInt16BigEndian(_record.AsSpan(4));
                int padding = _record[6];
                if (_record[0] != Version || BinaryPrimitives.ReadUInt16BigEndian(_record.AsSpan(2)) != RequestId)
                {
                    throw new InvalidDataException("invalid FastCGI record");
                }

                switch (type)
                {
                    case Stdout when length == 0:
                        await SkipAsync(padding);
                        break;
                    case Stdout:
                        _remaining = length;
                        _padding = padding;
                        break;
                    case Stderr:
                        {
                            byte[] message = new byte[length];
                            await ReadExactAsync(message, "FastCGI stderr");
                            await SkipAsync(padding);
                            string text = Encoding.UTF8.GetString(message, 0, Math.Min(message.Length, 2048)).TrimEnd();
                            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"FastCGI sent in stderr: \"{text}\"", ctx);
                            break;
                        }

                    case EndRequest when length == 8:
                        {
                            byte[] end = new byte[8];
                            await ReadExactAsync(end, "FastCGI end request");
                            await SkipAsync(padding);
                            if (end[4] != 0)
                            {
                                throw new InvalidDataException("FastCGI request was not completed");
                            }

                            _ended = true;
                            return 0;
                        }

                    default:
                        throw new InvalidDataException("unexpected FastCGI record");
                }
            }
        }

        private async ValueTask SkipAsync(int count)
        {
            if (count > 0)
            {
                await ReadExactAsync(new byte[count], "FastCGI padding");
            }
        }

        private async ValueTask ReadExactAsync(byte[] buffer, string description)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                cts.CancelAfter(settings.ReadTimeout);
                int read = await _stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
                if (read == 0)
                {
                    throw new UpstreamClosedException($"upstream prematurely closed connection while reading {description}");
                }

                offset += read;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stream.DisposeAsync();
            if (keep && _complete && _ended && _remaining == 0)
            {
                settings.Group.Idle.Return(peer, socket);
            }
            else
            {
                socket.Dispose();
            }

            cts.Dispose();
        }
    }
}
