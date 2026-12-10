using Ryn.Ipc;

namespace Ryn.Plugins.Autostart;

#pragma warning disable CA1812 // Instantiated by generated DI code
internal sealed class AutostartCommands(AutostartService service)
#pragma warning restore CA1812
{
    /// <summary>Creates or replaces the entry with the arguments configured in C#. The page cannot choose
    /// arguments: they would persist and run the app with them at every login.</summary>
    [RynCommand("autostart.enable")]
    public void Enable() => service.Enable();

    /// <summary>Removes the entry.</summary>
    [RynCommand("autostart.disable")]
    public void Disable() => service.Disable();

    /// <summary>Whether the entry exists.</summary>
    [RynCommand("autostart.isEnabled")]
    public bool IsEnabled() => service.IsEnabled();
}
