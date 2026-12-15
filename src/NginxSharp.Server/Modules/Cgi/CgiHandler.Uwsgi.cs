using System.Buffers.Binary;
using System.Net.Sockets;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules.Cgi;

internal static partial class CgiHandler
{
    private static async Task WriteUwsgiAsync(NetworkStream stream, CgiParameter[] parameters, RequestContext ctx, CancellationToken token)
    {
        // Modifier bytes are zero. The little-endian size excludes the header and HTTP body.
        using var packet = new MemoryStream();
        packet.Write([0, 0, 0, 0]);
        foreach ((byte[] key, byte[] value) in Encode(parameters, ctx))
        {
            if (packet.Length + key.Length + value.Length > ushort.MaxValue)
            {
                throw new InvalidDataException("uWSGI parameter block is too large");
            }

            WriteField(packet, key);
            WriteField(packet, value);
        }

        byte[] data = packet.GetBuffer();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), (ushort)(packet.Length - 4));
        await stream.WriteAsync(data.AsMemory(0, (int)packet.Length), token);
    }

    private static void WriteField(MemoryStream packet, byte[] bytes)
    {
        Span<byte> size = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(size, (ushort)bytes.Length);
        packet.Write(size);
        packet.Write(bytes);
    }

    private static async Task<CgiResponse> ReadUwsgiAsync(NetworkStream stream, CancellationTokenSource cts, TimeSpan timeout)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        while (true)
        {
            cts.CancelAfter(timeout);
            int count = await stream.ReadAsync(buffer, cts.Token);
            if (count == 0) return ParseResponse(output.ToArray(), allowHttp: true);
            if (output.Length + count > MaxResponse) throw new InvalidDataException("oversized uWSGI response");
            output.Write(buffer, 0, count);
        }
    }
}
