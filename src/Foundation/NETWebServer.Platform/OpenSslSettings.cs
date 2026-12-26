using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace NETWebServer.Platform;

/// <summary>
/// Settings of OpenSSL on Linux that .NET does not offer. OpenSSL can report each new TLS context, also
/// those that .NET makes, and they are set there. When a library or a function is missing, the server
/// works without them.
/// </summary>
public static unsafe class OpenSslSettings
{
    // From the public OpenSSL headers. The values are the same in OpenSSL 1.1.1, 3 and 4.
    private const int ClassTlsContext = 1;
    private const int ControlMode = 33;
    private const int ReleaseBuffers = 0x10;
    private const uint PreferServerCiphers = 1u << 22;
    private const int Continue = 1;

    private static readonly Lazy<bool> Applied = new(Start);

    // OpenSSL passes nothing to its callbacks that could lead to an object.
    private static readonly OpenSslState State = new();

    /// <summary>How many TLS contexts release their buffers.</summary>
    public static long SmallTlsContexts => Interlocked.Read(ref State.Contexts);

    /// <summary>
    /// Call it before the first encrypted connection. It is for all parts of the process. OpenSSL then
    /// <list type="bullet">
    /// <item>frees the two 16 KB buffers of a TLS connection while the connection waits,</item>
    /// <item>lets the client's order decide about the cipher (<see cref="IsOrderSafe"/>). Clients whose
    /// processor has no AES put ChaCha20 first. .NET always insists on AES-256, and its own setting for
    /// ciphers would end the use of earlier sessions.</item>
    /// </list>
    /// </summary>
    /// <returns>False when this system has no OpenSSL or the options cannot be set.</returns>
    public static bool Apply() => Applied.Value;

    /// <summary>
    /// Whether a client's order may decide: it names every cipher that is both authenticated and has
    /// forward secrecy before any other. A client that prefers an old one gets the server's order.
    /// </summary>
    /// <param name="ciphers">The list from the client's first message, two bytes for each.</param>
    public static bool IsOrderSafe(ReadOnlySpan<byte> ciphers)
    {
        bool sawOther = false;
        for (; ciphers.Length >= 2; ciphers = ciphers[2..])
        {
            int cipher = BinaryPrimitives.ReadUInt16BigEndian(ciphers);
            bool isStrong = cipher is (>= 0x1301 and <= 0x1305) // TLS 1.3
                or (>= 0xC02B and <= 0xC02C) or (>= 0xC02F and <= 0xC030) // ECDHE with AES-GCM
                or (>= 0xCCA8 and <= 0xCCAA) // ECDHE and DHE with ChaCha20
                or 0x009E or 0x009F; // DHE with AES-GCM
            if (isStrong && sawOther)
            {
                return false;
            }

            // Values such as 0x1A1A only test the server (RFC 8701), and two others are signals.
            bool isCipher = (cipher & 0x0F0F) != 0x0A0A && cipher is not (0x00FF or 0x5600);
            sawOther |= isCipher && !isStrong;
        }

        return true;
    }

    private static bool Start()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            return LoadedOpenSsl() is { } path
                && NativeLibrary.TryLoad(path, out nint library)
                && Watch(library);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or TypeInitializationException or DllNotFoundException)
        {
            return false;
        }
    }

    private static bool Watch(nint library)
    {
        if (!NativeLibrary.TryGetExport(library, "SSL_CTX_ctrl", out nint control)
            || !NativeLibrary.TryGetExport(library, "SSL_CTX_set_client_hello_cb", out nint onHello)
            || !NativeLibrary.TryGetExport(library, "SSL_client_hello_get0_ciphers", out nint ciphers)
            || !NativeLibrary.TryGetExport(library, "SSL_clear_options", out nint clear)
            || !NativeLibrary.TryGetExport(library, "CRYPTO_get_ex_new_index", out nint watch))
        {
            return false;
        }

        State.ControlContext = (delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint>)control;
        State.SetHelloCallback = (delegate* unmanaged[Cdecl]<nint, delegate* unmanaged[Cdecl]<nint, int*, nint, int>, nint, void>)onHello;
        State.GetCiphers = (delegate* unmanaged[Cdecl]<nint, byte**, nuint>)ciphers;
        State.ClearOptions = (delegate* unmanaged[Cdecl]<nint, nuint, nuint>)clear;
        var register = (delegate* unmanaged[Cdecl]<int, nint, nint, delegate* unmanaged[Cdecl]<nint, nint, nint, int, nint, nint, void>, nint, nint, int>)watch;
        return register(ClassTlsContext, 0, 0, &OnNewContext, 0, 0) >= 0;
    }

    /// <summary>The file .NET itself uses. A second version in the same process would not help.</summary>
    [UnsupportedOSPlatform("windows")]
    private static string? LoadedOpenSsl()
    {
        // Makes .NET load OpenSSL now.
        _ = SafeEvpPKeyHandle.OpenSslVersion;
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            int start = line.IndexOf('/', StringComparison.Ordinal);
            if (start >= 0 && Path.GetFileName(line.AsSpan(start)).StartsWith("libssl.so", StringComparison.Ordinal))
            {
                return line[start..];
            }
        }

        return null;
    }

    /// <summary>OpenSSL calls this at the end of making a context, before anybody else has it.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNewContext(nint context, nint value, nint data, int index, nint number, nint argument)
    {
        State.SetHelloCallback(context, &OnClientHello, 0);
        if ((State.ControlContext(context, ControlMode, ReleaseBuffers, 0) & ReleaseBuffers) != 0)
        {
            Interlocked.Increment(ref State.Contexts);
        }
    }

    /// <summary>OpenSSL calls this on servers when a client's first message is complete, before it chooses anything.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnClientHello(nint connection, int* alert, nint argument)
    {
        byte* ciphers;
        nuint length = State.GetCiphers(connection, &ciphers);
        if (length > 0 && IsOrderSafe(new ReadOnlySpan<byte>(ciphers, (int)length)))
        {
            _ = State.ClearOptions(connection, PreferServerCiphers);
        }

        return Continue;
    }

    private sealed class OpenSslState
    {
        public delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint> ControlContext;
        public delegate* unmanaged[Cdecl]<nint, delegate* unmanaged[Cdecl]<nint, int*, nint, int>, nint, void> SetHelloCallback;
        public delegate* unmanaged[Cdecl]<nint, byte**, nuint> GetCiphers;
        public delegate* unmanaged[Cdecl]<nint, nuint, nuint> ClearOptions;
        public long Contexts;
    }
}
