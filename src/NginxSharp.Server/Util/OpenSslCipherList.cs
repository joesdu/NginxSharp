using System.Net.Security;

namespace NginxSharp.Server.Util;

/// <summary>
/// Evaluates an OpenSSL cipher-list string (<c>ssl_ciphers</c>) the way <c>SSL_CTX_set_cipher_list</c> does: the same
/// default ordering, aliases, <c>+</c>-combined terms, <c>-</c>/<c>+</c>/<c>!</c> operators, <c>@STRENGTH</c> and
/// <c>@SECLEVEL=n</c>. Only TLS 1.2-and-earlier suites are affected, as in OpenSSL; TLS 1.3 suites are configured separately.
/// </summary>
internal static class OpenSslCipherList
{
    [Flags]
    internal enum K
    {
        Rsa = 1, Dhe = 2, Ecdhe = 4, Psk = 8, RsaPsk = 16, EcdhePsk = 32, DhePsk = 64, Srp = 128,
    }

    [Flags]
    internal enum A
    {
        Rsa = 1, Dss = 2, Null = 4, Ecdsa = 8, Psk = 16, Srp = 32,
    }

    [Flags]
    internal enum E
    {
        Aes128 = 1 << 0, Aes256 = 1 << 1, AesGcm128 = 1 << 2, AesGcm256 = 1 << 3, AesCcm128 = 1 << 4, AesCcm256 = 1 << 5,
        AesCcm8_128 = 1 << 6, AesCcm8_256 = 1 << 7, ChaCha20 = 1 << 8, Camellia128 = 1 << 9, Camellia256 = 1 << 10,
        AriaGcm128 = 1 << 11, AriaGcm256 = 1 << 12, Null = 1 << 13, TripleDes = 1 << 14, Rc4 = 1 << 15, Rc2 = 1 << 16,
        Idea = 1 << 17, Seed = 1 << 18, Gost = 1 << 19,
    }

    [Flags]
    internal enum M
    {
        Md5 = 1, Sha1 = 2, Sha256 = 4, Sha384 = 8, Aead = 16, Gost = 32,
    }

    internal enum V
    {
        None = 0, Ssl3 = 0x300, Tls1 = 0x301, Tls12 = 0x303,
    }

    [Flags]
    internal enum S
    {
        StrongNone = 1, Low = 2, Medium = 4, High = 8, Fips = 16, NotDefault = 32,
    }

    private const S StrongMask = S.StrongNone | S.Low | S.Medium | S.High | S.Fips;
    private const S DefaultMask = S.NotDefault;
    private const E AesGcm = E.AesGcm128 | E.AesGcm256;
    private const E Aes = E.Aes128 | E.Aes256 | AesGcm | E.AesCcm128 | E.AesCcm256 | E.AesCcm8_128 | E.AesCcm8_256;
    private const E Cbc = E.Aes128 | E.Aes256 | E.Camellia128 | E.Camellia256 | E.TripleDes | E.Rc2 | E.Idea | E.Seed;
    private const K AnyPsk = K.Psk | K.RsaPsk | K.EcdhePsk | K.DhePsk;

    internal sealed record Cipher(int Id, string Name, V MinTls, K Kx, A Auth, E Enc, M Mac, int Bits, S Strength)
    {
        public TlsCipherSuite Suite => (TlsCipherSuite)Id;

        /// <summary>The IANA name, which OpenSSL also accepts in cipher strings.</summary>
        public string StandardName { get; } = Enum.GetName((TlsCipherSuite)Id) ?? "";
    }

    private sealed record Alias(string Name, K Kx = 0, A Auth = 0, E Enc = 0, M Mac = 0, V MinTls = V.None, S Strength = 0);

    /// <summary>The result of evaluating a cipher string.</summary>
    internal sealed record Result(IReadOnlyList<Cipher> Ciphers, int? SecurityLevel, IReadOnlyList<string> UnknownTerms)
    {
        /// <summary>The ciphers left after applying the <c>@SECLEVEL</c> cipher restrictions (when one was given).</summary>
        public IEnumerable<Cipher> Permitted => SecurityLevel is { } level ? Ciphers.Where(c => Allowed(c, level)) : Ciphers;
    }

    private const string DefaultList = "ALL:!COMPLEMENTOFDEFAULT:!eNULL";

    /// <summary>Evaluates <paramref name="rules"/>; throws <see cref="FormatException"/> for invalid syntax or an empty result.</summary>
    public static Result Evaluate(string rules)
    {
        LinkedList<Entry> list = DefaultOrder();
        int? level = null;
        List<string> unknown = [];
        string rest = rules;
        if (rest.StartsWith("DEFAULT", StringComparison.Ordinal))
        {
            Process(DefaultList, list, ref level, unknown);
            rest = rest[7..];
            if (rest.StartsWith(':'))
            {
                rest = rest[1..];
            }
        }

        if (rest.Length > 0)
        {
            Process(rest, list, ref level, unknown);
        }

        Cipher[] result = [.. list.Where(e => e.Active).Select(e => e.Cipher)];
        return result.Length == 0 ? throw new FormatException("no cipher match") : new Result(result, level, unknown);
    }

    private sealed class Entry(Cipher cipher)
    {
        public Cipher Cipher { get; } = cipher;

        public bool Active { get; set; }
    }

    private enum Rule
    {
        Add,
        Delete,
        Order,
        Kill,
        Bump,
        Special,
    }

    private static LinkedList<Entry> DefaultOrder()
    {
        var list = new LinkedList<Entry>(Table.Select(c => new Entry(c)));
        void Apply(Rule rule, K kx = 0, A auth = 0, E enc = 0, M mac = 0, V tls = V.None) =>
            ApplyRule(list, rule, new Pattern(0, kx, auth, enc, mac, tls, 0), -1);

        // Mirrors ssl_create_cipher_list() in OpenSSL's ssl/ssl_ciph.c.
        Apply(Rule.Add, kx: K.Ecdhe, auth: A.Ecdsa);
        Apply(Rule.Add, kx: K.Ecdhe);
        Apply(Rule.Delete, kx: K.Ecdhe);
        Apply(Rule.Add, enc: AesGcm);
        Apply(Rule.Add, enc: E.ChaCha20);
        Apply(Rule.Add, enc: Aes ^ AesGcm);
        Apply(Rule.Add);
        Apply(Rule.Order, mac: M.Md5);
        Apply(Rule.Order, auth: A.Null);
        Apply(Rule.Order, kx: K.Rsa);
        Apply(Rule.Order, kx: K.Psk);
        Apply(Rule.Order, enc: E.Rc4);
        StrengthSort(list);
        Apply(Rule.Bump, tls: V.Tls12);
        Apply(Rule.Bump, mac: M.Aead);
        Apply(Rule.Bump, kx: K.Dhe | K.Ecdhe);
        Apply(Rule.Bump, kx: K.Dhe | K.Ecdhe, mac: M.Aead);
        Apply(Rule.Delete);
        return list;
    }

    private readonly record struct Pattern(int Id, K Kx, A Auth, E Enc, M Mac, V Tls, S Strength)
    {
        public bool Matches(Cipher c) =>
            (Id == 0 || Id == c.Id) &&
            (Kx == 0 || (Kx & c.Kx) != 0) &&
            (Auth == 0 || (Auth & c.Auth) != 0) &&
            (Enc == 0 || (Enc & c.Enc) != 0) &&
            (Mac == 0 || (Mac & c.Mac) != 0) &&
            (Tls == V.None || Tls == c.MinTls) &&
            ((Strength & StrongMask) == 0 || (Strength & StrongMask & c.Strength) != 0) &&
            ((Strength & DefaultMask) == 0 || (Strength & DefaultMask & c.Strength) != 0);
    }

    private static void ApplyRule(LinkedList<Entry> list, Rule rule, Pattern pattern, int strengthBits)
    {
        bool reverse = rule is Rule.Delete or Rule.Bump;
        LinkedListNode<Entry>[] snapshot = [.. Nodes(list)];
        if (reverse)
        {
            Array.Reverse(snapshot);
        }

        foreach (LinkedListNode<Entry> node in snapshot)
        {
            Entry entry = node.Value;
            if (strengthBits >= 0 ? entry.Cipher.Bits != strengthBits : !pattern.Matches(entry.Cipher))
            {
                continue;
            }

            switch (rule)
            {
                case Rule.Add when !entry.Active:
                    MoveLast(list, node);
                    entry.Active = true;
                    break;
                case Rule.Order when entry.Active:
                    MoveLast(list, node);
                    break;
                case Rule.Delete when entry.Active:
                    MoveFirst(list, node);
                    entry.Active = false;
                    break;
                case Rule.Bump when entry.Active:
                    MoveFirst(list, node);
                    break;
                case Rule.Kill:
                    list.Remove(node);
                    break;
            }
        }
    }

    private static IEnumerable<LinkedListNode<Entry>> Nodes(LinkedList<Entry> list)
    {
        for (LinkedListNode<Entry>? node = list.First; node is not null; node = node.Next)
        {
            yield return node;
        }
    }

    private static void MoveLast(LinkedList<Entry> list, LinkedListNode<Entry> node)
    {
        list.Remove(node);
        list.AddLast(node);
    }

    private static void MoveFirst(LinkedList<Entry> list, LinkedListNode<Entry> node)
    {
        list.Remove(node);
        list.AddFirst(node);
    }

    private static void StrengthSort(LinkedList<Entry> list)
    {
        int[] bits = [.. list.Where(e => e.Active).Select(e => e.Cipher.Bits).Distinct().OrderDescending()];
        foreach (int b in bits)
        {
            ApplyRule(list, Rule.Order, default, b);
        }
    }

    private static bool IsSeparator(char c) => c is ':' or ' ' or ';' or ',';

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '=';

    private static void Process(string text, LinkedList<Entry> list, ref int? level, List<string> unknown)
    {
        int i = 0;
        while (i < text.Length)
        {
            char ch = text[i];
            Rule rule = ch switch
            {
                '-' => Rule.Delete,
                '+' => Rule.Order,
                '!' => Rule.Kill,
                '@' => Rule.Special,
                _ => Rule.Add,
            };
            if (rule != Rule.Add)
            {
                i++;
            }

            if (IsSeparator(ch))
            {
                i++;
                continue;
            }

            K kx = 0;
            A auth = 0;
            E enc = 0;
            M mac = 0;
            V tls = V.None;
            S strength = 0;
            int id = 0;
            bool found;
            while (true)
            {
                int start = i;
                while (i < text.Length && IsNameChar(text[i]))
                {
                    i++;
                }

                if (i == start)
                {
                    throw new FormatException($"invalid cipher list command at \"{text[start..]}\"");
                }

                string word = text[start..i];
                if (rule == Rule.Special)
                {
                    if (word == "STRENGTH")
                    {
                        StrengthSort(list);
                    }
                    else if (word.Length == 10 && word.StartsWith("SECLEVEL=", StringComparison.Ordinal) && word[9] is >= '0' and <= '5')
                    {
                        level = word[9] - '0';
                    }
                    else
                    {
                        throw new FormatException($"invalid cipher list command \"@{word}\"");
                    }

                    while (i < text.Length && !IsSeparator(text[i]))
                    {
                        i++;
                    }

                    found = false;
                    break;
                }

                bool multi = i < text.Length && text[i] == '+';
                if (multi)
                {
                    i++;
                }

                if (!TryLookup(word, out Alias? alias, out Cipher? cipher))
                {
                    unknown.Add(word);
                    found = false;
                    break;
                }

                found = true;
                K aKx = cipher?.Kx ?? alias!.Kx;
                A aAuth = cipher?.Auth ?? alias!.Auth;
                E aEnc = cipher?.Enc ?? alias!.Enc;
                M aMac = cipher?.Mac ?? alias!.Mac;
                S aStrength = cipher?.Strength ?? alias!.Strength;
                if (!Combine(ref kx, aKx) || !Combine(ref auth, aAuth) || !Combine(ref enc, aEnc) || !Combine(ref mac, aMac) ||
                    !CombineStrength(ref strength, aStrength, StrongMask) || !CombineStrength(ref strength, aStrength, DefaultMask))
                {
                    found = false;
                    break;
                }

                if (cipher is not null)
                {
                    // An explicit suite's protocol version is not part of the search pattern.
                    id = cipher.Id;
                }
                else if (alias!.MinTls != V.None)
                {
                    if (tls != V.None && tls != alias.MinTls)
                    {
                        found = false;
                        break;
                    }

                    tls = alias.MinTls;
                }

                if (!multi)
                {
                    break;
                }
            }

            if (found)
            {
                ApplyRule(list, rule, new Pattern(id, kx, auth, enc, mac, tls, strength), -1);
            }
            else
            {
                while (i < text.Length && !IsSeparator(text[i]))
                {
                    i++;
                }
            }
        }
    }

    private static bool Combine<T>(ref T current, T value) where T : struct, Enum
    {
        long add = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        if (add == 0)
        {
            return true;
        }

        long existing = Convert.ToInt64(current, System.Globalization.CultureInfo.InvariantCulture);
        long combined = existing == 0 ? add : existing & add;
        current = (T)Enum.ToObject(typeof(T), combined);
        return combined != 0;
    }

    private static bool CombineStrength(ref S current, S value, S mask)
    {
        if ((value & mask) == 0)
        {
            return true;
        }

        if ((current & mask) == 0)
        {
            current |= value & mask;
            return true;
        }

        current &= (value & mask) | ~mask;
        return (current & mask) != 0;
    }

    private static bool TryLookup(string word, out Alias? alias, out Cipher? cipher)
    {
        cipher = Table.FirstOrDefault(c => c.Name == word || c.StandardName == word);
        alias = cipher is null ? Aliases.FirstOrDefault(a => a.Name == word) : null;
        return cipher is not null || alias is not null;
    }

    /// <summary>The cipher restrictions of an OpenSSL security level (key-size limits are left to the TLS provider).</summary>
    private static bool Allowed(Cipher c, int level)
    {
        int minimum = level switch { 0 => 0, 1 => 80, 2 => 112, 3 => 128, 4 => 192, _ => 256 };
        if (c.Bits < minimum || (level >= 1 && c.Enc.HasFlag(E.Rc4)) || (level >= 1 && c.Enc.HasFlag(E.Null)))
        {
            return false;
        }

        if (level >= 3 && (c.Kx & (K.Dhe | K.Ecdhe | K.DhePsk | K.EcdhePsk)) == 0)
        {
            return false;
        }

        return level < 4 || !c.Mac.HasFlag(M.Sha1);
    }

    private static readonly Alias[] Aliases =
    [
        new("ALL", Enc: ~E.Null),
        new("COMPLEMENTOFALL", Enc: E.Null),
        new("COMPLEMENTOFDEFAULT", Strength: S.NotDefault),
        new("kRSA", Kx: K.Rsa),
        new("kEDH", Kx: K.Dhe),
        new("kDHE", Kx: K.Dhe),
        new("DH", Kx: K.Dhe),
        new("kEECDH", Kx: K.Ecdhe),
        new("kECDHE", Kx: K.Ecdhe),
        new("ECDH", Kx: K.Ecdhe),
        new("kPSK", Kx: K.Psk),
        new("kRSAPSK", Kx: K.RsaPsk),
        new("kECDHEPSK", Kx: K.EcdhePsk),
        new("kDHEPSK", Kx: K.DhePsk),
        new("kSRP", Kx: K.Srp),
        new("aRSA", Auth: A.Rsa),
        new("aDSS", Auth: A.Dss),
        new("DSS", Auth: A.Dss),
        new("aNULL", Auth: A.Null),
        new("aECDSA", Auth: A.Ecdsa),
        new("ECDSA", Auth: A.Ecdsa),
        new("aPSK", Auth: A.Psk),
        new("aSRP", Auth: A.Srp),
        new("EDH", Kx: K.Dhe, Auth: ~A.Null),
        new("DHE", Kx: K.Dhe, Auth: ~A.Null),
        new("EECDH", Kx: K.Ecdhe, Auth: ~A.Null),
        new("ECDHE", Kx: K.Ecdhe, Auth: ~A.Null),
        new("NULL", Enc: E.Null),
        new("RSA", Kx: K.Rsa, Auth: A.Rsa),
        new("ADH", Kx: K.Dhe, Auth: A.Null),
        new("AECDH", Kx: K.Ecdhe, Auth: A.Null),
        new("PSK", Kx: AnyPsk),
        new("SRP", Kx: K.Srp),
        new("3DES", Enc: E.TripleDes),
        new("RC4", Enc: E.Rc4),
        new("RC2", Enc: E.Rc2),
        new("IDEA", Enc: E.Idea),
        new("SEED", Enc: E.Seed),
        new("eNULL", Enc: E.Null),
        new("GOST", Enc: E.Gost),
        new("AES128", Enc: E.Aes128 | E.AesGcm128 | E.AesCcm128 | E.AesCcm8_128),
        new("AES256", Enc: E.Aes256 | E.AesGcm256 | E.AesCcm256 | E.AesCcm8_256),
        new("AES", Enc: Aes),
        new("AESGCM", Enc: AesGcm),
        new("AESCCM", Enc: E.AesCcm128 | E.AesCcm256 | E.AesCcm8_128 | E.AesCcm8_256),
        new("AESCCM8", Enc: E.AesCcm8_128 | E.AesCcm8_256),
        new("CAMELLIA128", Enc: E.Camellia128),
        new("CAMELLIA256", Enc: E.Camellia256),
        new("CAMELLIA", Enc: E.Camellia128 | E.Camellia256),
        new("CHACHA20", Enc: E.ChaCha20),
        new("ARIA", Enc: E.AriaGcm128 | E.AriaGcm256),
        new("ARIAGCM", Enc: E.AriaGcm128 | E.AriaGcm256),
        new("ARIA128", Enc: E.AriaGcm128),
        new("ARIA256", Enc: E.AriaGcm256),
        new("CBC", Enc: Cbc),
        new("MD5", Mac: M.Md5),
        new("SHA1", Mac: M.Sha1),
        new("SHA", Mac: M.Sha1),
        new("SHA256", Mac: M.Sha256),
        new("SHA384", Mac: M.Sha384),
        new("GOST94", Mac: M.Gost),
        new("GOST89MAC", Mac: M.Gost),
        new("SSLv3", MinTls: V.Ssl3),
        new("TLSv1", MinTls: V.Tls1),
        new("TLSv1.0", MinTls: V.Tls1),
        new("TLSv1.2", MinTls: V.Tls12),
        new("LOW", Strength: S.Low),
        new("MEDIUM", Strength: S.Medium),
        new("HIGH", Strength: S.High),
        new("FIPS", Enc: ~E.Null, Strength: S.Fips),
    ];

    /// <summary>TLS 1.2-and-earlier suites of a default OpenSSL 3/4 build, in OpenSSL's default preference order. Bits are OpenSSL's strength bits (CCM8 counts as 64).</summary>
    internal static readonly Cipher[] Table =
    [
        new(0xC02C, "ECDHE-ECDSA-AES256-GCM-SHA384", V.Tls12, K.Ecdhe, A.Ecdsa, E.AesGcm256, M.Aead, 256, S.High),
        new(0xC030, "ECDHE-RSA-AES256-GCM-SHA384", V.Tls12, K.Ecdhe, A.Rsa, E.AesGcm256, M.Aead, 256, S.High),
        new(0x00A3, "DHE-DSS-AES256-GCM-SHA384", V.Tls12, K.Dhe, A.Dss, E.AesGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0x009F, "DHE-RSA-AES256-GCM-SHA384", V.Tls12, K.Dhe, A.Rsa, E.AesGcm256, M.Aead, 256, S.High),
        new(0xCCA9, "ECDHE-ECDSA-CHACHA20-POLY1305", V.Tls12, K.Ecdhe, A.Ecdsa, E.ChaCha20, M.Aead, 256, S.High),
        new(0xCCA8, "ECDHE-RSA-CHACHA20-POLY1305", V.Tls12, K.Ecdhe, A.Rsa, E.ChaCha20, M.Aead, 256, S.High),
        new(0xCCAA, "DHE-RSA-CHACHA20-POLY1305", V.Tls12, K.Dhe, A.Rsa, E.ChaCha20, M.Aead, 256, S.High),
        new(0xC0AD, "ECDHE-ECDSA-AES256-CCM", V.Tls12, K.Ecdhe, A.Ecdsa, E.AesCcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC09F, "DHE-RSA-AES256-CCM", V.Tls12, K.Dhe, A.Rsa, E.AesCcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC05D, "ECDHE-ECDSA-ARIA256-GCM-SHA384", V.Tls12, K.Ecdhe, A.Ecdsa, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC061, "ECDHE-ARIA256-GCM-SHA384", V.Tls12, K.Ecdhe, A.Rsa, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC057, "DHE-DSS-ARIA256-GCM-SHA384", V.Tls12, K.Dhe, A.Dss, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC053, "DHE-RSA-ARIA256-GCM-SHA384", V.Tls12, K.Dhe, A.Rsa, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0x00A7, "ADH-AES256-GCM-SHA384", V.Tls12, K.Dhe, A.Null, E.AesGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC02B, "ECDHE-ECDSA-AES128-GCM-SHA256", V.Tls12, K.Ecdhe, A.Ecdsa, E.AesGcm128, M.Aead, 128, S.High),
        new(0xC02F, "ECDHE-RSA-AES128-GCM-SHA256", V.Tls12, K.Ecdhe, A.Rsa, E.AesGcm128, M.Aead, 128, S.High),
        new(0x00A2, "DHE-DSS-AES128-GCM-SHA256", V.Tls12, K.Dhe, A.Dss, E.AesGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0x009E, "DHE-RSA-AES128-GCM-SHA256", V.Tls12, K.Dhe, A.Rsa, E.AesGcm128, M.Aead, 128, S.High),
        new(0xC0AC, "ECDHE-ECDSA-AES128-CCM", V.Tls12, K.Ecdhe, A.Ecdsa, E.AesCcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC09E, "DHE-RSA-AES128-CCM", V.Tls12, K.Dhe, A.Rsa, E.AesCcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC05C, "ECDHE-ECDSA-ARIA128-GCM-SHA256", V.Tls12, K.Ecdhe, A.Ecdsa, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC060, "ECDHE-ARIA128-GCM-SHA256", V.Tls12, K.Ecdhe, A.Rsa, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC056, "DHE-DSS-ARIA128-GCM-SHA256", V.Tls12, K.Dhe, A.Dss, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC052, "DHE-RSA-ARIA128-GCM-SHA256", V.Tls12, K.Dhe, A.Rsa, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0x00A6, "ADH-AES128-GCM-SHA256", V.Tls12, K.Dhe, A.Null, E.AesGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC0AF, "ECDHE-ECDSA-AES256-CCM8", V.Tls12, K.Ecdhe, A.Ecdsa, E.AesCcm8_256, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0AE, "ECDHE-ECDSA-AES128-CCM8", V.Tls12, K.Ecdhe, A.Ecdsa, E.AesCcm8_128, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0A3, "DHE-RSA-AES256-CCM8", V.Tls12, K.Dhe, A.Rsa, E.AesCcm8_256, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0A2, "DHE-RSA-AES128-CCM8", V.Tls12, K.Dhe, A.Rsa, E.AesCcm8_128, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC024, "ECDHE-ECDSA-AES256-SHA384", V.Tls12, K.Ecdhe, A.Ecdsa, E.Aes256, M.Sha384, 256, S.High),
        new(0xC028, "ECDHE-RSA-AES256-SHA384", V.Tls12, K.Ecdhe, A.Rsa, E.Aes256, M.Sha384, 256, S.High),
        new(0x006B, "DHE-RSA-AES256-SHA256", V.Tls12, K.Dhe, A.Rsa, E.Aes256, M.Sha256, 256, S.High),
        new(0x006A, "DHE-DSS-AES256-SHA256", V.Tls12, K.Dhe, A.Dss, E.Aes256, M.Sha256, 256, S.High | S.NotDefault),
        new(0xC073, "ECDHE-ECDSA-CAMELLIA256-SHA384", V.Tls12, K.Ecdhe, A.Ecdsa, E.Camellia256, M.Sha384, 256, S.High | S.NotDefault),
        new(0xC077, "ECDHE-RSA-CAMELLIA256-SHA384", V.Tls12, K.Ecdhe, A.Rsa, E.Camellia256, M.Sha384, 256, S.High | S.NotDefault),
        new(0x00C4, "DHE-RSA-CAMELLIA256-SHA256", V.Tls12, K.Dhe, A.Rsa, E.Camellia256, M.Sha256, 256, S.High | S.NotDefault),
        new(0x00C3, "DHE-DSS-CAMELLIA256-SHA256", V.Tls12, K.Dhe, A.Dss, E.Camellia256, M.Sha256, 256, S.High | S.NotDefault),
        new(0x006D, "ADH-AES256-SHA256", V.Tls12, K.Dhe, A.Null, E.Aes256, M.Sha256, 256, S.High | S.NotDefault),
        new(0x00C5, "ADH-CAMELLIA256-SHA256", V.Tls12, K.Dhe, A.Null, E.Camellia256, M.Sha256, 256, S.High | S.NotDefault),
        new(0xC023, "ECDHE-ECDSA-AES128-SHA256", V.Tls12, K.Ecdhe, A.Ecdsa, E.Aes128, M.Sha256, 128, S.High),
        new(0xC027, "ECDHE-RSA-AES128-SHA256", V.Tls12, K.Ecdhe, A.Rsa, E.Aes128, M.Sha256, 128, S.High),
        new(0x0067, "DHE-RSA-AES128-SHA256", V.Tls12, K.Dhe, A.Rsa, E.Aes128, M.Sha256, 128, S.High),
        new(0x0040, "DHE-DSS-AES128-SHA256", V.Tls12, K.Dhe, A.Dss, E.Aes128, M.Sha256, 128, S.High | S.NotDefault),
        new(0xC072, "ECDHE-ECDSA-CAMELLIA128-SHA256", V.Tls12, K.Ecdhe, A.Ecdsa, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0xC076, "ECDHE-RSA-CAMELLIA128-SHA256", V.Tls12, K.Ecdhe, A.Rsa, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0x00BE, "DHE-RSA-CAMELLIA128-SHA256", V.Tls12, K.Dhe, A.Rsa, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0x00BD, "DHE-DSS-CAMELLIA128-SHA256", V.Tls12, K.Dhe, A.Dss, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0x006C, "ADH-AES128-SHA256", V.Tls12, K.Dhe, A.Null, E.Aes128, M.Sha256, 128, S.High | S.NotDefault),
        new(0x00BF, "ADH-CAMELLIA128-SHA256", V.Tls12, K.Dhe, A.Null, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0xC00A, "ECDHE-ECDSA-AES256-SHA", V.Tls1, K.Ecdhe, A.Ecdsa, E.Aes256, M.Sha1, 256, S.High),
        new(0xC014, "ECDHE-RSA-AES256-SHA", V.Tls1, K.Ecdhe, A.Rsa, E.Aes256, M.Sha1, 256, S.High),
        new(0x0039, "DHE-RSA-AES256-SHA", V.Ssl3, K.Dhe, A.Rsa, E.Aes256, M.Sha1, 256, S.High),
        new(0x0038, "DHE-DSS-AES256-SHA", V.Ssl3, K.Dhe, A.Dss, E.Aes256, M.Sha1, 256, S.High | S.NotDefault),
        new(0x0088, "DHE-RSA-CAMELLIA256-SHA", V.Ssl3, K.Dhe, A.Rsa, E.Camellia256, M.Sha1, 256, S.High | S.NotDefault),
        new(0x0087, "DHE-DSS-CAMELLIA256-SHA", V.Ssl3, K.Dhe, A.Dss, E.Camellia256, M.Sha1, 256, S.High | S.NotDefault),
        new(0xC019, "AECDH-AES256-SHA", V.Tls1, K.Ecdhe, A.Null, E.Aes256, M.Sha1, 256, S.High | S.NotDefault),
        new(0x003A, "ADH-AES256-SHA", V.Ssl3, K.Dhe, A.Null, E.Aes256, M.Sha1, 256, S.High | S.NotDefault),
        new(0x0089, "ADH-CAMELLIA256-SHA", V.Ssl3, K.Dhe, A.Null, E.Camellia256, M.Sha1, 256, S.High | S.NotDefault),
        new(0xC009, "ECDHE-ECDSA-AES128-SHA", V.Tls1, K.Ecdhe, A.Ecdsa, E.Aes128, M.Sha1, 128, S.High),
        new(0xC013, "ECDHE-RSA-AES128-SHA", V.Tls1, K.Ecdhe, A.Rsa, E.Aes128, M.Sha1, 128, S.High),
        new(0x0033, "DHE-RSA-AES128-SHA", V.Ssl3, K.Dhe, A.Rsa, E.Aes128, M.Sha1, 128, S.High),
        new(0x0032, "DHE-DSS-AES128-SHA", V.Ssl3, K.Dhe, A.Dss, E.Aes128, M.Sha1, 128, S.High | S.NotDefault),
        new(0x0045, "DHE-RSA-CAMELLIA128-SHA", V.Ssl3, K.Dhe, A.Rsa, E.Camellia128, M.Sha1, 128, S.High | S.NotDefault),
        new(0x0044, "DHE-DSS-CAMELLIA128-SHA", V.Ssl3, K.Dhe, A.Dss, E.Camellia128, M.Sha1, 128, S.High | S.NotDefault),
        new(0xC018, "AECDH-AES128-SHA", V.Tls1, K.Ecdhe, A.Null, E.Aes128, M.Sha1, 128, S.High | S.NotDefault),
        new(0x0034, "ADH-AES128-SHA", V.Ssl3, K.Dhe, A.Null, E.Aes128, M.Sha1, 128, S.High | S.NotDefault),
        new(0x0046, "ADH-CAMELLIA128-SHA", V.Ssl3, K.Dhe, A.Null, E.Camellia128, M.Sha1, 128, S.High | S.NotDefault),
        new(0x00AD, "RSA-PSK-AES256-GCM-SHA384", V.Tls12, K.RsaPsk, A.Rsa, E.AesGcm256, M.Aead, 256, S.High),
        new(0x00AB, "DHE-PSK-AES256-GCM-SHA384", V.Tls12, K.DhePsk, A.Psk, E.AesGcm256, M.Aead, 256, S.High),
        new(0xCCAE, "RSA-PSK-CHACHA20-POLY1305", V.Tls12, K.RsaPsk, A.Rsa, E.ChaCha20, M.Aead, 256, S.High),
        new(0xCCAD, "DHE-PSK-CHACHA20-POLY1305", V.Tls12, K.DhePsk, A.Psk, E.ChaCha20, M.Aead, 256, S.High),
        new(0xCCAC, "ECDHE-PSK-CHACHA20-POLY1305", V.Tls12, K.EcdhePsk, A.Psk, E.ChaCha20, M.Aead, 256, S.High),
        new(0xC0A7, "DHE-PSK-AES256-CCM", V.Tls12, K.DhePsk, A.Psk, E.AesCcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC06F, "RSA-PSK-ARIA256-GCM-SHA384", V.Tls12, K.RsaPsk, A.Rsa, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC06D, "DHE-PSK-ARIA256-GCM-SHA384", V.Tls12, K.DhePsk, A.Psk, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0x009D, "AES256-GCM-SHA384", V.Tls12, K.Rsa, A.Rsa, E.AesGcm256, M.Aead, 256, S.High),
        new(0xC09D, "AES256-CCM", V.Tls12, K.Rsa, A.Rsa, E.AesCcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC051, "ARIA256-GCM-SHA384", V.Tls12, K.Rsa, A.Rsa, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0x00A9, "PSK-AES256-GCM-SHA384", V.Tls12, K.Psk, A.Psk, E.AesGcm256, M.Aead, 256, S.High),
        new(0xCCAB, "PSK-CHACHA20-POLY1305", V.Tls12, K.Psk, A.Psk, E.ChaCha20, M.Aead, 256, S.High),
        new(0xC0A5, "PSK-AES256-CCM", V.Tls12, K.Psk, A.Psk, E.AesCcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0xC06B, "PSK-ARIA256-GCM-SHA384", V.Tls12, K.Psk, A.Psk, E.AriaGcm256, M.Aead, 256, S.High | S.NotDefault),
        new(0x00AC, "RSA-PSK-AES128-GCM-SHA256", V.Tls12, K.RsaPsk, A.Rsa, E.AesGcm128, M.Aead, 128, S.High),
        new(0x00AA, "DHE-PSK-AES128-GCM-SHA256", V.Tls12, K.DhePsk, A.Psk, E.AesGcm128, M.Aead, 128, S.High),
        new(0xC0A6, "DHE-PSK-AES128-CCM", V.Tls12, K.DhePsk, A.Psk, E.AesCcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC06E, "RSA-PSK-ARIA128-GCM-SHA256", V.Tls12, K.RsaPsk, A.Rsa, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC06C, "DHE-PSK-ARIA128-GCM-SHA256", V.Tls12, K.DhePsk, A.Psk, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0x009C, "AES128-GCM-SHA256", V.Tls12, K.Rsa, A.Rsa, E.AesGcm128, M.Aead, 128, S.High),
        new(0xC09C, "AES128-CCM", V.Tls12, K.Rsa, A.Rsa, E.AesCcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC050, "ARIA128-GCM-SHA256", V.Tls12, K.Rsa, A.Rsa, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0x00A8, "PSK-AES128-GCM-SHA256", V.Tls12, K.Psk, A.Psk, E.AesGcm128, M.Aead, 128, S.High),
        new(0xC0A4, "PSK-AES128-CCM", V.Tls12, K.Psk, A.Psk, E.AesCcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC06A, "PSK-ARIA128-GCM-SHA256", V.Tls12, K.Psk, A.Psk, E.AriaGcm128, M.Aead, 128, S.High | S.NotDefault),
        new(0xC0AB, "DHE-PSK-AES256-CCM8", V.Tls12, K.DhePsk, A.Psk, E.AesCcm8_256, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0AA, "DHE-PSK-AES128-CCM8", V.Tls12, K.DhePsk, A.Psk, E.AesCcm8_128, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0A1, "AES256-CCM8", V.Tls12, K.Rsa, A.Rsa, E.AesCcm8_256, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0A0, "AES128-CCM8", V.Tls12, K.Rsa, A.Rsa, E.AesCcm8_128, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0A9, "PSK-AES256-CCM8", V.Tls12, K.Psk, A.Psk, E.AesCcm8_256, M.Aead, 64, S.Medium | S.NotDefault),
        new(0xC0A8, "PSK-AES128-CCM8", V.Tls12, K.Psk, A.Psk, E.AesCcm8_128, M.Aead, 64, S.Medium | S.NotDefault),
        new(0x003D, "AES256-SHA256", V.Tls12, K.Rsa, A.Rsa, E.Aes256, M.Sha256, 256, S.High),
        new(0x00C0, "CAMELLIA256-SHA256", V.Tls12, K.Rsa, A.Rsa, E.Camellia256, M.Sha256, 256, S.High | S.NotDefault),
        new(0x003C, "AES128-SHA256", V.Tls12, K.Rsa, A.Rsa, E.Aes128, M.Sha256, 128, S.High),
        new(0x00BA, "CAMELLIA128-SHA256", V.Tls12, K.Rsa, A.Rsa, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0xC038, "ECDHE-PSK-AES256-CBC-SHA384", V.Tls1, K.EcdhePsk, A.Psk, E.Aes256, M.Sha384, 256, S.High),
        new(0xC036, "ECDHE-PSK-AES256-CBC-SHA", V.Tls1, K.EcdhePsk, A.Psk, E.Aes256, M.Sha1, 256, S.High),
        new(0xC022, "SRP-DSS-AES-256-CBC-SHA", V.Ssl3, K.Srp, A.Dss, E.Aes256, M.Sha1, 256, S.High | S.NotDefault),
        new(0xC021, "SRP-RSA-AES-256-CBC-SHA", V.Ssl3, K.Srp, A.Rsa, E.Aes256, M.Sha1, 256, S.High),
        new(0xC020, "SRP-AES-256-CBC-SHA", V.Ssl3, K.Srp, A.Srp, E.Aes256, M.Sha1, 256, S.High),
        new(0x00B7, "RSA-PSK-AES256-CBC-SHA384", V.Tls1, K.RsaPsk, A.Rsa, E.Aes256, M.Sha384, 256, S.High),
        new(0x00B3, "DHE-PSK-AES256-CBC-SHA384", V.Tls1, K.DhePsk, A.Psk, E.Aes256, M.Sha384, 256, S.High),
        new(0x0095, "RSA-PSK-AES256-CBC-SHA", V.Ssl3, K.RsaPsk, A.Rsa, E.Aes256, M.Sha1, 256, S.High),
        new(0x0091, "DHE-PSK-AES256-CBC-SHA", V.Ssl3, K.DhePsk, A.Psk, E.Aes256, M.Sha1, 256, S.High),
        new(0xC09B, "ECDHE-PSK-CAMELLIA256-SHA384", V.Tls1, K.EcdhePsk, A.Psk, E.Camellia256, M.Sha384, 256, S.High | S.NotDefault),
        new(0xC099, "RSA-PSK-CAMELLIA256-SHA384", V.Tls1, K.RsaPsk, A.Rsa, E.Camellia256, M.Sha384, 256, S.High | S.NotDefault),
        new(0xC097, "DHE-PSK-CAMELLIA256-SHA384", V.Tls1, K.DhePsk, A.Psk, E.Camellia256, M.Sha384, 256, S.High | S.NotDefault),
        new(0x0035, "AES256-SHA", V.Ssl3, K.Rsa, A.Rsa, E.Aes256, M.Sha1, 256, S.High),
        new(0x0084, "CAMELLIA256-SHA", V.Ssl3, K.Rsa, A.Rsa, E.Camellia256, M.Sha1, 256, S.High | S.NotDefault),
        new(0x00AF, "PSK-AES256-CBC-SHA384", V.Tls1, K.Psk, A.Psk, E.Aes256, M.Sha384, 256, S.High),
        new(0x008D, "PSK-AES256-CBC-SHA", V.Ssl3, K.Psk, A.Psk, E.Aes256, M.Sha1, 256, S.High),
        new(0xC095, "PSK-CAMELLIA256-SHA384", V.Tls1, K.Psk, A.Psk, E.Camellia256, M.Sha384, 256, S.High | S.NotDefault),
        new(0xC037, "ECDHE-PSK-AES128-CBC-SHA256", V.Tls1, K.EcdhePsk, A.Psk, E.Aes128, M.Sha256, 128, S.High),
        new(0xC035, "ECDHE-PSK-AES128-CBC-SHA", V.Tls1, K.EcdhePsk, A.Psk, E.Aes128, M.Sha1, 128, S.High),
        new(0xC01F, "SRP-DSS-AES-128-CBC-SHA", V.Ssl3, K.Srp, A.Dss, E.Aes128, M.Sha1, 128, S.High | S.NotDefault),
        new(0xC01E, "SRP-RSA-AES-128-CBC-SHA", V.Ssl3, K.Srp, A.Rsa, E.Aes128, M.Sha1, 128, S.High),
        new(0xC01D, "SRP-AES-128-CBC-SHA", V.Ssl3, K.Srp, A.Srp, E.Aes128, M.Sha1, 128, S.High),
        new(0x00B6, "RSA-PSK-AES128-CBC-SHA256", V.Tls1, K.RsaPsk, A.Rsa, E.Aes128, M.Sha256, 128, S.High),
        new(0x00B2, "DHE-PSK-AES128-CBC-SHA256", V.Tls1, K.DhePsk, A.Psk, E.Aes128, M.Sha256, 128, S.High),
        new(0x0094, "RSA-PSK-AES128-CBC-SHA", V.Ssl3, K.RsaPsk, A.Rsa, E.Aes128, M.Sha1, 128, S.High),
        new(0x0090, "DHE-PSK-AES128-CBC-SHA", V.Ssl3, K.DhePsk, A.Psk, E.Aes128, M.Sha1, 128, S.High),
        new(0xC09A, "ECDHE-PSK-CAMELLIA128-SHA256", V.Tls1, K.EcdhePsk, A.Psk, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0xC098, "RSA-PSK-CAMELLIA128-SHA256", V.Tls1, K.RsaPsk, A.Rsa, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0xC096, "DHE-PSK-CAMELLIA128-SHA256", V.Tls1, K.DhePsk, A.Psk, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0x002F, "AES128-SHA", V.Ssl3, K.Rsa, A.Rsa, E.Aes128, M.Sha1, 128, S.High),
        new(0x0041, "CAMELLIA128-SHA", V.Ssl3, K.Rsa, A.Rsa, E.Camellia128, M.Sha1, 128, S.High | S.NotDefault),
        new(0x00AE, "PSK-AES128-CBC-SHA256", V.Tls1, K.Psk, A.Psk, E.Aes128, M.Sha256, 128, S.High),
        new(0x008C, "PSK-AES128-CBC-SHA", V.Ssl3, K.Psk, A.Psk, E.Aes128, M.Sha1, 128, S.High),
        new(0xC094, "PSK-CAMELLIA128-SHA256", V.Tls1, K.Psk, A.Psk, E.Camellia128, M.Sha256, 128, S.High | S.NotDefault),
        new(0xC006, "ECDHE-ECDSA-NULL-SHA", V.Tls1, K.Ecdhe, A.Ecdsa, E.Null, M.Sha1, 0, S.StrongNone),
        new(0xC010, "ECDHE-RSA-NULL-SHA", V.Tls1, K.Ecdhe, A.Rsa, E.Null, M.Sha1, 0, S.StrongNone),
        new(0xC015, "AECDH-NULL-SHA", V.Tls1, K.Ecdhe, A.Null, E.Null, M.Sha1, 0, S.StrongNone),
        new(0x003B, "NULL-SHA256", V.Tls12, K.Rsa, A.Rsa, E.Null, M.Sha256, 0, S.StrongNone),
        new(0xC03B, "ECDHE-PSK-NULL-SHA384", V.Tls1, K.EcdhePsk, A.Psk, E.Null, M.Sha384, 0, S.StrongNone),
        new(0xC03A, "ECDHE-PSK-NULL-SHA256", V.Tls1, K.EcdhePsk, A.Psk, E.Null, M.Sha256, 0, S.StrongNone),
        new(0xC039, "ECDHE-PSK-NULL-SHA", V.Tls1, K.EcdhePsk, A.Psk, E.Null, M.Sha1, 0, S.StrongNone),
        new(0x00B9, "RSA-PSK-NULL-SHA384", V.Tls1, K.RsaPsk, A.Rsa, E.Null, M.Sha384, 0, S.StrongNone),
        new(0x00B8, "RSA-PSK-NULL-SHA256", V.Tls1, K.RsaPsk, A.Rsa, E.Null, M.Sha256, 0, S.StrongNone),
        new(0x00B5, "DHE-PSK-NULL-SHA384", V.Tls1, K.DhePsk, A.Psk, E.Null, M.Sha384, 0, S.StrongNone),
        new(0x00B4, "DHE-PSK-NULL-SHA256", V.Tls1, K.DhePsk, A.Psk, E.Null, M.Sha256, 0, S.StrongNone),
        new(0x002E, "RSA-PSK-NULL-SHA", V.Ssl3, K.RsaPsk, A.Rsa, E.Null, M.Sha1, 0, S.StrongNone),
        new(0x002D, "DHE-PSK-NULL-SHA", V.Ssl3, K.DhePsk, A.Psk, E.Null, M.Sha1, 0, S.StrongNone),
        new(0x0002, "NULL-SHA", V.Ssl3, K.Rsa, A.Rsa, E.Null, M.Sha1, 0, S.StrongNone),
        new(0x0001, "NULL-MD5", V.Ssl3, K.Rsa, A.Rsa, E.Null, M.Md5, 0, S.StrongNone),
        new(0x00B1, "PSK-NULL-SHA384", V.Tls1, K.Psk, A.Psk, E.Null, M.Sha384, 0, S.StrongNone),
        new(0x00B0, "PSK-NULL-SHA256", V.Tls1, K.Psk, A.Psk, E.Null, M.Sha256, 0, S.StrongNone),
        new(0x002C, "PSK-NULL-SHA", V.Ssl3, K.Psk, A.Psk, E.Null, M.Sha1, 0, S.StrongNone),
    ];
}
