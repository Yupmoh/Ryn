using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Ryn.Cli.Commands;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// The `ryn.json` <c>dev</c> section parsing and the reload-channel handshake used by `ryn dev` (CMP-07).
/// </summary>
public sealed class DevSettingsTests
{
    [Fact]
    public void Parse_NoDevSection_ReturnsNull()
    {
        DevSettingsParser.Parse("""{ "bundle": { "identifier": "com.ryn.app" } }""", _ => { })
            .Should().BeNull();
    }

    [Fact]
    public void Parse_MalformedJson_ReturnsNull()
    {
        DevSettingsParser.Parse("{ not json", _ => { }).Should().BeNull();
    }

    [Fact]
    public void Parse_CompleteSection_ReturnsCommandAndUrl()
    {
        var settings = DevSettingsParser.Parse(
            """{ "dev": { "command": "npm run dev", "url": "http://localhost:5173" } }""",
            _ => { });

        settings.Should().NotBeNull();
        settings!.Command.Should().Be("npm run dev");
        settings.Url.AbsoluteUri.Should().Be("http://localhost:5173/");
    }

    [Fact]
    public void Parse_CommandOnly_WarnsAndReturnsNull()
    {
        string? warning = null;
        var settings = DevSettingsParser.Parse(
            """{ "dev": { "command": "npm run dev" } }""",
            message => warning = message);

        settings.Should().BeNull();
        warning.Should().Contain("command").And.Contain("url");
    }

    [Fact]
    public void Parse_UrlOnly_WarnsAndReturnsNull()
    {
        string? warning = null;
        var settings = DevSettingsParser.Parse(
            """{ "dev": { "url": "http://localhost:5173" } }""",
            message => warning = message);

        settings.Should().BeNull();
        warning.Should().Contain("command").And.Contain("url");
    }

    [Theory]
    [InlineData("ftp://localhost:5173")]
    [InlineData("localhost:5173")]
    [InlineData("")]
    public void Parse_InvalidUrl_WarnsAndReturnsNull(string value)
    {
        string? warning = null;
        var settings = DevSettingsParser.Parse(
            $$"""{ "dev": { "command": "npm run dev", "url": "{{value}}" } }""",
            message => warning = message);

        settings.Should().BeNull();
        warning.Should().NotBeNull();
    }

    [Fact]
    public void Parse_EmptyValues_WarnsAndReturnsNull()
    {
        string? warning = null;
        var settings = DevSettingsParser.Parse(
            """{ "dev": { "command": "", "url": "http://localhost:5173" } }""",
            message => warning = message);

        settings.Should().BeNull();
        warning.Should().NotBeNull();
    }

    [Fact]
    public void Parse_NonStringValues_AreIgnored()
    {
        DevSettingsParser.Parse(
            """{ "dev": { "command": 42, "url": true } }""",
            _ => { })
            .Should().BeNull();
    }

    // --- reload handshake ---

    [Fact]
    public async Task SendReload_AuthorizedToken_ReceivesTokenAndRepliesTrue()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // The CLI handshake runs concurrently with the fake app-side listener below.
        var sendTask = Task.Run(() => DevCommand.SendReload("the-token", port));

        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer);
        var request = Encoding.ASCII.GetString(buffer, 0, read);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("OK\n"));
        #pragma warning disable CA2007, xUnit1030 // xUnit forbids ConfigureAwait(false) in tests; CA2007 demands it. Existing tests suppress CA2007 regions too.
        (await sendTask.ConfigureAwait(false)).Should().BeTrue();
        #pragma warning restore CA2007, xUnit1030
    }

    [Fact]
    public async Task SendReload_DeniedReply_ReturnsFalse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var sendTask = Task.Run(() => DevCommand.SendReload("the-token", port));

        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer);
        read.Should().BeGreaterThan(0);
        #pragma warning disable CA2007, xUnit1030 // xUnit forbids ConfigureAwait(false) in tests; CA2007 demands it. Existing tests suppress CA2007 regions too.
        (await sendTask.ConfigureAwait(false)).Should().BeFalse();
        #pragma warning restore CA2007, xUnit1030
    }

    [Fact]
    public void SendReload_ConnectionRefused_ReturnsFalse()
    {
        // Port 1 on loopback is virtually never listening; a dead app must be reported as
        // "reload failed" so the CLI restarts it instead of hanging.
        DevCommand.SendReload("the-token", 1).Should().BeFalse();
    }
}
