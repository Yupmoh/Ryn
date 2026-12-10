using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ryn.Core.Internal;

/// <summary>
/// The per-user single-instance transport: an exclusive lock elects exactly one primary process, and the
/// primary serves a local channel that later launches use to hand over their command line before exiting.
/// <see cref="RynApplication.RunAsync"/> calls <see cref="Claim"/> before any window, plugin or native host
/// exists; a <see langword="null"/> result means a running primary took the launch and the caller exits
/// with code 0.
/// </summary>
/// <remarks>
/// <para>
/// <b>Identity.</b> File, socket, pipe and mutex names derive from SHA-256 of the app id, so an arbitrary id
/// can never inject a path or name segment. The Unix files live in a per-user 0700 directory, so two apps,
/// or one app run by two users, never share an election.
/// </para>
/// <para>
/// <b>Unix (macOS and Linux).</b> The election is <see cref="UnixFileLock"/>, a <c>flock</c> the kernel
/// releases when the holder dies, so a crashed primary never wedges the next launch. Only the lock holder
/// unlinks or binds the socket path, which rules out the classic stale-socket unlink race between
/// simultaneous launchers. The socket is mode 0600, and every connection is checked against our user id
/// before its payload is read.
/// </para>
/// <para>
/// <b>Windows (compile-checked only).</b> A named <c>Local\</c> mutex elects the primary. Both ends of the
/// named pipe use <see cref="PipeOptions.CurrentUserOnly"/>: the server's pipe ACL admits only the current
/// user and the client refuses a pipe owned by anyone else.
/// </para>
/// <para>
/// <b>Protocol.</b> The secondary sends a little-endian 32-bit length and a UTF-8 JSON
/// <see cref="ForwardedLaunch"/>; the primary answers one byte, accepted or refused, before running any
/// handler. A secondary that gets no answer retries the whole election, so a primary that dies or shuts
/// down mid-exchange is replaced rather than silently losing the launch. Every connect, send and receive
/// has a deadline, and the whole claim is bounded by <see cref="ClaimTimeout"/>.
/// </para>
/// <para>
/// <b>Degrading.</b> When coordination is impossible (no usable directory, lock or socket, or a primary that
/// never answers), the launch continues as an ordinary multi-instance run with a warning instead of failing.
/// </para>
/// </remarks>
internal sealed partial class SingleInstanceChannel : IDisposable
{
    /// <summary>Upper bound on a forwarded payload, comparable to the OS argument-size limit.</summary>
    internal const int MaxPayloadBytes = 1024 * 1024;

    internal const byte AckAccepted = 1;
    internal const byte AckRefused = 2;

    /// <summary>Total time a launch may spend electing or forwarding before it degrades.</summary>
    internal static readonly TimeSpan ClaimTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The primary's deadline for one connection. Shorter than <see cref="ClaimTimeout"/>, so a
    /// launch queued behind a stalled connection is still answered on its first attempt.</summary>
    internal static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly string _appId;
    private readonly string _socketPath;
    private readonly string _lockPath;
    private readonly string _pipeName;
    private readonly string _mutexName;
    private readonly Action<ForwardedLaunch> _onForward;
    private readonly ILogger _logger;

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private FileStream? _lock;
    private Socket? _listener;
    private Mutex? _mutex;
    private Thread? _serverThread;
    private volatile bool _disposed;

    private SingleInstanceChannel(
        string appId, string directory, string key, Action<ForwardedLaunch> onForward, ILogger logger)
    {
        _appId = appId;
        _socketPath = Path.Combine(directory, key + ".sock");
        _lockPath = Path.Combine(directory, key + ".lock");
        _pipeName = "Ryn.SingleInstance." + key;
        _mutexName = @"Local\Ryn.SingleInstance." + key;
        _onForward = onForward;
        _logger = logger;
    }

    /// <summary>True when this process was elected the primary and serves the channel.</summary>
    public bool IsPrimary { get; private set; }

    /// <summary>True when coordination failed and the app continues as a plain multi-instance launch.</summary>
    public bool IsDegraded { get; private set; }

    /// <summary>The Unix-domain socket path, or the pipe name on Windows (tests and diagnostics).</summary>
    public string Endpoint => OperatingSystem.IsWindows() ? _pipeName : _socketPath;

    /// <summary>
    /// Runs the election for <paramref name="appId"/>. Returns the channel when this process is the primary
    /// or coordination degraded; returns <see langword="null"/> when a running primary answered
    /// <paramref name="startupLaunch"/>, in which case the caller must exit (code 0) without creating a window.
    /// </summary>
    /// <param name="directoryOverride">Test hook: directory holding the lock and socket instead of the
    /// per-user runtime directory.</param>
    internal static SingleInstanceChannel? Claim(
        string appId,
        ForwardedLaunch startupLaunch,
        Action<ForwardedLaunch> onForward,
        ILogger? logger = null,
        string? directoryOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentNullException.ThrowIfNull(startupLaunch);
        ArgumentNullException.ThrowIfNull(onForward);
        logger ??= NullLogger.Instance;

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(appId)), 0, 8);
        var frame = EncodeFrame(startupLaunch);

        if (OperatingSystem.IsWindows())
        {
            var channel = new SingleInstanceChannel(appId, string.Empty, key, onForward, logger);
            channel.ClaimWindows(frame);
            return channel.IsPrimary || channel.IsDegraded ? channel : null;
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            var directory = directoryOverride ?? DefaultUnixDirectory();
            var channel = new SingleInstanceChannel(appId, directory, key, onForward, logger);
            if (!PrepareUnixDirectory(directory))
                channel.Degrade($"the directory '{directory}' is not a private directory owned by this user");
            else
                channel.ClaimUnix(frame);
            return channel.IsPrimary || channel.IsDegraded ? channel : null;
        }

        var unsupported = new SingleInstanceChannel(appId, string.Empty, key, onForward, logger);
        unsupported.Degrade("single-instance is not supported on this platform");
        return unsupported;
    }

    // --- Unix (macOS and Linux) ---

    [UnsupportedOSPlatform("windows")]
    private void ClaimUnix(byte[]? frame)
    {
        UnixDomainSocketEndPoint endpoint;
        try
        {
            endpoint = new UnixDomainSocketEndPoint(_socketPath);
        }
        catch (ArgumentOutOfRangeException)
        {
            Degrade($"the socket path '{_socketPath}' exceeds the platform AF_UNIX limit");
            return;
        }

        var clock = Stopwatch.StartNew();
        while (true)
        {
            var outcome = UnixFileLock.TryAcquire(_lockPath, out var held);
            try
            {
                if (outcome == UnixLockOutcome.Unavailable)
                {
                    Degrade($"could not lock '{_lockPath}'");
                    return;
                }

                if (outcome == UnixLockOutcome.Acquired)
                {
                    if (StartUnixServer(endpoint, held!))
                        held = null; // the channel owns the lock until Dispose
                    else
                        Degrade($"could not bind '{_socketPath}'");
                    return;
                }
            }
            finally
            {
                held?.Dispose();
            }

            if (TryHandOver(frame, budget => TryForwardUnix(endpoint, frame!, budget), clock))
                return;

            if (clock.Elapsed >= ClaimTimeout)
            {
                Degrade("the running instance did not answer");
                return;
            }

            Thread.Sleep(RetryDelay);
        }
    }

    /// <summary>
    /// Binds and serves the socket. Called only while holding the election lock, so any file already at the
    /// socket path belongs to a dead primary and is removed; a live primary's socket can never be unlinked.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private bool StartUnixServer(UnixDomainSocketEndPoint endpoint, FileStream heldLock)
    {
        DeleteSocketFile();
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(endpoint);
            listener.Listen(backlog: 16);
        }
        catch (SocketException ex)
        {
            Log.BindFailed(_logger, _socketPath, ex);
            listener.Dispose();
            return false;
        }

        try
        {
            File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The 0700 directory still keeps other users out; the peer-uid check is the second gate.
            Log.SocketPermissionFailed(_logger, _socketPath);
        }

        _lock = heldLock;
        _listener = listener;
        IsPrimary = true;
        StartServerThread(() => AcceptLoopUnix(listener));
        return true;
    }

    [UnsupportedOSPlatform("windows")]
    private void AcceptLoopUnix(Socket listener)
    {
        while (!_disposed)
        {
            Socket client;
            try
            {
                // Cancellable accept: disposing a socket does not interrupt a blocking accept() on macOS
                // (Dispose itself then waits for it forever), so Stop cancels the token instead.
                client = listener.AcceptAsync(_shutdown.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                if (_disposed)
                    return;
                if (ex is SocketException { SocketErrorCode: SocketError.Interrupted or SocketError.ConnectionAborted })
                    continue;
                Log.AcceptFailed(_logger, ex);
                return;
            }

            using (client)
            {
                try
                {
                    ServeUnixConnection(client);
                }
                catch (SocketException)
                {
                    // The peer vanished mid-exchange; serve the next launch.
                }
            }
        }
    }

    [UnsupportedOSPlatform("windows")]
    private void ServeUnixConnection(Socket client)
    {
        if (!UnixPeerCredentials.IsSameUser(client))
        {
            Log.PeerUserRejected(_logger);
            return;
        }

        var clock = Stopwatch.StartNew();
        Span<byte> header = stackalloc byte[4];
        if (!ReceiveExactly(client, header, clock, ExchangeTimeout))
            return;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        ForwardedLaunch? launch = null;
        if (length is > 0 and <= MaxPayloadBytes)
        {
            var payload = new byte[length];
            if (!ReceiveExactly(client, payload, clock, ExchangeTimeout))
                return;
            launch = TryParsePayload(payload);
        }

        // The answer commits the launch. Once disposal started, hang up instead: the launcher gets no answer,
        // retries the election and takes over from this exiting instance rather than being swallowed by it.
        if (_disposed)
            return;
        client.SendTimeout = TimeoutMilliseconds(ExchangeTimeout);
        ReadOnlySpan<byte> ack = [launch is null ? AckRefused : AckAccepted];
        client.Send(ack);

        if (launch is null)
            Log.InvalidPayload(_logger);
        else
            Deliver(launch);
    }

    private static bool ReceiveExactly(Socket socket, Span<byte> buffer, Stopwatch clock, TimeSpan limit)
    {
        var received = 0;
        while (received < buffer.Length)
        {
            var remaining = limit - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return false;
            socket.ReceiveTimeout = TimeoutMilliseconds(remaining);
            var read = socket.Receive(buffer[received..]);
            if (read == 0)
                return false;
            received += read;
        }

        return true;
    }

    // Socket timeouts are whole milliseconds where 0 means "wait forever", so round up and never pass 0.
    private static int TimeoutMilliseconds(TimeSpan timeout) => Math.Max(1, (int)Math.Ceiling(timeout.TotalMilliseconds));

    [UnsupportedOSPlatform("windows")]
    private ForwardOutcome TryForwardUnix(UnixDomainSocketEndPoint endpoint, byte[] frame, TimeSpan budget)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            // SO_SNDTIMEO also bounds a blocking AF_UNIX connect on Linux when the backlog is full; macOS
            // refuses immediately instead.
            client.SendTimeout = TimeoutMilliseconds(budget);
            client.ReceiveTimeout = TimeoutMilliseconds(budget);
            client.Connect(endpoint);

            var sent = 0;
            while (sent < frame.Length)
            {
                if (clock.Elapsed >= budget)
                    return ForwardOutcome.NoAnswer;
                sent += client.Send(frame.AsSpan(sent));
            }

            Span<byte> ack = stackalloc byte[1];
            return ReceiveExactly(client, ack, clock, budget) ? AckOutcome(ack[0]) : ForwardOutcome.NoAnswer;
        }
        catch (SocketException)
        {
            // No socket yet (the new primary is still binding), refused, reset or timed out: the claim loop
            // retries the election.
            return ForwardOutcome.NoAnswer;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private void DeleteSocketFile()
    {
        try
        {
            File.Delete(_socketPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Bind then fails and the launch degrades.
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static string DefaultUnixDirectory()
    {
        // Linux prefers XDG_RUNTIME_DIR (per-user, 0700, cleared at logout). macOS's per-user TMPDIR is set
        // for Terminal, Finder and launchd agents alike. Both fall back to the temp directory, which can be
        // the shared /tmp, so the directory name carries the uid and PrepareUnixDirectory proves ownership.
        var baseDirectory = Path.GetTempPath();
        if (OperatingSystem.IsLinux()
            && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtimeDirectory
            && Path.IsPathRooted(runtimeDirectory)
            && Directory.Exists(runtimeDirectory))
        {
            baseDirectory = runtimeDirectory;
        }

        return Path.Combine(
            baseDirectory, "ryn-si-" + UnixPeerCredentials.CurrentUserId.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Creates the channel directory with mode 0700, or validates an existing one. Refuses a symlink (it
    /// could point anywhere) and any directory we cannot chmod: chmod succeeds only for the owner, so a
    /// directory another user planted in a shared temp directory is rejected rather than used.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static bool PrepareUnixDirectory(string directory)
    {
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        try
        {
            Directory.CreateDirectory(directory, OwnerOnly);
            if (new DirectoryInfo(directory).LinkTarget is not null)
                return false;
            File.SetUnixFileMode(directory, OwnerOnly);
            return File.GetUnixFileMode(directory) == OwnerOnly;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // --- Windows (compile-checked only) ---

    [SupportedOSPlatform("windows")]
    private void ClaimWindows(byte[]? frame)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            // The mutex is an existence token, not a lock: createdNew is the election, and the kernel deletes
            // the named object when the primary's last handle closes, including on a crash.
            Mutex? mutex = null;
            try
            {
                mutex = new Mutex(initiallyOwned: false, _mutexName, out var createdNew);
                if (createdNew)
                {
                    _mutex = mutex;
                    mutex = null; // the channel owns the mutex until Dispose
                    IsPrimary = true;
                    StartServerThread(PipeServerLoop);
                    return;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                Log.CoordinationFailed(_logger, ex);
                Degrade("could not open the single-instance mutex");
                return;
            }
            finally
            {
                mutex?.Dispose();
            }

            if (TryHandOver(frame, budget => TryForwardWindows(frame!, budget), clock))
                return;

            if (clock.Elapsed >= ClaimTimeout)
            {
                Degrade("the running instance did not answer");
                return;
            }

            Thread.Sleep(RetryDelay);
        }
    }

    [SupportedOSPlatform("windows")]
    private void PipeServerLoop()
    {
        while (!_disposed)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                server.WaitForConnectionAsync(_shutdown.Token).GetAwaiter().GetResult();
                ServePipeConnection(server);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
            {
                // Disposal, a deadline, or a client that vanished mid-exchange keep the loop going; failing to
                // create the pipe at all would only fail again, so stop serving.
                if (server is null)
                {
                    if (!_disposed)
                        Log.PipeCreateFailed(_logger, ex);
                    return;
                }
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private void ServePipeConnection(NamedPipeServerStream server)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        deadline.CancelAfter(ExchangeTimeout);

        var header = new byte[4];
        server.ReadExactlyAsync(header, deadline.Token).AsTask().GetAwaiter().GetResult();
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        ForwardedLaunch? launch = null;
        if (length is > 0 and <= MaxPayloadBytes)
        {
            var payload = new byte[length];
            server.ReadExactlyAsync(payload, deadline.Token).AsTask().GetAwaiter().GetResult();
            launch = TryParsePayload(payload);
        }

        if (_disposed)
            return; // as on Unix: an exiting instance does not take the launch
        server.WriteAsync(new[] { launch is null ? AckRefused : AckAccepted }, deadline.Token).AsTask().GetAwaiter().GetResult();
        if (launch is null)
            Log.InvalidPayload(_logger);
        else
            Deliver(launch);

        // Closing a pipe discards bytes the client has not read yet, so give the client until the deadline
        // to read the answer and hang up.
        try
        {
            _ = server.ReadAsync(new byte[1], deadline.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
        }
    }

    [SupportedOSPlatform("windows")]
    private ForwardOutcome TryForwardWindows(byte[] frame, TimeSpan budget)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var deadline = new CancellationTokenSource(budget);
            client.ConnectAsync(deadline.Token).GetAwaiter().GetResult();
            client.WriteAsync(frame, deadline.Token).AsTask().GetAwaiter().GetResult();
            var ack = new byte[1];
            client.ReadExactlyAsync(ack, deadline.Token).AsTask().GetAwaiter().GetResult();
            return AckOutcome(ack[0]);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or TimeoutException)
        {
            return ForwardOutcome.NoAnswer;
        }
    }

    // --- Shared ---

    private enum ForwardOutcome
    {
        NoAnswer,
        Accepted,
        Refused,
    }

    private static ForwardOutcome AckOutcome(byte ack) =>
        ack == AckAccepted ? ForwardOutcome.Accepted : ForwardOutcome.Refused;

    /// <summary>
    /// The secondary's side of one election round once another process holds the election: returns
    /// <see langword="true"/> when the running primary answered (the launch is handled, the caller exits),
    /// <see langword="false"/> when the claim loop should retry.
    /// </summary>
    private bool TryHandOver(byte[]? frame, Func<TimeSpan, ForwardOutcome> forward, Stopwatch clock)
    {
        if (frame is null)
        {
            // Larger than any primary accepts: a primary owns the app, so this launch is dropped, not
            // turned into a second instance.
            Log.LaunchTooLarge(_logger, MaxPayloadBytes);
            return true;
        }

        // The whole remaining claim budget: a live primary answers within ExchangeTimeout of reaching this
        // connection, and an attempt that gave up early could be delivered anyway and then repeated.
        var budget = ClaimTimeout - clock.Elapsed;
        if (budget <= TimeSpan.Zero)
            return false;

        switch (forward(budget))
        {
            case ForwardOutcome.Accepted:
                Log.Forwarded(_logger);
                return true;
            case ForwardOutcome.Refused:
                Log.ForwardRefused(_logger);
                return true;
            default:
                return false;
        }
    }

    private void StartServerThread(Action loop)
    {
        var thread = new Thread(() => loop())
        {
            IsBackground = true,
            Name = "Ryn.SingleInstance",
        };
        _serverThread = thread;
        thread.Start();
    }

    private void Deliver(ForwardedLaunch launch)
    {
        Log.ForwardReceived(_logger, launch.Args.Length, launch.WorkingDirectory);
        try
        {
            _onForward(launch);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.HandlerFailed(_logger, ex);
        }
    }

    /// <summary>Encodes the length-prefixed frame, or returns <see langword="null"/> when the payload exceeds
    /// <see cref="MaxPayloadBytes"/>.</summary>
    private static byte[]? EncodeFrame(ForwardedLaunch launch)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(launch, SingleInstanceJsonContext.Default.ForwardedLaunch);
        if (json.Length > MaxPayloadBytes)
            return null;

        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        return frame;
    }

    private static ForwardedLaunch? TryParsePayload(byte[] payload)
    {
        try
        {
            var launch = JsonSerializer.Deserialize(payload, SingleInstanceJsonContext.Default.ForwardedLaunch);
            if (launch?.Args is null || launch.WorkingDirectory is null || Array.IndexOf(launch.Args, null) >= 0)
                return null;
            return launch;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Degrade(string reason)
    {
        IsDegraded = true;
        Log.Degraded(_logger, _appId, reason);
    }

    /// <summary>
    /// Stops serving and releases the election. The listener and its socket file go first, while the lock is
    /// still held: .NET unlinks a bound socket's path when the socket is disposed, whoever owns the path by
    /// then, so the path must not belong to a successor yet. A crashed process skips all of this and the
    /// next primary removes the leftover file under the lock.
    /// </summary>
    public void Dispose()
    {
        Thread? serverThread;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            // Wakes the server thread's pending accept or pipe connection wait.
            _shutdown.Cancel();
            serverThread = _serverThread;
        }

        // Wait for an in-flight exchange or handler so nothing is delivered after disposal; never join from
        // the server thread itself (a handler that disposes the app).
        if (serverThread is not null && serverThread != Thread.CurrentThread && !serverThread.Join(StopTimeout))
            Log.StopTimedOut(_logger);

        lock (_gate)
        {
            _listener?.Dispose();
            _listener = null;
            if (IsPrimary && (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()))
                DeleteSocketFile();
            _lock?.Dispose();
            _lock = null;
            _mutex?.Dispose();
            _mutex = null;
            _shutdown.Dispose();
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Second-instance launch received ({argumentCount} arguments, cwd '{workingDirectory}')")]
        public static partial void ForwardReceived(ILogger logger, int argumentCount, string workingDirectory);

        [LoggerMessage(Level = LogLevel.Information, Message = "Startup launch handed to the running instance")]
        public static partial void Forwarded(ILogger logger);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The running instance refused the startup launch")]
        public static partial void ForwardRefused(ILogger logger);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The startup launch exceeds {maxBytes} bytes and cannot be handed to the running instance")]
        public static partial void LaunchTooLarge(ILogger logger, int maxBytes);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Single-instance coordination degraded for '{appId}': {reason}")]
        public static partial void Degraded(ILogger logger, string appId, string reason);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a single-instance connection from a different user")]
        public static partial void PeerUserRejected(ILogger logger);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Refused an invalid single-instance payload")]
        public static partial void InvalidPayload(ILogger logger);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not restrict the single-instance socket '{socketPath}' to mode 0600")]
        public static partial void SocketPermissionFailed(ILogger logger, string socketPath);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not bind the single-instance socket '{socketPath}'")]
        public static partial void BindFailed(ILogger logger, string socketPath, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Single-instance accept loop stopped unexpectedly")]
        public static partial void AcceptFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not create the single-instance pipe server")]
        public static partial void PipeCreateFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not open the single-instance coordination primitive")]
        public static partial void CoordinationFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "A second-instance handler threw")]
        public static partial void HandlerFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The single-instance server did not stop within the deadline")]
        public static partial void StopTimedOut(ILogger logger);
    }
}
