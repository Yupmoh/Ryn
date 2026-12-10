namespace Ryn.Core.Internal;

/// <summary>
/// Answers whether the app's capability policy (<c>ryn.json</c>) permits a command name. Ryn.Ipc registers
/// it from <c>AddRynCommands()</c>, backed by the same rules that gate command dispatch, so events the
/// framework emits on its own behalf (the single-instance <c>app.secondInstance</c> event) follow the
/// allow-list of the matching command name. Absent when the IPC layer is not registered.
/// </summary>
internal delegate bool CommandCapabilityGate(string command);
