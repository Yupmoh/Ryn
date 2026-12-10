using System.Text.Json;
using System.Text.Json.Serialization;
using Ryn.Core;
using Ryn.Ipc;

namespace SingleInstanceApp;

internal static class Program
{
    // The last launch handed over by a second instance, for a page that loads after it arrived.
    private static string _lastForward = "\"(none yet)\"";

    public static string LastForward => Volatile.Read(ref _lastForward);

    [System.STAThread]
    private static void Main(string[] args)
    {
        var html = """
            <!DOCTYPE html>
            <html>
            <head><meta charset="utf-8" /><title>Ryn Single Instance</title>
            <style>
                body { font-family: -apple-system, system-ui, sans-serif; background: #101018; color: #e6e6f0;
                       display: flex; flex-direction: column; align-items: center; justify-content: center;
                       height: 100vh; gap: 12px; }
                h1 { color: #7c3aed; font-size: 1.4em; }
                pre { background: #1a1a2e; padding: 16px; border-radius: 8px; min-width: 420px;
                      min-height: 60px; font-size: 0.9em; }
            </style></head>
            <body>
                <h1>Ryn single-instance demo</h1>
                <pre id="last">Launch the app again: the new process hands over its arguments and exits.</pre>
                <script>
                    const show = (launch) =>
                        document.getElementById('last').textContent = JSON.stringify(launch, null, 2);
                    window.__ryn.on('app.secondInstance', show);
                    window.__ryn.invoke('app.getLastForward', {}).then((json) => show(JSON.parse(json)));
                </script>
            </body>
            </html>
            """;

        // `--background` keeps this instance where it is when later launches arrive, demonstrating the
        // ActivateMainWindow opt-out.
        var stayInBackground = args.Contains("--background");

        var app = RynApplication.CreateBuilder()
            .UseSingleInstance("com.ryn.samples.single-instance")
            .ConfigureOptions(opts =>
            {
                opts.Title = "Ryn Single Instance";
                opts.Width = 560;
                opts.Height = 320;
                opts.Html = html;
            })
            .ConfigureServices(services => services.AddRynCommands())
            .Build();

        app.SecondInstanceLaunched += (_, e) =>
        {
            Console.WriteLine($"[primary] second launch: args [{string.Join(", ", e.Args)}] cwd '{e.WorkingDirectory}'");
            e.ActivateMainWindow = !stayInBackground;
            Volatile.Write(ref _lastForward, JsonSerializer.Serialize(
                new ForwardedSampleLaunch([.. e.Args], e.WorkingDirectory),
                SampleJsonContext.Default.ForwardedSampleLaunch));
        };

        app.Run();
    }
}

#pragma warning disable CA1812 // Instantiated by generated DI code
[RynJsonContext(typeof(SampleJsonContext))]
internal sealed class SampleCommands
#pragma warning restore CA1812
{
    [RynCommand("app.getLastForward")]
    public static string GetLastForward() => Program.LastForward;
}

[JsonSerializable(typeof(ForwardedSampleLaunch))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SampleJsonContext : JsonSerializerContext;

internal sealed record ForwardedSampleLaunch(string[] Args, string WorkingDirectory);
