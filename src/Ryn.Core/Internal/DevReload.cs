using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
/// port cannot trigger reloads without the token. The handshake variables are removed from the
/// process environment as soon as they are read (see <see cref="ProcessHandshake"/>), so nothing the
/// app spawns inherits them.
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
    /// started a configured frontend dev server (<c>dev.url</c> in <c>ryn.json</c>). Honored only in a
    /// debug build and only for an <c>http</c> loopback URL; see <see cref="ReadDevUrl"/>.
    /// </summary>
    public const string UrlVariable = "RYN_DEV_URL";

    /// <summary>The reload-channel part of the dev-launch handshake, as read from the environment.</summary>
    public readonly record struct Settings(int Port, string Token);

    /// <summary>
    /// Everything <c>ryn dev</c> hands the app at launch: the reload channel (null when absent or
    /// malformed) and the dev-server URL (null when absent, malformed or not loopback).
    /// </summary>
    public readonly record struct Handshake(Settings? Reload, Uri? DevUrl);

    private static readonly Lazy<Handshake> s_processHandshake = new(() =>
        Capture(Environment.GetEnvironmentVariable, name => Environment.SetEnvironmentVariable(name, null)));

    /// <summary>
    /// The handshake this process was launched with, captured on first use. Capturing removes the
    /// variables from the process environment, in every build configuration, so the reload token, the
    /// port and the dev URL never reach a process the app spawns (Shell plugin commands, PTY
    /// terminals, sidecars all build their child environment from the process environment).
    /// </summary>
    public static Handshake ProcessHandshake => s_processHandshake.Value;

    /// <summary>
    /// Reads the handshake through <paramref name="getEnvironmentVariable"/>, then removes all three
    /// variables through <paramref name="removeEnvironmentVariable"/> whether or not they were valid.
    /// </summary>
    public static Handshake Capture(Func<string, string?> getEnvironmentVariable, Action<string> removeEnvironmentVariable)
    {
        var handshake = new Handshake(ReadSettings(getEnvironmentVariable), ReadDevUrl(getEnvironmentVariable));
        removeEnvironmentVariable(PortVariable);
        removeEnvironmentVariable(TokenVariable);
        removeEnvironmentVariable(UrlVariable);
        return handshake;
    }

    /// <summary>
    /// Reads the reload channel settings from <paramref name="getEnvironmentVariable"/>. Returns null
    /// when the app was not launched by <c>ryn dev</c> (either variable missing) or the values are
    /// malformed (port out of 1..65535, or an empty token): a malformed handshake is treated exactly
    /// like an absent one, no channel.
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
    /// Parses <see cref="UrlVariable"/> into an absolute <c>http</c> loopback URL (<c>localhost</c>,
    /// <c>127.0.0.1</c>, <c>[::1]</c>), or null when unset, invalid or pointing anywhere else. The
    /// window trusts the dev URL's origin for IPC, so a stray variable must never be able to hand a
    /// remote origin the IPC bridge. Loopback <c>http</c> is also the only external URL the window
    /// wires IPC for. Callers must still apply the debug-build gate (<see cref="IsDebugHost"/>).
    /// </summary>
    public static Uri? ReadDevUrl(Func<string, string?> getEnvironmentVariable)
    {
        var text = getEnvironmentVariable(UrlVariable);
        if (string.IsNullOrEmpty(text))
            return null;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttp ||
            !(url.IsLoopback || url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            return null;

        return url;
    }

    /// <summary>
    /// True when the host executable is a debug build (the same development-host signal the capability
    /// loader uses). This is the release gate for every dev-only channel: a Release build reports
    /// false here (no <c>DebuggableAttribute</c>, or the optimizer is enabled), so the reload listener
    /// never starts and <see cref="UrlVariable"/> is ignored. Any failure reads as "not debug".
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
/// requests from <c>ryn dev</c>. Created via <see cref="TryStart(Action, ILogger?)"/>, which returns
/// null unless the dev-launch gate passes (see <see cref="DevReload"/> for the exact terms).
/// </summary>
/// <remarks>
/// One dedicated thread multiplexes the listening socket and every open connection with
/// <see cref="Socket.Select"/>, so a client that connects and stays silent, trickles bytes, or floods
/// connections never blocks the request <c>ryn dev</c> sends: each connection has a whole-request
/// deadline, the number of open connections is capped (the oldest is dropped first), and a request
/// longer than a token is rejected. A request can only ever trigger the reload callback.
/// </remarks>
internal sealed partial class DevReloadListener : IDisposable
{
    // A request is the token plus a newline; anything longer is garbage.
    private const int MaxRequestBytes = 128;

    // Budget for a whole request (connect to newline), not per read, so a trickling client cannot hold
    // a connection slot for longer than this.
    private const int RequestTimeoutMs = 1_000;

    // Connections read concurrently. Accepting beyond the cap drops the oldest open connection, so idle
    // or slow sockets can never crowd out the one ryn dev just opened.
    private const int MaxOpenConnections = 16;

    // Upper bound on one Select wait: deadlines are enforced and Dispose is observed at least this often.
    private const int PollIntervalMicroseconds = 100_000;

    private readonly Socket _listenSocket;
    private readonly byte[] _expectedToken;
    private readonly Action _reload;
    private readonly ILogger _logger;
    private readonly Thread _thread;
    private volatile bool _disposed;

    private DevReloadListener(Socket listenSocket, string token, Action reload, ILogger logger)
    {
        _listenSocket = listenSocket;
        _expectedToken = System.Text.Encoding.ASCII.GetBytes(token);
        _reload = reload;
        _logger = logger;
        // Blocking socket work runs on a dedicated thread for the app's lifetime, never the thread pool.
        _thread = new Thread(Run)
        {
            Name = "Ryn.DevReloadListener",
            IsBackground = true,
        };
    }

    /// <summary>The loopback port the listener is bound to.</summary>
    internal int Port => ((IPEndPoint)_listenSocket.LocalEndPoint!).Port;

    /// <summary>
    /// Starts the dev reload listener for this process's <see cref="DevReload.ProcessHandshake"/>, or
    /// returns null when the channel must not exist: the app was not launched by <c>ryn dev</c> (dev
    /// variables absent or malformed) or this is not a debug build. <paramref name="reload"/> is invoked
    /// on the listener thread for each authorized request and must only post work to the UI thread.
    /// </summary>
    public static DevReloadListener? TryStart(Action reload, ILogger? logger = null) =>
        TryStart(reload, DevReload.ProcessHandshake.Reload, Assembly.GetEntryAssembly, logger);

    /// <summary>Test seam for <see cref="TryStart(Action, ILogger?)"/>: injects the handshake and the entry assembly.</summary>
    internal static DevReloadListener? TryStart(
        Action reload,
        DevReload.Settings? settings,
        Func<Assembly?> getEntryAssembly,
        ILogger? logger = null)
    {
        if (settings is not { } handshake || !DevReload.IsDebugHost(getEntryAssembly))
            return null;

        logger ??= NullLogger.Instance;

        // Declared outside try (CA2000): ownership transfers to the DevReloadListener, which disposes
        // it; a bind failure disposes it here via the finally.
        Socket? socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, handshake.Port));
            socket.Listen(MaxOpenConnections);
            // Non-blocking: Select reports readiness, so Accept/Receive never stall the loop on a peer
            // that vanished between the two calls.
            socket.Blocking = false;

            var listener = new DevReloadListener(socket, handshake.Token, reload, logger);
            socket = null; // ownership transferred to the listener
            listener._thread.Start();
            Log.Listening(logger, handshake.Port);
            return listener;
        }
        catch (SocketException ex)
        {
            // The port `ryn dev` reserved for us was taken between the pick and this bind. Log and run
            // without the channel: the CLI falls back to restart-on-change, so dev still works.
            Log.BindFailed(logger, handshake.Port, ex);
            return null;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private void Run()
    {
        var open = new List<Connection>(MaxOpenConnections);
        var readable = new List<Socket>(MaxOpenConnections + 1);
        try
        {
            while (!_disposed)
            {
                readable.Clear();
                readable.Add(_listenSocket);
                foreach (var connection in open)
                    readable.Add(connection.Socket);

                Socket.Select(readable, null, null, PollIntervalMicroseconds);

                // Service connections first (newest last), then accept, so a connection accepted in this
                // pass is read in the next one rather than looked up in a stale readiness list.
                for (var i = open.Count - 1; i >= 0; i--)
                {
                    var connection = open[i];
                    if (readable.Contains(connection.Socket) && Service(connection))
                    {
                        connection.Socket.Dispose();
                        open.RemoveAt(i);
                    }
                }

                if (readable.Contains(_listenSocket))
                    Accept(open);

                var now = Environment.TickCount64;
                for (var i = open.Count - 1; i >= 0; i--)
                {
                    if (now >= open[i].Deadline)
                    {
                        open[i].Socket.Dispose();
                        open.RemoveAt(i);
                    }
                }
            }
        }
        catch (Exception ex) when ((ex is ObjectDisposedException or SocketException) && _disposed)
        {
            // Dispose closed the listening socket under Select/Accept: normal shutdown.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A dev-only convenience must never take the app down. The loop is over; ryn dev falls back
            // to restarting the app on the next frontend change.
            Log.LoopFailed(_logger, ex);
        }
        finally
        {
            foreach (var connection in open)
                connection.Socket.Dispose();
        }
    }

    private void Accept(List<Connection> open)
    {
        Socket socket;
        try
        {
            socket = _listenSocket.Accept();
        }
        catch (SocketException ex) when (!_disposed)
        {
            // The peer vanished between readiness and accept (WouldBlock/aborted), or the process is out
            // of descriptors. Skip it; back off briefly on anything unexpected so a persistent failure
            // cannot spin this thread.
            if (ex.SocketErrorCode is not (SocketError.WouldBlock or SocketError.ConnectionAborted or SocketError.ConnectionReset or SocketError.Interrupted))
            {
                Log.AcceptFailed(_logger, ex);
                Thread.Sleep(PollIntervalMicroseconds / 1_000);
            }

            return;
        }

        socket.Blocking = false;
        if (open.Count == MaxOpenConnections)
        {
            open[0].Socket.Dispose();
            open.RemoveAt(0);
        }

        open.Add(new Connection(socket, Environment.TickCount64 + RequestTimeoutMs));
    }

    /// <summary>Reads what is available on <paramref name="connection"/>; true when the connection is finished.</summary>
    private bool Service(Connection connection)
    {
        int read;
        try
        {
            read = connection.Socket.Receive(connection.Buffer, connection.Length, MaxRequestBytes - connection.Length, SocketFlags.None);
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode != SocketError.WouldBlock;
        }

        if (read == 0)
            return true; // closed before sending a full line

        var start = connection.Length;
        connection.Length += read;
        var newline = Array.IndexOf(connection.Buffer, (byte)'\n', start, read);
        if (newline >= 0)
        {
            Reply(connection.Socket, Handle(connection.Buffer.AsSpan(0, newline)));
            return true;
        }

        if (connection.Length < MaxRequestBytes)
            return false;

        Reply(connection.Socket, "DENIED"); // over-length line: reject rather than buffer without bound
        return true;
    }

    private string Handle(ReadOnlySpan<byte> presentedToken)
    {
        // Constant-time compare so request timing does not leak the token byte-by-byte.
        if (!CryptographicOperations.FixedTimeEquals(presentedToken, _expectedToken))
            return "DENIED";

        try
        {
            _reload();
            return "OK";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failing reload is reported to ryn dev (which then restarts the app) and never ends the loop.
            Log.ReloadFailed(_logger, ex);
            return "FAILED";
        }
    }

    private static void Reply(Socket socket, string reply)
    {
        try
        {
            // A few bytes into a fresh connection's empty send buffer: never blocks.
            socket.Send(System.Text.Encoding.ASCII.GetBytes(reply + "\n"));
        }
        catch (SocketException)
        {
            // The peer already left; nothing to tell it.
        }
    }

    /// <summary>
    /// Stops listening. The thread notices within one poll interval and closes any open connections;
    /// it is a background thread, so app shutdown never waits on it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _listenSocket.Dispose();
    }

    private sealed class Connection(Socket socket, long deadline)
    {
        public Socket Socket { get; } = socket;
        public long Deadline { get; } = deadline;
        public byte[] Buffer { get; } = new byte[MaxRequestBytes];
        public int Length { get; set; }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Dev reload listener started on 127.0.0.1:{port}")]
        public static partial void Listening(ILogger logger, int port);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not bind the dev reload listener on port {port}; reload requests will restart the app instead")]
        public static partial void BindFailed(ILogger logger, int port, Exception exception);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Dev reload listener could not accept a connection")]
        public static partial void AcceptFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Dev reload request could not reload the page")]
        public static partial void ReloadFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Dev reload listener stopped unexpectedly; frontend changes will restart the app instead")]
        public static partial void LoopFailed(ILogger logger, Exception exception);
    }
}
