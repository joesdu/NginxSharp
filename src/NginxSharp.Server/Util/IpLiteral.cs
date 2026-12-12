using System.Globalization;
using System.Net;
using System.Net.Sockets;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Server.Util;

internal static class IpLiteral
{
    // IPAddress.TryParse also accepts legacy octal, hexadecimal and single-number IPv4 forms.
    public static bool ValidAddress(ReadOnlySpan<char> text, IPAddress ip)
    {
        return ip.AddressFamily == AddressFamily.InterNetwork ? text.SequenceEqual(ip.ToString()) :
        !text.Contains('%') && !text.Contains('[');
    }

    public static bool ValidEndpoint(ReadOnlySpan<char> text, IPEndPoint peer)
    {
        if (peer.Address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !text.Contains('%') && (text[0] != '[' || peer.Port != 0 || text[^1] == ']');
        }

        int colon = text.IndexOf(':');
        return colon < 0 ? ValidAddress(text, peer.Address) : peer.Port != 0 && ValidAddress(text[..colon], peer.Address);
    }

    public static IPNetwork Network(string text, Directive origin)
    {
        int slash = text.IndexOf('/', StringComparison.Ordinal);
        string literal = slash < 0 ? text : text[..slash];
        if (IPAddress.TryParse(literal, out IPAddress? ip) && ValidAddress(literal, ip))
        {
            if (slash < 0)
            {
                return new IPNetwork(ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
            }

            if (int.TryParse(text.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
                TryParseLooseNetwork(text, out IPNetwork network))
            {
                return network;
            }
        }

        throw new ConfigException($"invalid network \"{text}\"", origin);
    }

    /// <summary>nginx accepts CIDRs with host bits set (<c>192.168.1.1/24</c>) and warns; mask them off.</summary>
    internal static bool TryParseLooseNetwork(string value, out IPNetwork network)
    {
        network = default;
        string[] parts = value.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out IPAddress? ip) || !int.TryParse(parts[1], out int bits))
        {
            return false;
        }

        byte[] bytes = ip.GetAddressBytes();
        if (bits < 0 || bits > bytes.Length * 8)
        {
            return false;
        }

        for (int i = 0; i < bytes.Length; i++)
        {
            int keep = Math.Clamp(bits - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }

        network = new IPNetwork(new IPAddress(bytes), bits);
        return true;
    }
}
