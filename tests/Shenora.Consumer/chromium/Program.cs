using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shenora;
using Shenora.Chromium;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;
using Shenora.Core.WebView;

namespace Notes;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var line = new CommandLine(args);
        Driven.Start(line);

        var builder = ShenoraApplication.CreateBuilder(new ShenoraApplicationOptions
        {
            Args = args,
            ApplicationName = "Notes",
        });

        builder.UseChromium(new ChromiumHostOptions
        {
            ResourceProvider = new EmbeddedResourceProvider(new EmbeddedResourceProviderOptions
            {
                Assembly = typeof(Program).Assembly,
                ResourcePrefix = "Notes.wwwroot",
            }),
            Window = new ChromiumWindowOptions
            {
                Title = "Notes",
                Width = 900,
                Height = 640,
                Path = "index.html",
                FramelessChrome = false,
            },
            Shell = new ShellInfo
            {
                Name = "chromium",
                Capabilities = [ShellCapability.WindowChrome, ShellCapability.ColorScheme],
            },
            // The saved choice of a user who picked light. The page changes it to dark, on any machine a real change.
            ColorScheme = ColorScheme.Light,
            SingleInstance = new SingleInstanceHostOptions { OnActivated = (_, launch) => Driven.Activated(launch.Arguments) },
        });
        builder.Services.AddLogging(logging => logging.AddConsole());
        builder.Services.AddShenoraColorScheme();
        builder.Services.AddSingleton(sp => new SessionProfiles(sp.GetRequiredService<ChromiumSessionHost>().ProfilesDirectory));
        builder.Services.AddSingleton(line);
        builder.Services.AddSingleton<Installation>();
        builder.Services.AddIpcModule<NotesModule>();
        builder.OnStarting(_ => Driven.Starting(line));
        builder.OnStopping(_ => Console.WriteLine("CONSUMER: stopped"));

        using (var app = builder.Build()) app.Run();
        Console.WriteLine("CONSUMER: ended");
    }
}
