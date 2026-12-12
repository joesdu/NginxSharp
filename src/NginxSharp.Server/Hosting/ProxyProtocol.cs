using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;

namespace NginxSharp.Server.Hosting;

public static class ProxyProtocol
{
    private const int MaxLine = 107;
    private const int MaxFrame = 4096;
    private static readonly SearchValues<char> AddressCharacters = SearchValues.Create("0123456789abcdefABCDEF:.");
    private static ReadOnlySpan<byte> Signature => "\r\n\r\n\0\r\nQUIT\n"u8;

    private sealed record Source(IPAddress Address, int Port);

    /// <summary>The endpoint reported by the proxy, not the transport peer.</summary>
    public static IPEndPoint? GetSource(HttpContext context) => context.Features.Get<Source>() is { } source ? new(source.Address, source.Port) : null;

    internal static async Task AcceptAsync(ConnectionContext connection, ConnectionDelegate next, TimeSpan timeout)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed))
        {
            deadline.CancelAfter(timeout < TimeSpan.FromSeconds(10) ? timeout : TimeSpan.FromSeconds(10));
            try
            {
                if (!await ReadAsync(connection, deadline.Token))
                {
                    connection.Abort();
                    return;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                connection.Abort();
                return;
            }
        }

        await next(connection);
    }

    private static async ValueTask<bool> ReadAsync(ConnectionContext connection, CancellationToken token)
    {
        PipeReader input = connection.Transport.Input;
        while (true)
        {
            ReadResult read = await input.ReadAsync(token);
            ReadOnlySequence<byte> buffer = read.Buffer;
            OperationStatus status = Parse(buffer, out int length, out Source? source);
            if (!read.IsCanceled && status == OperationStatus.Done)
            {
                // Leave even already-buffered ClientHello/request bytes unexamined.
                input.AdvanceTo(buffer.GetPosition(length));
                if (source is not null)
                {
                    connection.Features.Set(source);
                }

                return true;
            }

            input.AdvanceTo(buffer.Start, buffer.End);
            if (read.IsCanceled || read.IsCompleted || status != OperationStatus.NeedMoreData)
            {
                return false;
            }
        }
    }

    private static OperationStatus Parse(ReadOnlySequence<byte> buffer, out int length, out Source? source)
    {
        length = 0;
        source = null;
        Span<byte> prefix = stackalloc byte[MaxLine];
        prefix = prefix[..(int)Math.Min(buffer.Length, MaxLine)];
        buffer.Slice(0, prefix.Length).CopyTo(prefix);
        if (prefix.StartsWith("P"u8))
        {
            if (!"PROXY "u8.StartsWith(prefix[..Math.Min(prefix.Length, 6)]))
            {
                return OperationStatus.InvalidData;
            }

            int lf = prefix.IndexOf((byte)'\n');
            if (lf < 0)
            {
                return prefix.Length == MaxLine ? OperationStatus.InvalidData : OperationStatus.NeedMoreData;
            }

            length = lf + 1;
            if (lf < 1 || prefix[lf - 1] != '\r' || prefix[..(lf - 1)].ContainsAnyExceptInRange((byte)32, (byte)126))
            {
                return OperationStatus.InvalidData;
            }

            return ParseLine(prefix[..(lf - 1)], out source);
        }

        if (!Signature.StartsWith(prefix[..Math.Min(prefix.Length, Signature.Length)]))
        {
            return OperationStatus.InvalidData;
        }

        if (prefix.Length < 16)
        {
            return OperationStatus.NeedMoreData;
        }

        length = 16 + BinaryPrimitives.ReadUInt16BigEndian(prefix[14..]);
        if (length > MaxFrame || prefix[12] is not (0x20 or 0x21))
        {
            return OperationStatus.InvalidData;
        }

        // LOCAL ignores the protocol and payload. UNSPEC conveys no source either.
        int size = prefix[12] == 0x20 ? 0 : prefix[13] switch { 0 => 0, 0x11 => 4, 0x21 => 16, _ => -1 };
        if (size < 0 || (size > 0 && length < 20 + 2 * size))
        {
            return OperationStatus.InvalidData;
        }

        if (buffer.Length < length)
        {
            return OperationStatus.NeedMoreData;
        }

        if (size > 0)
        {
            source = new Source(new IPAddress(prefix.Slice(16, size)), BinaryPrimitives.ReadUInt16BigEndian(prefix[(16 + 2 * size)..]));
        }

        return OperationStatus.Done;
    }

    private static OperationStatus ParseLine(ReadOnlySpan<byte> line, out Source? source)
    {
        source = null;
        if (line.SequenceEqual("PROXY UNKNOWN"u8) || line.StartsWith("PROXY UNKNOWN "u8))
        {
            return OperationStatus.Done;
        }

        string[] fields = Encoding.ASCII.GetString(line).Split(' ');
        if (fields.Length != 6 || fields[1] is not ("TCP4" or "TCP6"))
        {
            return OperationStatus.InvalidData;
        }

        AddressFamily family = fields[1] == "TCP4" ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        if (Address(fields[2], family) is not { } address || Address(fields[3], family) is null ||
            !Port(fields[4], out ushort port) || !Port(fields[5], out _))
        {
            return OperationStatus.InvalidData;
        }

        source = new Source(address, port);
        return OperationStatus.Done;
    }

    private static bool Port(string text, out ushort port) => ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && text.Length <= 5;

    private static IPAddress? Address(string text, AddressFamily family)
    {
        if (text.AsSpan().ContainsAnyExcept(AddressCharacters) ||
            !IPAddress.TryParse(text, out IPAddress? ip) || ip.AddressFamily != family)
        {
            return null;
        }

        // IPAddress.TryParse also accepts abbreviated and octal IPv4 forms.
        return family == AddressFamily.InterNetwork && ip.ToString() != text ? null : ip;
    }
}
