using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace NginxSharp.Server.Modules.Access;

public enum HtpasswdResult
{
    Ok,
    UserNotFound,
    PasswordMismatch,
    UnsupportedScheme,
    FileError,
}

/// <summary>
/// Reads htpasswd files (cached by modification time) and verifies passwords in the formats nginx accepts:
/// <c>{PLAIN}</c>, <c>{SHA}</c>, <c>{SSHA}</c>, <c>$apr1$</c> and <c>$1$</c> (MD5-crypt).
/// </summary>
public static class Htpasswd
{
    private const string Itoa64 = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private static readonly ConcurrentDictionary<string, (DateTime Modified, Dictionary<string, string> Users)> Cache = new();

    public static HtpasswdResult Verify(string file, string user, string password)
    {
        Dictionary<string, string> users;
        try
        {
            users = Load(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return HtpasswdResult.FileError;
        }

        if (!users.TryGetValue(user, out string? hash))
        {
            return HtpasswdResult.UserNotFound;
        }

        bool? ok = Check(hash, password);
        return ok switch
        {
            true => HtpasswdResult.Ok,
            false => HtpasswdResult.PasswordMismatch,
            null => HtpasswdResult.UnsupportedScheme,
        };
    }

    /// <returns><see langword="null"/> when the hash scheme is not supported.</returns>
    public static bool? Check(string hash, string password)
    {
        byte[] pw = Encoding.UTF8.GetBytes(password);
        if (hash.StartsWith("{PLAIN}", StringComparison.Ordinal))
        {
            return FixedEquals(hash[7..], password);
        }

        if (hash.StartsWith("{SHA}", StringComparison.Ordinal))
        {
            return FixedEquals(hash[5..], Convert.ToBase64String(SHA1.HashData(pw)));
        }

        if (hash.StartsWith("{SSHA}", StringComparison.Ordinal))
        {
            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(hash[6..]);
            }
            catch (FormatException)
            {
                return false;
            }

            if (decoded.Length <= 20)
            {
                return false;
            }

            byte[] salt = decoded[20..];
            byte[] digest = SHA1.HashData([.. pw, .. salt]);
            return CryptographicOperations.FixedTimeEquals(digest, decoded.AsSpan(0, 20));
        }

        if (hash.StartsWith("$apr1$", StringComparison.Ordinal) || hash.StartsWith("$1$", StringComparison.Ordinal))
        {
            string magic = hash.StartsWith("$1$", StringComparison.Ordinal) ? "$1$" : "$apr1$";
            string rest = hash[magic.Length..];
            int end = rest.IndexOf('$', StringComparison.Ordinal);
            string salt = end < 0 ? rest : rest[..end];
            return FixedEquals(hash, Md5Crypt(password, salt, magic));
        }

        return null;
    }

    public static string Md5Crypt(string password, string salt, string magic = "$apr1$")
    {
        if (salt.Length > 8)
        {
            salt = salt[..8];
        }

        byte[] pw = Encoding.UTF8.GetBytes(password);
        byte[] saltBytes = Encoding.UTF8.GetBytes(salt);
        byte[] magicBytes = Encoding.UTF8.GetBytes(magic);

        byte[] alt = MD5.HashData([.. pw, .. saltBytes, .. pw]);
        var ctx = new List<byte>([.. pw, .. magicBytes, .. saltBytes]);
        for (int pl = pw.Length; pl > 0; pl -= 16)
        {
            ctx.AddRange(alt.AsSpan(0, Math.Min(16, pl)));
        }

        for (int i = pw.Length; i != 0; i >>= 1)
        {
            ctx.Add((i & 1) != 0 ? (byte)0 : (pw.Length > 0 ? pw[0] : (byte)0));
        }

        byte[] final = MD5.HashData([.. ctx]);
        for (int i = 0; i < 1000; i++)
        {
            var round = new List<byte>(64);
            round.AddRange((i & 1) != 0 ? pw : final);
            if (i % 3 != 0)
            {
                round.AddRange(saltBytes);
            }

            if (i % 7 != 0)
            {
                round.AddRange(pw);
            }

            round.AddRange((i & 1) != 0 ? final : pw);
            final = MD5.HashData([.. round]);
        }

        StringBuilder sb = new StringBuilder(magic).Append(salt).Append('$');
        To64(sb, (final[0] << 16) | (final[6] << 8) | final[12], 4);
        To64(sb, (final[1] << 16) | (final[7] << 8) | final[13], 4);
        To64(sb, (final[2] << 16) | (final[8] << 8) | final[14], 4);
        To64(sb, (final[3] << 16) | (final[9] << 8) | final[15], 4);
        To64(sb, (final[4] << 16) | (final[10] << 8) | final[5], 4);
        To64(sb, final[11], 2);
        return sb.ToString();
    }

    private static void To64(StringBuilder sb, int value, int n)
    {
        while (n-- > 0)
        {
            _ = sb.Append(Itoa64[value & 0x3f]);
            value >>= 6;
        }
    }

    private static bool FixedEquals(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static Dictionary<string, string> Load(string file)
    {
        DateTime modified = File.GetLastWriteTimeUtc(file);
        if (!File.Exists(file))
        {
            throw new FileNotFoundException(file);
        }

        if (Cache.TryGetValue(file, out (DateTime Modified, Dictionary<string, string> Users) cached) && cached.Modified == modified)
        {
            return cached.Users;
        }

        var users = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in File.ReadLines(file))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            string hash = line[(colon + 1)..];
            int extra = hash.IndexOf(':', StringComparison.Ordinal);
            users[line[..colon]] = extra >= 0 ? hash[..extra] : hash;
        }

        Cache[file] = (modified, users);
        return users;
    }
}
