namespace Ryn.Core.Internal;

/// <summary>
/// The launch state a second instance hands to the running primary before exiting: the command-line
/// arguments it received (without argv[0]) and its working directory. Serialized over the
/// single-instance channel as JSON through <see cref="SingleInstanceJsonContext"/> and echoed to the
/// frontend as the <c>app.secondInstance</c> event payload.
/// </summary>
internal sealed record ForwardedLaunch(string[] Args, string WorkingDirectory);
