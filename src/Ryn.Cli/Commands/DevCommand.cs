using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Ryn.Cli.Commands;

internal static class DevCommand
{
    // The scaffolded Vite config pins the dev server with `strictPort: true`, and the generated
    // Program.cs opens this exact URL when it sees `--vite`, so the host/port are fixed here.
    private const string ViteDevHost = "localhost";
    private const int ViteDevPort = 5173;
    private static readonly Uri ViteDevUrl = new($"http://{ViteDevHost}:{ViteDevPort}/");

    // Must match Ryn.Core's DevReload constants (the assemblies do not share an internals surface): the
    // handshake the CLI writes into the child process so its dev-only reload listener can be reached.
    private const string ReloadPortVariable = "RYN_DEV_RELOAD_PORT";
    private const string ReloadTokenVariable = "RYN_DEV_RELOAD_TOKEN";
    private const string DevUrlVariable = "RYN_DEV_URL";

    // How long the file watchers wait for quiescence before acting. A trailing-edge debounce: every
    // file event pushes the rebuild/sync this far into the future, so the action runs once, after the
    // last change in a burst — never dropping the change that arrives mid-window (see CLI-12).
    private static readonly TimeSpan DebounceQuiet = TimeSpan.FromMilliseconds(300);

    // How long the app gets to close on its own before its process tree is force-killed. Closing runs the
    // app's exit handlers (the store plugin flushes debounced writes in one); a kill skips every one.
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(3);

    // SIGINT has the same number on Linux and macOS.
    private const int SigInt = 2;

    private static Process? _appProcess;
    private static Process? _devServerProcess;
    private static readonly object _lock = new();
    private static string _dotnet = "dotnet";
    private static bool _viteMode;

    // Trailing-edge debounce timers. Each is armed/re-armed on every relevant file event and fires
    // once after DebounceQuiet of silence. Guarded by _lock for both the field and the timer state.
    private static Timer? _csTimer;
    private static Timer? _frontendTimer;

    // Set when teardown has started (Ctrl+C, SIGTERM/SIGHUP, or ProcessExit) so debounce timers that
    // fire during shutdown become no-ops instead of relaunching a process we are trying to kill.
    private static volatile bool _shuttingDown;

    // The resolved build output directory (queried from MSBuild once per session, so a net11.0 app is
    // launched from its real bin/Debug/net11.0 rather than a hardcoded net10.0 guess). Empty until the
    // initial build resolves it.
    private static string _outputDir = string.Empty;

    // The framework a multi-targeted project is built and run for (passed as `-f`); null for the usual
    // single-target project, which builds without it.
    private static string? _framework;

    // The in-place reload channel: a per-run random token plus a loopback port the child app listens
    // on. _reloadToken is null when the channel is unavailable (port pick failed), and frontend changes
    // then fall back to the old restart-the-app behavior.
    private static string? _reloadToken;

    private static int _reloadPort;

    // The URL the webview should load when ryn dev started a configured frontend dev server
    // (dev.command/dev.url in ryn.json); null in static wwwroot and Vite (--vite) modes.
    private static Uri? _devServerUrl;

    internal static int Execute(ReadOnlySpan<string> args)
    {
        var (csproj, error) = ProjectResolver.Resolve(
            Directory.GetCurrentDirectory(), ProjectResolver.ReadExplicitProject(args));
        if (csproj is null)
        {
            Console.Error.WriteLine(error);
            return 1;
        }

        var dotnet = DotnetResolver.ResolveOrReport();
        if (dotnet is null)
            return 1;
        _dotnet = dotnet;

        var projectDir = Path.GetDirectoryName(csproj)!;
        var projectName = Path.GetFileNameWithoutExtension(csproj);
        var wwwrootDir = Path.Combine(projectDir, "wwwroot");
        var frontendDir = Path.Combine(projectDir, "frontend");

        // A configured frontend dev server (ryn.json `dev` section) starts with `ryn dev`, which waits for
        // dev.url and points the webview at it. Explicit configuration wins over Vite auto-detection;
        // only an explicit `--vite` overrides it.
        var devServer = ReadDevServerSettings(projectDir);
        var forceVite = HasFlag(args, "--vite");
        if (forceVite && devServer is not null)
        {
            Console.Error.WriteLine("  --vite given: ignoring the dev section in ryn.json.");
            devServer = null;
        }

        // Vite mode is on when the user passes `--vite`, or when the project looks like a Vite
        // project (a frontend/ with a vite.config.* or an npm "dev" script) and configures no dev
        // server. In that mode the webview points at the Vite dev server instead of static wwwroot files.
        _viteMode = forceVite || (devServer is null && IsViteProject(frontendDir));

        Console.WriteLine($"Ryn dev mode — {projectName}");
        Console.WriteLine();

        // Tear the child app and dev server down on every exit path, not just Ctrl+C: a closed
        // terminal (SIGHUP) or `kill` (SIGTERM) would otherwise orphan the launched app (CLI-19).
        // Registered before anything is started, so a signal during the initial build or the dev
        // server's startup wait still stops whatever was already running.
        using var exitEvent = new ManualResetEventSlim(false);

        void Shutdown(string reason)
        {
            _shuttingDown = true;
            Console.WriteLine($"\n{reason} — shutting down...");
            KillApp();
            KillDevServer();
            exitEvent.Set();
        }

        Console.CancelKeyPress += (_, e) =>
        {
            // Cancel the default terminate so our cleanup runs; the wait below then unblocks.
            e.Cancel = true;
            Shutdown("Ctrl+C");
        };

        // ProcessExit is the last-resort net for exits we don't otherwise intercept; it must run the
        // kill synchronously because the runtime tears down immediately after the handler returns.
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (!_shuttingDown)
            {
                _shuttingDown = true;
                KillApp();
                KillDevServer();
            }
        };

        // SIGTERM (`kill`, container stop) and SIGHUP (terminal closed) are not surfaced through
        // CancelKeyPress. Register them so the child app is always cleaned up. PosixSignalRegistration
        // is a no-op contract on Windows for these signals, so guard the registration to Unix.
        var signalRegistrations = new List<IDisposable>();
        if (!OperatingSystem.IsWindows())
        {
            foreach (var signal in (PosixSignal[])[PosixSignal.SIGTERM, PosixSignal.SIGHUP])
            {
                var captured = signal;
                signalRegistrations.Add(PosixSignalRegistration.Create(signal, ctx =>
                {
                    // Cancel the default action (process death) so our cleanup completes first, then
                    // unblock the main thread to exit normally with the cleanup already done.
                    ctx.Cancel = true;
                    Shutdown(captured.ToString());
                }));
            }
        }

        FileSystemWatcher? csWatcher = null;
        FileSystemWatcher? frontendWatcher = null;
        try
        {
            // One MSBuild evaluation resolves the output directory (and, for a multi-targeted project,
            // the framework to build and run), so a net11.0 app is launched from its real bin/Debug/net11.0.
            var buildTarget = MsBuildQuery.ResolveDevBuildTarget(_dotnet, projectDir);
            _framework = buildTarget.Framework;
            if (_framework is not null)
                Console.WriteLine($"  Multi-targeted project: building and running {_framework}");

            // Initial build
            if (!Build(projectDir))
            {
                if (_shuttingDown)
                    return 0;

                Console.Error.WriteLine("Initial build failed.");
                return 1;
            }

            _outputDir = buildTarget.OutputDir is { } outputDir && Directory.Exists(outputDir)
                ? outputDir
                : Path.Combine(projectDir, "bin", "Debug", "net10.0"); // query failed: the legacy guess

            // Start the frontend dev server before launching the app so the webview has something to load.
            if (_viteMode)
                StartVite(frontendDir);
            else if (devServer is not null)
            {
                _devServerUrl = devServer.Url;
                StartConfiguredDevServer(projectDir, devServer);
            }

            // Reserve the in-place reload channel before the app launches: the child gets the port and a
            // per-run token via environment variables and binds a loopback-only listener (dev builds only).
            SetupReloadChannel();

            // Launch app
            LaunchApp(projectDir, projectName);

            // Setup C# file watcher. Deleted/Renamed are included so removing or moving a source file
            // also triggers a rebuild (a stale build would otherwise keep the deleted type alive).
            csWatcher = new FileSystemWatcher(projectDir, "*.cs")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
            };
            csWatcher.Changed += (_, e) => OnSourceChanged(projectDir, projectName, e.FullPath);
            csWatcher.Created += (_, e) => OnSourceChanged(projectDir, projectName, e.FullPath);
            csWatcher.Deleted += (_, e) => OnSourceChanged(projectDir, projectName, e.FullPath);
            csWatcher.Renamed += (_, e) => OnSourceChanged(projectDir, projectName, e.FullPath);
            csWatcher.EnableRaisingEvents = true;

            // Setup frontend (wwwroot) file watcher. In Vite mode the UI is served by the Vite dev
            // server (which has its own HMR), so wwwroot is the production output and is not watched.
            if (!_viteMode && Directory.Exists(wwwrootDir))
            {
                frontendWatcher = new FileSystemWatcher(wwwrootDir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                frontendWatcher.Changed += (_, e) => OnFrontendChanged(projectDir, projectName, e.FullPath);
                frontendWatcher.Created += (_, e) => OnFrontendChanged(projectDir, projectName, e.FullPath);
                frontendWatcher.Deleted += (_, e) => OnFrontendChanged(projectDir, projectName, e.FullPath);
                frontendWatcher.Renamed += (_, e) => OnFrontendChanged(projectDir, projectName, e.FullPath);
                frontendWatcher.EnableRaisingEvents = true;
                Console.WriteLine("Watching wwwroot/ for frontend changes (in-place page reload)");
            }

            Console.WriteLine("Watching for changes... (Ctrl+C to stop)");
            Console.WriteLine();

            exitEvent.Wait();
        }
        finally
        {
            foreach (var registration in signalRegistrations)
                registration.Dispose();

            csWatcher?.Dispose();
            frontendWatcher?.Dispose();
            DisposeTimers();
            // Belt-and-suspenders: ensure nothing is left running even if we exited the wait for an
            // unexpected reason without going through Shutdown().
            KillApp();
            KillDevServer();
        }

        return 0;
    }

    /// <summary>Reads the optional <c>dev</c> section of the project's <c>ryn.json</c>, or null when there is none.</summary>
    private static DevServerSettings? ReadDevServerSettings(string projectDir)
    {
        var rynJsonPath = Path.Combine(projectDir, "ryn.json");
        if (!File.Exists(rynJsonPath))
            return null;

        try
        {
            return DevSettingsParser.Parse(File.ReadAllText(rynJsonPath), message =>
                Console.Error.WriteLine($"  {message}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable ryn.json: run without a dev server, like an absent one.
            return null;
        }
    }

    private static bool HasFlag(ReadOnlySpan<string> args, string flag)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, flag, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="frontendDir"/> looks like a Vite project: it has a
    /// <c>vite.config.*</c> file, or a <c>package.json</c> that declares a <c>dev</c> script.
    /// </summary>
    private static bool IsViteProject(string frontendDir)
    {
        if (!Directory.Exists(frontendDir))
            return false;

        foreach (var ext in (string[])["ts", "js", "mts", "mjs", "cts", "cjs"])
        {
            if (File.Exists(Path.Combine(frontendDir, "vite.config." + ext)))
                return true;
        }

        var packageJson = Path.Combine(frontendDir, "package.json");
        if (File.Exists(packageJson))
        {
            try
            {
                // A lightweight text probe (no JSON deserialization) keeps this NativeAOT-safe and
                // avoids pulling a serializer context into the CLI just to read one field.
                var text = File.ReadAllText(packageJson);
                if (text.Contains("\"dev\"", StringComparison.Ordinal))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable package.json — fall through to "not a vite project".
            }
        }

        return false;
    }

    private static bool Build(string projectDir)
    {
        Console.WriteLine("  Building...");
        var psi = new ProcessStartInfo
        {
            FileName = _dotnet,
            WorkingDirectory = projectDir,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("q");
        if (_framework is not null)
        {
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(_framework);
        }

        var process = Process.Start(psi);
        process?.WaitForExit();
        return process?.ExitCode == 0;
    }

    /// <summary>
    /// Reserves the in-place reload channel: a free loopback port plus a per-run random token, handed
    /// to the child app through environment variables when it launches. If no port can be reserved the
    /// channel stays disabled and frontend changes restart the app (the pre-channel behavior).
    /// </summary>
    private static void SetupReloadChannel()
    {
        _reloadPort = FindFreeLoopbackPort();
        if (_reloadPort == 0)
        {
            Console.Error.WriteLine("  Could not reserve a loopback port for the in-place reload channel; frontend changes will restart the app instead.");
            return;
        }

        Span<byte> tokenBytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(tokenBytes);
        _reloadToken = Convert.ToHexString(tokenBytes);
        Console.WriteLine($"  In-place reload channel ready on 127.0.0.1:{_reloadPort}");
    }

    private static int FindFreeLoopbackPort()
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The reload handshake itself (internal for tests): connect to the app's dev reload listener,
    /// present the per-run token, and return true only when the app replied <c>OK</c>.
    /// </summary>
    internal static bool SendReload(string token, int port)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(IPAddress.Loopback, port);
            if (!connect.Wait(TimeSpan.FromSeconds(2)) || !client.Connected)
                return false;

            using var stream = client.GetStream();
            client.SendTimeout = 2000;
            client.ReceiveTimeout = 2000;

            stream.Write(Encoding.ASCII.GetBytes(token + "\n"));

            // Read the single-line reply ("OK" or "DENIED"); anything else/timeout counts as failure.
            var buffer = new byte[16];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = stream.Read(buffer, length, buffer.Length - length);
                if (read == 0)
                    return false;

                length += read;
                var newline = Array.IndexOf(buffer, (byte)'\n', 0, length);
                if (newline >= 0)
                    return Encoding.ASCII.GetString(buffer, 0, newline) == "OK";
            }

            return false;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or AggregateException)
        {
            return false;
        }
    }

    /// <summary>
    /// Asks the running app (over the dev reload channel) to reload its page in place. Returns false
    /// when the channel is disabled or the app did not accept the request, so the caller can fall back
    /// to restarting the app.
    /// </summary>
    private static bool SendReload()
    {
        string token;
        int port;
        lock (_lock)
        {
            if (_shuttingDown || _reloadToken is null || _reloadPort == 0)
                return false;
            token = _reloadToken;
            port = _reloadPort;
        }

        return SendReload(token, port);
    }

    /// <summary>
    /// Starts <c>npm run dev</c> in the frontend directory and waits (up to a timeout) for the Vite
    /// dev server to start accepting connections. Failures are reported but non-fatal: the app still
    /// launches in Vite mode, where it will show a connection error until the server is reachable.
    /// </summary>
    private static void StartVite(string frontendDir)
    {
        if (!Directory.Exists(frontendDir))
        {
            Console.Error.WriteLine($"  --vite: no frontend/ directory at {frontendDir}; skipping Vite dev server.");
            return;
        }

        var npm = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
        var psi = new ProcessStartInfo
        {
            FileName = npm,
            WorkingDirectory = frontendDir,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("dev");

        StartDevServer(psi, ViteDevUrl, "Vite dev server",
            $"is Node.js installed and on PATH? Run it manually: cd {frontendDir} && npm run dev");
    }

    /// <summary>
    /// Starts the frontend dev server configured in <c>ryn.json</c> (<c>dev.command</c>) in the project
    /// directory and waits for <c>dev.url</c> to start accepting connections. A server that is already
    /// listening on the URL is reused, matching the Vite path.
    /// </summary>
    private static void StartConfiguredDevServer(string projectDir, DevServerSettings devServer)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = projectDir,
            UseShellExecute = false,
        };

        // Run through the platform shell so compound commands (`npm run dev`, `python -m http.server`,
        // env-prefixing) work without re-implementing shell parsing. The command is passed through
        // verbatim, never interpolated.
        if (OperatingSystem.IsWindows())
        {
            // `cmd /s /c "<command>"`: /s strips exactly the outer quotes and runs the rest as written,
            // so quotes inside the command survive (ArgumentList would escape them as \", which cmd does
            // not understand). /d skips the registry AutoRun hook.
            psi.FileName = "cmd.exe";
            psi.Arguments = $"/d /s /c \"{devServer.Command}\"";
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(devServer.Command);
        }

        StartDevServer(psi, devServer.Url, $"dev server ({devServer.Command})", "check dev.command in ryn.json.");
    }

    /// <summary>
    /// Starts a frontend dev server process (unless something is already listening on <paramref
    /// name="url"/>) and waits for the URL to answer. Failures are reported but non-fatal: the app
    /// still launches and shows a connection error until the server is reachable.
    /// </summary>
    private static void StartDevServer(ProcessStartInfo psi, Uri url, string label, string failureHint)
    {
        if (IsPortOpen(url.IdnHost, url.Port))
        {
            // A dev server is already listening (e.g. the user ran it themselves).
            Console.WriteLine($"  {label} already running at {url}");
            return;
        }

        Console.WriteLine($"  Starting {label}...");

        try
        {
            lock (_lock)
            {
                // Shutdown began during the initial build: start nothing nobody would stop.
                if (_shuttingDown)
                    return;
                _devServerProcess = Process.Start(psi);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine($"  Could not start {label}: {failureHint}");
            return;
        }

        if (WaitForPort(url.IdnHost, url.Port, TimeSpan.FromSeconds(30)))
            Console.WriteLine($"  {label} ready at {url}");
        else if (!_shuttingDown)
            Console.Error.WriteLine($"  {label} did not become ready at {url} within 30s.");
    }

    /// <summary>Blocks until the TCP port accepts a connection, the timeout elapses, or shutdown begins.</summary>
    private static bool WaitForPort(string host, int port, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !_shuttingDown)
        {
            // Give up early if the dev-server process died (e.g. a missing dependency).
            Process? devServer;
            lock (_lock)
                devServer = _devServerProcess;
            if (devServer is { HasExited: true })
                return false;

            if (IsPortOpen(host, port))
                return true;

            Thread.Sleep(250);
        }

        return false;
    }

    private static bool IsPortOpen(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(host, port);
            return connect.Wait(TimeSpan.FromMilliseconds(500)) && client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or AggregateException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static void LaunchApp(string projectDir, string projectName)
    {
        var outputDir = _outputDir;
        var exeName = OperatingSystem.IsWindows() ? projectName + ".exe" : projectName;
        var executable = Path.Combine(outputDir, exeName);

        if (!File.Exists(executable))
        {
            Console.Error.WriteLine($"  Executable not found: {executable}");
            return;
        }

        Console.WriteLine($"  Launching {projectName}...");

        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = outputDir,
            UseShellExecute = false,
        };

        // Forward --vite so the scaffolded Program.cs points the webview at the Vite dev server
        // instead of loading the static wwwroot files.
        if (_viteMode)
            psi.ArgumentList.Add("--vite");

        // Dev-only handshake for the in-place reload channel (and, in dev-server mode, the URL the
        // webview should open). The app only honors these when it is a debug build, so a shipped
        // Release binary ignores them entirely.
        if (_reloadToken is not null && _reloadPort != 0)
        {
            psi.EnvironmentVariables[ReloadPortVariable] = _reloadPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            psi.EnvironmentVariables[ReloadTokenVariable] = _reloadToken;
        }

        if (_devServerUrl is not null)
            psi.EnvironmentVariables[DevUrlVariable] = _devServerUrl.ToString();

        // Assign under the lock so a concurrent KillApp (from a signal handler racing a rebuild)
        // never observes a half-published _appProcess or leaks one it didn't see (CLI-19).
        lock (_lock)
        {
            // If shutdown began between the caller's decision to launch and here, don't start a
            // process that nobody will reap.
            if (_shuttingDown)
                return;
            _appProcess = Process.Start(psi);
        }
    }

    private static void KillApp()
    {
        lock (_lock)
        {
            if (_appProcess is { HasExited: false })
                StopProcessTree(_appProcess);

            _appProcess = null;
        }
    }

    /// <summary>
    /// Stops <paramref name="process"/> the way closing it does, so its exit handlers run, then force-kills
    /// whatever is left of its process tree. On Unix it gets SIGINT (a Ryn app stops its loop as on Ctrl+C),
    /// on Windows WM_CLOSE to its main window; it is killed outright if it has not exited within
    /// <see cref="GracefulStopTimeout"/>. A plain tree kill (SIGKILL / TerminateProcess) would skip the
    /// handlers and lose, for example, the store plugin's last debounced writes.
    /// </summary>
    internal static void StopProcessTree(Process process)
    {
        // Snapshot the tree first: once the process has exited, the children it leaves running are
        // re-parented and can no longer be found through it, yet must not outlive ryn dev (CLI-19).
        var descendants = SnapshotDescendants(process.Id);

        var closing = OperatingSystem.IsWindows()
            ? process.CloseMainWindow()
            : SendSignal(process.Id, SigInt) == 0;
        if (!closing || !process.WaitForExit(GracefulStopTimeout))
            KillTree(process);

        foreach (var (pid, startTime) in descendants)
        {
            try
            {
                using var descendant = Process.GetProcessById(pid);
                if (descendant.StartTime == startTime) // the same process, not a recycled pid
                    KillTree(descendant);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
        }
    }

    private static void KillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* already exited */ }
    }

    /// <summary>
    /// The live descendants of <paramref name="rootPid"/> with their start times, read from <c>ps</c> on
    /// Unix. Empty on Windows (no parent-pid API; Ryn sidecars there die with the app's job object) and
    /// when <c>ps</c> is unavailable, in which case only the process itself is stopped.
    /// </summary>
    private static List<(int Pid, DateTime StartTime)> SnapshotDescendants(int rootPid)
    {
        var descendants = new List<(int Pid, DateTime StartTime)>();
        if (OperatingSystem.IsWindows())
            return descendants;

        string table;
        try
        {
            using var ps = Process.Start(new ProcessStartInfo("ps")
            {
                ArgumentList = { "-A", "-o", "pid=", "-o", "ppid=" },
                RedirectStandardOutput = true,
                UseShellExecute = false,
            });
            if (ps is null)
                return descendants;
            table = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return descendants;
        }

        var children = new Dictionary<int, List<int>>();
        foreach (var line in table.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 &&
                int.TryParse(fields[0], System.Globalization.CultureInfo.InvariantCulture, out var pid) &&
                int.TryParse(fields[1], System.Globalization.CultureInfo.InvariantCulture, out var parent))
            {
                if (!children.TryGetValue(parent, out var list))
                    children[parent] = list = [];
                list.Add(pid);
            }
        }

        var pending = new Queue<int>([rootPid]);
        while (pending.Count > 0)
        {
            if (!children.TryGetValue(pending.Dequeue(), out var direct))
                continue;

            foreach (var pid in direct)
            {
                pending.Enqueue(pid);
                try
                {
                    using var descendant = Process.GetProcessById(pid);
                    descendants.Add((pid, descendant.StartTime));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Exited since the snapshot.
                }
            }
        }

        return descendants;
    }

    // System32 is the tightest safe search path (a no-op on Unix, where libc loads by name); it satisfies
    // CA5392 the same way the FileSystem plugin's libc imports do.
    [DllImport("libc", SetLastError = true, EntryPoint = "kill")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SendSignal(int pid, int signal);

    private static void KillDevServer()
    {
        lock (_lock)
        {
            if (_devServerProcess is { HasExited: false })
            {
                try { _devServerProcess.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* already exited */ }
            }

            _devServerProcess = null;
        }
    }

    /// <summary>
    /// Mirrors <paramref name="sourceDir"/> (the project's <c>wwwroot/</c>) into <paramref name="targetDir"/>
    /// (the output's): copies new and changed files and, crucially, deletes output files and directories
    /// whose source no longer exists. Without the delete pass a removed asset would linger in the running
    /// app's content directory (CLI-12). Returns true when the output changed.
    /// </summary>
    /// <remarks>
    /// Unchanged files (same length and last-write time) are never copied again. Besides keeping a large
    /// wwwroot cheap to sync, this is what ends the dev loop: on macOS, copying a file raises a change
    /// event for its <em>source</em>, so re-copying everything on each change fed the watcher its own
    /// echo and reloaded the page forever. Now the echo finds nothing to copy and reloads nothing.
    /// </remarks>
    internal static bool SyncFrontendFiles(string sourceDir, string targetDir)
    {
        var changed = false;

        if (!Directory.Exists(sourceDir))
        {
            // The whole wwwroot was removed; clear the mirrored output so nothing stale is served.
            if (Directory.Exists(targetDir))
            {
                try { Directory.Delete(targetDir, recursive: true); changed = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort */ }
            }

            return changed;
        }

        Directory.CreateDirectory(targetDir);

        // Copy new/changed files, stamping each copy with its source's write time so the next sync
        // recognizes it as up to date.
        foreach (var sourceFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = sourceFile[sourceDir.Length..].TrimStart(Path.DirectorySeparatorChar);
            var targetFile = Path.Combine(targetDir, relativePath);

            var source = new FileInfo(sourceFile);
            var target = new FileInfo(targetFile);
            if (target.Exists && target.Length == source.Length && target.LastWriteTimeUtc == source.LastWriteTimeUtc)
                continue;

            var targetFileDir = Path.GetDirectoryName(targetFile);
            if (targetFileDir is not null)
                Directory.CreateDirectory(targetFileDir);

            try
            {
                File.Copy(sourceFile, targetFile, overwrite: true);
                File.SetLastWriteTimeUtc(targetFile, source.LastWriteTimeUtc);
                changed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort */ }
        }

        // Delete output files whose source has been removed.
        foreach (var targetFile in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = targetFile[targetDir.Length..].TrimStart(Path.DirectorySeparatorChar);
            var sourceFile = Path.Combine(sourceDir, relativePath);
            if (!File.Exists(sourceFile))
            {
                try { File.Delete(targetFile); changed = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort */ }
            }
        }

        // Prune now-empty output directories left behind by deletions (deepest first).
        foreach (var targetSubDir in Directory.EnumerateDirectories(targetDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(p => p.Length))
        {
            var relativePath = targetSubDir[targetDir.Length..].TrimStart(Path.DirectorySeparatorChar);
            var sourceSubDir = Path.Combine(sourceDir, relativePath);
            if (!Directory.Exists(sourceSubDir))
            {
                try { Directory.Delete(targetSubDir, recursive: true); changed = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort */ }
            }
        }

        return changed;
    }

    private static void OnSourceChanged(string projectDir, string projectName, string filePath)
    {
        // Skip obj/bin directories.
        if (filePath.Contains(Path.Combine("", "obj", ""), StringComparison.OrdinalIgnoreCase) ||
            filePath.Contains(Path.Combine("", "bin", ""), StringComparison.OrdinalIgnoreCase))
            return;

        // Trailing-edge debounce: (re)arm the timer on every event so the rebuild runs once, after
        // the burst settles. Earlier code used a leading-edge guard that silently dropped any change
        // arriving inside the 300ms window — including the last one (CLI-12).
        lock (_lock)
        {
            if (_shuttingDown)
                return;

            _csTimer ??= new Timer(_ => RebuildAndRelaunch(projectDir, projectName));
            _csTimer.Change(DebounceQuiet, Timeout.InfiniteTimeSpan);
        }
    }

    private static void OnFrontendChanged(string projectDir, string projectName, string filePath)
    {
        lock (_lock)
        {
            if (_shuttingDown)
                return;

            _frontendTimer ??= new Timer(_ => RefreshFrontend(projectDir, projectName));
            _frontendTimer.Change(DebounceQuiet, Timeout.InfiniteTimeSpan);
        }
    }

    private static void RebuildAndRelaunch(string projectDir, string projectName)
    {
        // The debounce timer can fire just as shutdown begins; bail before doing anything heavy.
        if (_shuttingDown)
            return;

        Console.WriteLine("  C# change detected.");
        Console.WriteLine("  Rebuilding...");

        lock (_lock)
        {
            if (_shuttingDown)
                return;

            KillApp();

            if (Build(projectDir))
            {
                LaunchApp(projectDir, projectName);
            }
            else
            {
                Console.Error.WriteLine("  Build failed. Waiting for next change...");
            }
        }
    }

    private static void RefreshFrontend(string projectDir, string projectName)
    {
        if (_shuttingDown)
            return;

        bool changed;
        lock (_lock)
        {
            if (_shuttingDown)
                return;

            changed = SyncFrontendFiles(Path.Combine(projectDir, "wwwroot"), Path.Combine(_outputDir, "wwwroot"));
        }

        // Nothing differed from the output: a save that changed nothing, or the event macOS raises on a
        // file the previous sync copied from. Reloading for it would loop forever.
        if (!changed)
            return;

        Console.WriteLine("  Frontend change synced to the output (no rebuild).");

        // Preferred path: ask the running app to reload its page in place (CMP-07); the window and the
        // app process (with its C# state) survive. The app re-runs its current navigation, so scheme-
        // served wwwroot content, local-server content and dev-server URLs all pick up the change.
        if (SendReload())
        {
            Console.WriteLine("  Reloaded the page in place.");
            return;
        }

        // Fallback when the channel is unavailable (channel disabled, a Release-style build that
        // ignores it, the listener bind lost its port, or the app already exited): restart the app,
        // matching the pre-channel behavior.
        Console.WriteLine("  Reload channel unavailable; restarting the app...");
        lock (_lock)
        {
            if (_shuttingDown)
                return;

            KillApp();
            LaunchApp(projectDir, projectName);
        }
    }

    private static void DisposeTimers()
    {
        lock (_lock)
        {
            _csTimer?.Dispose();
            _csTimer = null;
            _frontendTimer?.Dispose();
            _frontendTimer = null;
        }
    }
}
