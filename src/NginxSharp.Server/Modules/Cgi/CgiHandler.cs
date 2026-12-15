using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Upstreams;

namespace NginxSharp.Server.Modules.Cgi;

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
    private const int MaxResponse = 8 * 1024 * 1024;

    public static async Task<PhaseResult> HandleAsync(RequestContext ctx, CgiSettings settings)
    {
        bool uwsgi = settings.Protocol == "uwsgi";
        if (ctx.Request.ContentLength is null &&
            ctx.Http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            return new Finish(StatusCodes.Status411LengthRequired);
        }

        UpstreamPeer? peer = settings.Group.Select(ctx, new HashSet<UpstreamPeer>());
        if (peer is null)
        {
            return new Finish(StatusCodes.Status502BadGateway);
        }

        ctx.ProxyHost = settings.Group.Name;
        ctx.ProxyPort = peer.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        bool failed = true;
        CgiResponse response;
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Http.RequestAborted);
            cts.CancelAfter(settings.ReadTimeout);
            await socket.ConnectAsync(peer.Host, peer.Port, cts.Token);
            await using var stream = new NetworkStream(socket, ownsSocket: false);

            if (uwsgi)
            {
                await WriteUwsgiAsync(stream, settings.Parameters, ctx, cts.Token);
            }
            else
            {
                await WriteRecordAsync(stream, BeginRequest, BuildBeginRequest(), cts.Token);
                await WriteParamsAsync(stream, settings.Parameters, ctx, cts);
            }

            await WriteRequestBodyAsync(stream, ctx.Request.Body, cts, settings.ReadTimeout, uwsgi);
            response = uwsgi ? await ReadUwsgiAsync(stream, cts, settings.ReadTimeout)
                : await ReadResponseAsync(stream, cts, settings.ReadTimeout);
            ValidateResponse(response, ctx.Method);
            failed = false;
        }
        catch (OperationCanceledException) when (ctx.Aborted)
        {
            ctx.Status = 499;
            return Handled.Instance;
        }
        catch (OperationCanceledException)
        {
            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"{settings.Protocol} upstream timed out", ctx);
            return new Finish(StatusCodes.Status504GatewayTimeout);
        }
        catch (BadHttpRequestException)
        {
            failed = false;
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
        {
            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"{settings.Protocol} upstream request failed: {ex.Message}", ctx);
            return new Finish(StatusCodes.Status502BadGateway);
        }
        finally
        {
            peer.Release(failed && !ctx.Aborted);
        }

        await ApplyResponseAsync(ctx, response);
        return Handled.Instance;
    }

    private static byte[] BuildBeginRequest() =>
    [
        0, 1, // FCGI_RESPONDER
        0, 0, // no keep-alive
        0, 0, 0, 0,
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
            yield return ("CONTENT_LENGTH"u8.ToArray(), Encoding.ASCII.GetBytes(length.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    private static async Task WriteParamsAsync(NetworkStream stream, CgiParameter[] parameters, RequestContext ctx, CancellationTokenSource cts)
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
                await WriteRecordAsync(stream, Params, record.ToArray(), cts.Token);
                record.Clear();
            }

            AddLength(record, name.Length);
            AddLength(record, bytes.Length);
            record.AddRange(name);
            record.AddRange(bytes);
        }

        if (record.Count > 0)
        {
            await WriteRecordAsync(stream, Params, record.ToArray(), cts.Token);
        }

        await WriteRecordAsync(stream, Params, Array.Empty<byte>(), cts.Token);
    }

    private static async Task WriteRequestBodyAsync(NetworkStream stream, Stream body, CancellationTokenSource cts, TimeSpan timeout, bool uwsgi)
    {
        byte[] buffer = new byte[MaxContentLength];
        while (true)
        {
            cts.CancelAfter(timeout);
            int read = await body.ReadAsync(buffer.AsMemory(), cts.Token);
            if (read == 0)
            {
                break;
            }

            cts.CancelAfter(timeout);
            if (uwsgi) await stream.WriteAsync(buffer.AsMemory(0, read), cts.Token);
            else await WriteRecordAsync(stream, Stdin, buffer.AsMemory(0, read), cts.Token);
        }

        cts.CancelAfter(timeout);
        if (!uwsgi) await WriteRecordAsync(stream, Stdin, Array.Empty<byte>(), cts.Token);
    }

    private static async Task<CgiResponse> ReadResponseAsync(NetworkStream stream, CancellationTokenSource cts, TimeSpan timeout)
    {
        using var stdout = new MemoryStream();
        byte[] header = new byte[8];
        bool ended = false;
        while (!ended)
        {
            await ReadExactAsync(stream, header, cts, timeout, "FastCGI header");
            if (header[0] != Version)
            {
                throw new InvalidDataException("invalid FastCGI version");
            }

            byte type = header[1];
            ushort requestId = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
            ushort contentLength = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
            int paddingLength = header[6];
            if (requestId != RequestId)
            {
                throw new InvalidDataException("invalid FastCGI request id");
            }

            byte[] content = contentLength == 0 ? [] : new byte[contentLength];
            if (content.Length > 0)
            {
                await ReadExactAsync(stream, content, cts, timeout, "FastCGI record");
            }

            if (paddingLength > 0)
            {
                await ReadExactAsync(stream, new byte[paddingLength], cts, timeout, "FastCGI padding");
            }

            switch (type)
            {
                case Stdout when stdout.Length + contentLength <= MaxResponse:
                    stdout.Write(content);
                    break;
                case Stderr:
                    break;
                case EndRequest when contentLength == 8 && content[4] == 0:
                    ended = true;
                    break;
                default:
                    throw new InvalidDataException("invalid or oversized FastCGI response");
            }
        }

        return ParseResponse(stdout.ToArray());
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

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationTokenSource cts, TimeSpan timeout, string description)
    {
        cts.CancelAfter(timeout);
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
            if (read == 0)
            {
                throw new InvalidDataException($"unexpected EOF in {description}");
            }

            offset += read;
            cts.CancelAfter(timeout);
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
}
