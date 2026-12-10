using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ryn.Core.Internal;

/// <summary>
/// The dev-only channel <c>ryn dev</c> uses to reach a running app: <c>ryn dev</c> generates a
/// per-run random token and a free loopback port, passes both to the child process via environment
/// variables, and later connects to ask the app to reload its page in place (CMP-07). This file holds
/// the pieces the app side needs: the gate that decides whether the channel may exist, and the
/// listener that accepts reload requests.
/// </summary>
/// <remarks>
/// <para>
/// <b>Shipped apps gain no attack surface.</b> The listener is created only when BOTH hold:
/// </para>
/// <list type="number">
/// <item>The process was launched with both <see cref="PortVariable"/> and <see cref="TokenVariable"/>
/// set, which only <c>ryn dev</c> does when starting the child (no env vars, no listener, even in a
/// debug build run by hand).</item>
/// <item>The entry assembly is a debug build (a <c>DebuggableAttribute</c> with the JIT optimizer
/// disabled, the same signal <c>Ryn.Ipc.RynCapabilitiesLoader</c> uses to detect a development
/// host). A Release build ignores the variables entirely, even if someone sets them by hand.</item>
/// </list>
/// <para>
/// Even then the listener binds <c>127.0.0.1</c> only (never reachable off-host) and every request
/// must carry the per-run token before anything is dispatched, so a local process that guessed the
/// port cannot trigger reloads (or flood them) without the token.
/// </para>
/// </remarks>
internal static class DevReload
{
    /// <summary>Environment variable carrying the loopback port the app's reload listener binds to.</summary>
    public const string PortVariable = "RYN_DEV_RELOAD_PORT";

    /// <summary>Environment variable carrying the per-run token every reload request must present.</summary>
    public const string TokenVariable = "RYN_DEV_RELOAD_TOKEN";

    /// <summary>
    /// Environment variable carrying the dev-server URL the webview should load when <c>ryn dev</c>
    /// started a configured frontend dev server (<c>dev.url</c> in <c>ryn.json</c>). Honored only on
    /// the same dev-launch terms as the reload channel; see <see cref="ReadDevUrl"/>.
    /// </summary>
    public const string UrlVariable = "RYN_DEV_URL";

    /// <summary>The parsed dev-launch handshake, as read from the environment.</summary>
    public readonly record struct Settings(int Port, string Token);

    /// <summary>
    /// Reads the dev-launch handshake from <paramref name="getEnvironmentVariable"/>. Returns null when
    /// the app was not launched by <c>ryn dev</c> (either variable missing) or the values are malformed
    /// (port out of 1..65535, or an empty token), a malformed handshake is treated exactly like an
    /// absent one: no channel.
    /// </summary>
    public static Settings? ReadSettings(Func<string, string?> getEnvironmentVariable)
    {
        var portText = getEnvironmentVariable(PortVariable);
        var token = getEnvironmentVariable(TokenVariable);
        if (portText is null || token is null)
            return null;

        if (!int.TryParse(portText, System.Globalization.CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            return null;

        return token.Length == 0 ? null : new Settings(port, token);
    }

    /// <summary>
    /// Parses <see cref="UrlVariable"/> into an absolute http/https URL, or null when unset/invalid.
    /// Callers must still apply the dev-launch gate (<see cref="IsDebugHost"/>) before honoring it.
    /// </summary>
    public static Uri? ReadDevUrl(Func<string, string?> getEnvironmentVariable)
    {
        var text = getEnvironmentVariable(UrlVariable);
        if (string.IsNullOrEmpty(text))
            return null;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            return null;

        return url;
    }

    /// <summary>
    /// True when the host executable is a debug build (the same development-host signal the capability
    /// loader uses). This is the release gate for every dev-only channel: a Release build reports
    /// false here (no <c>DebuggableAttribute</c>, or the optimizer is enabled), so the reload listener
    /// never starts and <see cref="UrlVariable"/> is ignored.
    /// </summary>
    public static bool IsDebugHost(Func<Assembly?> getEntryAssembly)
    {
        try
        {
            var entry = getEntryAssembly();
            var dbg = entry?.GetCustomAttribute<DebuggableAttribute>();
            return dbg is not null && dbg.IsJITOptimizerDisabled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

}

/// <summary>
/// The app side of the dev reload channel: a loopback TCP listener that accepts single-line reload
/// requests from <c>ryn dev</c>. Created via <see cref="TryStart"/>, which returns null unless the
/// dev-launch gate passes (see <see cref="DevReload"/> for the exact terms).
/// </summary>
internal sealed partial class DevReloadListener : IDisposable
{
    private const int MaxRequestLength = 128; // token + newline; anything longer is garbage
    private const int ReadTimeoutMs = 2_000;

    private readonly TcpListener _listener;
    private readonly byte[] _expectedToken;
    private readonly Action _reload;
    private readonly ILogger _logger;
    private readonly Thread _acceptThread;
    private volatile bool _disposed;

    private DevReloadListener(TcpListener listener, string token, Action reload, ILogger logger)
    {
        _listener = listener;
        _expectedToken = System.Text.Encoding.ASCII.GetBytes(token);
        _reload = reload;
        _logger = logger;
        // Accept loop on a dedicated thread: it blocks on AcceptTcpClient for the app's lifetime and
        // must not starve the thread pool (see the repo convention for blocking loops).
        _acceptThread = new Thread(AcceptLoop)
        {
            Name = "Ryn.DevReloadListener",
            IsBackground = true,
        };
    }

    /// <summary>
    /// Starts the dev reload listener, or returns null when the channel must not exist: the app was
    /// not launched by <c>ryn dev</c> (dev variables absent or malformed) or this is not a debug
    /// build. <paramref name="reload"/> is invoked (from the listener thread) for each authorized
    /// request; it is responsible for marshalling onto the UI thread.
    /// </summary>
    public static DevReloadListener? TryStart(Action reload, ILogger? logger = null) =>
        TryStart(
            reload,
            Environment.GetEnvironmentVariable,
            Assembly.GetEntryAssembly,
            logger);

    /// <summary>Test seam for <see cref="TryStart(Action, ILogger?)"/>: injects the environment read and the entry assembly.</summary>
    internal static DevReloadListener? TryStart(
        Action reload,
        Func<string, string?> getEnvironmentVariable,
        Func<Assembly?> getEntryAssembly,
        ILogger? logger = null)
    {
        var settings = DevReload.ReadSettings(getEnvironmentVariable);
        if (settings is null)
            return null;

        if (!DevReload.IsDebugHost(getEntryAssembly))
            return null;

        // Declared outside try (CA2000): the listener's ownership transfers to the DevReloadListener,
        // which disposes it; a bind failure disposes it here via the finally.
        TcpListener? listener = new TcpListener(IPAddress.Loopback, settings.Value.Port);
        try
        {
            listener.Start();

            var channel = new DevReloadListener(listener, settings.Value.Token, reload, logger ?? NullLogger.Instance);
            listener = null; // ownership transferred to the channel
            channel._acceptThread.Start();
            Log.Listening(channel._logger, settings.Value.Port);
            return channel;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            // The port `ryn dev` reserved for us was taken between the pick and this bind. Log and run
            // without the channel: the CLI falls back to restart-on-change, so dev still works.
            Log.BindFailed(logger ?? NullLogger.Instance, settings.Value.Port, ex);
            return null;
        }
        finally
        {
            listener?.Dispose();
        }
    }

    private void AcceptLoop()
    {
        try
        {
            while (!_disposed)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    // Listener stopped (Dispose), unwind quietly. A SocketException mid-life is also
                    // terminal for the loop; the CLI falls back to restart-on-change.
                    if (!_disposed)
                        Log.AcceptFailed(_logger, ex);
                    return;
                }

                HandleClient(client);
                client.Dispose();
            }
        }
#pragma warning disable CA1031 // A dev listener must never crash the host app; any failure is logged and the CLI falls back to restart-on-change.
        catch (Exception ex)
        {
            // The accept loop must never take the app down: it is a dev-only convenience. Any
            // failure here is terminal for the loop, and the CLI falls back to restart-on-change.
            Log.AcceptLoopFailed(_logger, ex);
        }
#pragma warning restore CA1031

    }

    private void HandleClient(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            client.ReceiveTimeout = ReadTimeoutMs;
            client.SendTimeout = ReadTimeoutMs;

            var authorized = TryReadLine(stream, out var line) && IsAuthorized(line);
            WriteReply(stream, authorized ? "OK" : "DENIED");

            if (authorized)
                _reload();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // A dropped client is never interesting: ryn dev retries on the next change.
            Log.ClientFailed(_logger, ex);
        }
    }

    /// <summary>Reads a single newline-terminated line (bounded), or false when the peer sends none.</summary>
    private static bool TryReadLine(NetworkStream stream, out string line)
    {
        line = string.Empty;
        var buffer = new byte[1];
        Span<byte> accumulator = stackalloc byte[MaxRequestLength];
        var length = 0;

        while (length < MaxRequestLength)
        {
            int read;
            try
            {
                read = stream.Read(buffer);
            }
            catch (IOException)
            {
                return false; // read timeout, no line arrived
            }

            if (read == 0)
                return false;

            if (buffer[0] == (byte)'\n')
            {
                line = System.Text.Encoding.ASCII.GetString(accumulator[..length]);
                return true;
            }

            accumulator[length++] = buffer[0];
        }

        return false; // over-length line: reject rather than buffer without bound
    }

    private bool IsAuthorized(string line)
    {
        // Constant-time compare so request timing does not leak the token byte-by-byte.
        var presented = System.Text.Encoding.ASCII.GetBytes(line);
        return presented.Length == _expectedToken.Length &&
               CryptographicOperations.FixedTimeEquals(presented, _expectedToken);
    }

    private static void WriteReply(NetworkStream stream, string reply)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(reply + "\n");
        stream.Write(bytes);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _listener.Stop();
        // The accept thread is a background thread blocked in AcceptTcpClient; Stop() unblocks it with
        // a socket exception, so it exits on its own, no join needed at app shutdown.
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Dev reload listener started on 127.0.0.1:{port}")]
        public static partial void Listening(ILogger logger, int port);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not bind the dev reload listener on port {port}; reload requests will restart the app instead")]
        public static partial void BindFailed(ILogger logger, int port, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Dev reload listener stopped accepting connections")]
        public static partial void AcceptFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Dev reload listener accept loop terminated unexpectedly")]
        public static partial void AcceptLoopFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Dev reload client connection failed")]
        public static partial void ClientFailed(ILogger logger, Exception exception);
    }
}
