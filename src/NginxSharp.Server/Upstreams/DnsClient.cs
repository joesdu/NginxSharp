using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace NginxSharp.Server.Upstreams;

/// <summary>A DNS lookup failed on every configured resolver.</summary>
internal sealed class DnsException(string message) : Exception(message);

/// <summary>
/// A minimal stub resolver for <c>resolver</c>: A and AAAA queries over UDP (TCP when truncated), answers with their TTL.
/// Servers are tried in order; a server that times out or fails is skipped for that query.
/// </summary>
internal sealed class DnsClient(IReadOnlyList<IPEndPoint> servers, TimeSpan timeout)
{
    private const ushort TypeA = 1;
    private const ushort TypeAaaa = 28;

    public IReadOnlyList<IPEndPoint> Servers => servers;

    /// <summary>The addresses of <paramref name="name"/> and the lowest TTL among them; no address is not an error.</summary>
    public async Task<(IPAddress[] Addresses, TimeSpan Ttl)> ResolveAsync(string name, bool ipv6, CancellationToken token)
    {
        if (IPAddress.TryParse(name, out IPAddress? literal))
        {
            return ([literal], Timeout.InfiniteTimeSpan);
        }

        Task<(List<IPAddress>, uint)> a = QueryAsync(name, TypeA, token);
        Task<(List<IPAddress>, uint)> aaaa = ipv6 ? QueryAsync(name, TypeAaaa, token) : Task.FromResult<(List<IPAddress>, uint)>(([], uint.MaxValue));
        (List<IPAddress> v4, uint ttl4) = await a;
        (List<IPAddress> v6, uint ttl6) = await aaaa;
        return ([.. v4, .. v6], TimeSpan.FromSeconds(Math.Min(ttl4, ttl6)));
    }

    private async Task<(List<IPAddress>, uint)> QueryAsync(string name, ushort type, CancellationToken token)
    {
        string? last = null;
        foreach (IPEndPoint server in servers)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            try
            {
                ushort id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
                byte[] query = BuildQuery(id, name, type);
                byte[] response = await ExchangeUdpAsync(server, id, query, deadline.Token);
                if ((response[2] & 0x02) != 0)
                {
                    response = await ExchangeTcpAsync(server, id, query, deadline.Token);
                }

                return Parse(response, type);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                last = $"{server} timed out";
            }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or DnsException)
            {
                last = $"{server}: {ex.Message}";
            }
        }

        throw new DnsException($"could not be resolved ({last})");
    }

    private static async Task<byte[]> ExchangeUdpAsync(IPEndPoint server, ushort id, byte[] query, CancellationToken token)
    {
        using var udp = new UdpClient(server.AddressFamily);
        udp.Connect(server);
        _ = await udp.SendAsync(query, token);
        while (true)
        {
            UdpReceiveResult result = await udp.ReceiveAsync(token);
            if (result.Buffer.Length >= 12 && BinaryPrimitives.ReadUInt16BigEndian(result.Buffer) == id)
            {
                return result.Buffer;
            }
        }
    }

    private static async Task<byte[]> ExchangeTcpAsync(IPEndPoint server, ushort id, byte[] query, CancellationToken token)
    {
        using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(server, token);
        await using var stream = new NetworkStream(socket);
        byte[] prefix = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(prefix, (ushort)query.Length);
        await stream.WriteAsync(prefix, token);
        await stream.WriteAsync(query, token);
        await stream.ReadExactlyAsync(prefix, token);
        byte[] response = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
        await stream.ReadExactlyAsync(response, token);
        return response.Length >= 12 && BinaryPrimitives.ReadUInt16BigEndian(response) == id ? response : throw new InvalidDataException("mismatched DNS response");
    }

    internal static byte[] BuildQuery(ushort id, string name, ushort type)
    {
        using var packet = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        header[2] = 0x01; // RD
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], 1);
        packet.Write(header);
        foreach (string label in name.TrimEnd('.').Split('.'))
        {
            byte[] bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
            {
                throw new DnsException($"invalid host name \"{name}\"");
            }

            packet.WriteByte((byte)bytes.Length);
            packet.Write(bytes);
        }

        packet.WriteByte(0);
        Span<byte> question = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(question, type);
        BinaryPrimitives.WriteUInt16BigEndian(question[2..], 1); // IN
        packet.Write(question);
        return packet.Length > 512 ? throw new DnsException($"invalid host name \"{name}\"") : packet.ToArray();
    }

    /// <summary>The records of <paramref name="type"/> in the answer section (CNAME targets included) and their lowest TTL.</summary>
    internal static (List<IPAddress>, uint) Parse(byte[] response, ushort type)
    {
        int rcode = response[3] & 0x0F;
        if (rcode == 3)
        {
            // NXDOMAIN: no addresses; ask again in a while.
            return ([], 30);
        }

        if (rcode != 0)
        {
            throw new DnsException($"server failure (rcode {rcode})");
        }

        int questions = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(4));
        int answers = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6));
        int offset = 12;
        for (int i = 0; i < questions; i++)
        {
            offset = SkipName(response, offset) + 4;
        }

        List<IPAddress> addresses = [];
        uint ttl = uint.MaxValue;
        for (int i = 0; i < answers; i++)
        {
            offset = SkipName(response, offset);
            if (offset + 10 > response.Length)
            {
                throw new InvalidDataException("truncated DNS answer");
            }

            ushort recordType = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(offset));
            uint recordTtl = BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(offset + 4));
            int length = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(offset + 8));
            offset += 10;
            if (offset + length > response.Length)
            {
                throw new InvalidDataException("truncated DNS record");
            }

            if (recordType == type && length == (type == TypeA ? 4 : 16))
            {
                addresses.Add(new IPAddress(response.AsSpan(offset, length)));
                ttl = Math.Min(ttl, recordTtl);
            }

            offset += length;
        }

        return (addresses, addresses.Count == 0 ? 30 : ttl);
    }

    private static int SkipName(byte[] message, int offset)
    {
        while (true)
        {
            if (offset >= message.Length)
            {
                throw new InvalidDataException("truncated DNS name");
            }

            byte length = message[offset];
            if (length == 0)
            {
                return offset + 1;
            }

            if ((length & 0xC0) == 0xC0)
            {
                return offset + 2;
            }

            offset += length + 1;
        }
    }
}
