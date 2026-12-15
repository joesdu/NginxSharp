using System.Net.Security;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NginxSharp.Server.Util;

/// <summary>Reads the cipher suites Schannel currently enables (the system policy that <c>Get-TlsCipherSuite</c> shows).</summary>
[SupportedOSPlatform("windows")]
internal static partial class SchannelCipherSuites
{
    private const uint CryptLocal = 1;
    private const uint NcryptSchannelInterface = 0x00010002;

    private static readonly Lazy<string[]> Cached = new(Read);

    public static IReadOnlyList<string> Enabled => Cached.Value;

    /// <summary>Maps a Schannel suite name to the IANA suite; older Windows releases append the ECDHE curve.</summary>
    public static TlsCipherSuite? Parse(string name)
    {
        foreach (string suffix in (string[])["_P256", "_P384", "_P521"])
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                name = name[..^suffix.Length];
            }
        }

        return Enum.TryParse(name, ignoreCase: false, out TlsCipherSuite suite) && Enum.IsDefined(suite) ? suite : null;
    }

    private static string[] Read()
    {
        uint size = 0;
        IntPtr buffer = IntPtr.Zero;
        int status = BCryptEnumContextFunctions(CryptLocal, "SSL", NcryptSchannelInterface, ref size, ref buffer);
        if (status != 0)
        {
            throw new InvalidOperationException($"BCryptEnumContextFunctions failed (0x{status:X8})");
        }

        try
        {
            // CRYPT_CONTEXT_FUNCTIONS { ULONG cFunctions; PWSTR* rgpszFunctions; }
            int count = Marshal.ReadInt32(buffer);
            IntPtr names = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            string[] result = new string[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, i * IntPtr.Size)) ?? "";
            }

            return result;
        }
        finally
        {
            BCryptFreeBuffer(buffer);
        }
    }

    [LibraryImport("bcrypt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int BCryptEnumContextFunctions(uint table, string context, uint providerInterface, ref uint size, ref IntPtr buffer);

    [LibraryImport("bcrypt.dll")]
    private static partial void BCryptFreeBuffer(IntPtr buffer);
}
