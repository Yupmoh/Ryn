using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Ipc.Tests;

public sealed class CommandCapabilityGateTests
{
    private static CommandCapabilityGate GateFor(RynCapabilities capabilities)
    {
        var services = new ServiceCollection();
        services.AddRynCommands();
        services.AddSingleton(capabilities); // last registration wins over the ryn.json loader
        return services.BuildServiceProvider().GetRequiredService<CommandCapabilityGate>();
    }

    [Fact]
    public void Gate_FollowsTheCommandRulesForAFrameworkEventName()
    {
        var allowList = GateFor(RynCapabilities.FromRules(new Dictionary<string, CapabilityRule>
        {
            ["app"] = new() { Allow = new HashSet<string> { "greet" } },
        }));
        allowList("app.secondInstance").Should().BeFalse("an allow-list without the event name does not deliver it");

        var allowAll = GateFor(RynCapabilities.FromRules(new Dictionary<string, CapabilityRule>
        {
            ["app"] = new() { AllowAll = true },
        }));
        allowAll("app.secondInstance").Should().BeTrue();

        GateFor(RynCapabilities.DenyAll())("app.secondInstance").Should().BeFalse();
        GateFor(RynCapabilities.AllowAll())("app.secondInstance").Should().BeTrue();
    }

    [Fact]
    public void IsAllowed_MatchesThrowIfDenied()
    {
        var capabilities = RynCapabilities.FromRules(new Dictionary<string, CapabilityRule>
        {
            ["fs"] = new() { AllowAll = true, Deny = new HashSet<string> { "remove" } },
        });

        foreach (var command in new[] { "fs.read", "fs.remove", "shell.execute", "noprefix", "__ryn.console" })
        {
            var throws = () => capabilities.ThrowIfDenied(command);
            if (capabilities.IsAllowed(command))
                throws.Should().NotThrow(command);
            else
                throws.Should().Throw<RynCommandDeniedException>(command);
        }
    }
}
