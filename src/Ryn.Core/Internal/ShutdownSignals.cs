using System.Runtime.InteropServices;

namespace Ryn.Core.Internal;

/// <summary>
/// Routes the requests to stop a running app through one path: Ctrl+C (SIGINT, which .NET raises as
/// <see cref="Console.CancelKeyPress"/>) and, on Unix, SIGTERM (<c>kill</c>, systemd, session logout,
/// <c>ryn dev</c>). Both cancel the default termination and invoke the same callback, which quits the
/// event loop so the app shuts down normally: <c>RunAsync</c> returns, and disposal and
/// <see cref="AppDomain.ProcessExit"/> handlers (the store plugin's flush, for one) run. Every repeat signal
/// takes the same path; only SIGKILL ends the process outright.
/// </summary>
/// <remarks>
/// Since .NET 10 the runtime no longer handles SIGTERM itself, so without the registration the operating
/// system's default action killed the app on the spot and no exit handler ran. Windows console control
/// events (CTRL_CLOSE, CTRL_SHUTDOWN) are left alone: the system terminates the process as soon as the
/// handler returns, so an asynchronous orderly shutdown cannot be requested from there, and a GUI app
/// does not receive them at all.
/// </remarks>
internal sealed class ShutdownSignals : IDisposable
{
    private readonly Action _requestShutdown;
    private readonly PosixSignalRegistration? _terminate;

    public ShutdownSignals(Action requestShutdown)
    {
        _requestShutdown = requestShutdown;
        Console.CancelKeyPress += OnCancelKeyPress;
        if (!OperatingSystem.IsWindows())
            _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        _requestShutdown();
    }

    private void OnTerminate(PosixSignalContext context)
    {
        context.Cancel = true;
        _requestShutdown();
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
        _terminate?.Dispose();
    }
}
