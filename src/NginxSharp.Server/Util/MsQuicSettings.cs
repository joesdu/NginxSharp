using System.Net.Quic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NginxSharp.Server.Util;

/// <summary>
/// Process-wide MsQuic settings that System.Net.Quic does not expose. They are applied through MsQuic's own API table
/// on the library System.Net.Quic has loaded, so they reach Kestrel's listeners.
/// </summary>
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal static unsafe class MsQuicSettings
{
    /// <summary>QUIC_PARAM_GLOBAL_RETRY_MEMORY_PERCENT: handshake memory share above which new connections must validate their address.</summary>
    private const uint RetryMemoryPercentParam = 0x01000000;
    private const ushort DefaultRetryMemoryPercent = 65;
    private const uint ApiVersion = 2;

    private static readonly Lock Gate = new();
    private static nint _api;

    /// <summary>
    /// <c>quic_retry on</c>: send a Retry to every new connection (memory limit 0%); off restores MsQuic's default.
    /// Returns an error message when MsQuic cannot be configured.
    /// </summary>
    public static string? SetRetry(bool always)
    {
        lock (Gate)
        {
            if (Open() is { } error)
            {
                return error;
            }

            ushort value = always ? (ushort)0 : DefaultRetryMemoryPercent;
            var setParam = (delegate* unmanaged[Cdecl]<nint, uint, uint, void*, int>)((nint*)_api)[3];
            int status = setParam(0, RetryMemoryPercentParam, sizeof(ushort), &value);
            return status != 0 ? $"MsQuic rejected the retry setting (status 0x{status:X8})" : RetryMemoryPercent == value ? null : "MsQuic did not apply the retry setting";
        }
    }

    /// <summary>The current retry threshold, or -1 when MsQuic is unavailable.</summary>
    public static int RetryMemoryPercent
    {
        get
        {
            lock (Gate)
            {
                if (Open() is not null)
                {
                    return -1;
                }

                ushort value = 0;
                uint length = sizeof(ushort);
                var getParam = (delegate* unmanaged[Cdecl]<nint, uint, uint*, void*, int>)((nint*)_api)[4];
                return getParam(0, RetryMemoryPercentParam, &length, &value) == 0 ? value : -1;
            }
        }
    }

    private static string? Open()
    {
        if (_api != 0)
        {
            return null;
        }

        // Let System.Net.Quic load its MsQuic first; the same name then resolves to that module, not another copy.
        if (!QuicListener.IsSupported)
        {
            return "QUIC is not supported on this system";
        }

        Assembly quic = typeof(QuicListener).Assembly;
        string[] names = OperatingSystem.IsWindows() ? ["msquic.dll"] : OperatingSystem.IsMacOS() ? ["libmsquic.2.dylib", "libmsquic.dylib"] : ["libmsquic.so.2", "libmsquic.so"];
        foreach (string name in names)
        {
            if (NativeLibrary.TryLoad(name, quic, DllImportSearchPath.AssemblyDirectory, out nint library) ||
                NativeLibrary.TryLoad(name, out library))
            {
                if (!NativeLibrary.TryGetExport(library, "MsQuicOpenVersion", out nint open))
                {
                    return $"\"{name}\" does not export MsQuicOpenVersion";
                }

                nint api;
                int status = ((delegate* unmanaged[Cdecl]<uint, nint*, int>)open)(ApiVersion, &api);
                if (status != 0 || api == 0)
                {
                    return $"MsQuicOpenVersion failed (status 0x{status:X8})";
                }

                // Kept open for the life of the process: closing the last reference would reset the library.
                _api = api;
                return null;
            }
        }

        return "the MsQuic library could not be loaded";
    }
}
