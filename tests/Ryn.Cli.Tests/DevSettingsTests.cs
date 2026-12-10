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

    [Theory]
    [InlineData("http://example.com:5173")]
    [InlineData("http://192.168.1.20:5173")]
    [InlineData("https://localhost:5173")]
    public void Parse_NonLoopbackOrHttpsUrl_WarnsAndReturnsNull(string value)
    {
        // The app only honors an http loopback dev URL (its origin gets IPC), so anything else would
        // silently never load: say so up front.
        string? warning = null;
        var settings = DevSettingsParser.Parse(
            $$"""{ "dev": { "command": "npm run dev", "url": "{{value}}" } }""",
            message => warning = message);

        settings.Should().BeNull();
        warning.Should().Contain("loopback");
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000", "http://127.0.0.1:8000/")]
    [InlineData("http://[::1]:8000", "http://[::1]:8000/")]
    public void Parse_LoopbackIpUrl_IsAccepted(string value, string expected)
    {
        DevSettingsParser.Parse(
            $$"""{ "dev": { "command": "python3 -m http.server 8000", "url": "{{value}}" } }""",
            _ => { })!
            .Url.AbsoluteUri.Should().Be(expected);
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

    // --- reload handshake (against a stand-in for the app's listener) ---

    [Theory]
    [InlineData("OK\n", true)]
    [InlineData("DENIED\n", false)]
    [InlineData("FAILED\n", false)]
    [InlineData("", false)]
    public async Task SendReload_SendsTheTokenLineAndSucceedsOnlyOnOk(string reply, bool expected)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // The CLI handshake blocks, so it runs beside the stand-in listener below.
        var sendTask = Task.Run(() => DevCommand.SendReload("the-token", port));

        string request;
        using (var client = await listener.AcceptTcpClientAsync())
        {
            var stream = client.GetStream();
            var buffer = new byte[64];
            int length = 0, read;
            while (Array.IndexOf(buffer, (byte)'\n', 0, length) < 0 &&
                   (read = await stream.ReadAsync(buffer.AsMemory(length))) > 0)
                length += read;
            request = Encoding.ASCII.GetString(buffer, 0, length);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
        }

        request.Should().Be("the-token\n");
        #pragma warning disable CA2007, xUnit1030 // xUnit forbids ConfigureAwait(false) in tests; CA2007 demands it. Existing tests suppress CA2007 regions too.
        (await sendTask.ConfigureAwait(false)).Should().Be(expected);
        #pragma warning restore CA2007, xUnit1030
    }

    [Fact]
    public void SendReload_NothingListening_ReturnsFalse()
    {
        // A dead app must be reported as "reload failed" so the CLI restarts it instead of hanging.
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        DevCommand.SendReload("the-token", port).Should().BeFalse();
    }
}
