using System.Text.Json;

namespace Ryn.Cli.Commands;

/// <summary>
/// A configured frontend dev server from <c>ryn.json</c>: the shell command that starts it and the
/// <c>http</c> loopback URL it serves on. Both keys are required; the command runs in the project directory.
/// </summary>
internal sealed record DevServerSettings(string Command, Uri Url);

/// <summary>
/// Parses the optional <c>dev</c> section of <c>ryn.json</c>:
/// <code>
/// { "dev": { "command": "npm run dev", "url": "http://localhost:5173" } }
/// </code>
/// When present and complete, <c>ryn dev</c> starts the command, waits for <c>url</c> to answer, and
/// points the webview at it (Vite-style dev servers then drive their own HMR). The URL must be
/// <c>http</c> on <c>localhost</c>, <c>127.0.0.1</c> or <c>[::1]</c>: the app trusts its origin for IPC and
/// only honors a loopback dev URL. The parse is a lightweight <see cref="JsonDocument"/> walk, no
/// serializer context, matching how the bundle command reads <c>ryn.json</c>.
/// </summary>
internal static class DevSettingsParser
{
    internal static DevServerSettings? Parse(string json, Action<string> warn)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            // Malformed ryn.json: ignore silently, exactly like the bundle command's metadata read.
            return null;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("dev", out var dev) || dev.ValueKind != JsonValueKind.Object)
                return null;

            var hasCommand = dev.TryGetProperty("command", out var commandEl) && commandEl.ValueKind == JsonValueKind.String;
            var hasUrl = dev.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String;

            // One key without the other is a config mistake the user should hear about, not a silent
            // no-op, but it is still non-fatal: plain static wwwroot dev keeps working.
            if (hasCommand != hasUrl)
            {
                warn("ryn.json: the dev section needs both \"command\" and \"url\"; ignoring it.");
                return null;
            }

            if (!hasCommand)
                return null;

            var command = commandEl.GetString();
            var urlText = urlEl.GetString();
            if (string.IsNullOrWhiteSpace(command) || string.IsNullOrWhiteSpace(urlText))
            {
                warn("ryn.json: the dev section has empty \"command\" or \"url\"; ignoring it.");
                return null;
            }

            if (!Uri.TryCreate(urlText, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttp ||
                !(url.IsLoopback || url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            {
                warn($"ryn.json: dev.url '{urlText}' is not an http loopback URL (http://localhost:<port>, http://127.0.0.1:<port> or http://[::1]:<port>); ignoring the dev section.");
                return null;
            }

            return new DevServerSettings(command, url);
        }
    }
}
