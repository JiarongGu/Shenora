using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Shenora;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;
using Shenora.Core.WebView;
using Shenora.Windows;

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

        builder.Services.AddSingleton(sp => new WebViewHostOptions
        {
            Environment = new WebViewEnvironmentOptions
            {
                UserDataFolder = sp.GetRequiredService<ShenoraPaths>().DataArea("webview2"),
            },
            VirtualHost = "notes.local",
            ResourceProvider = new EmbeddedResourceProvider(new EmbeddedResourceProviderOptions
            {
                Assembly = typeof(Program).Assembly,
                ResourcePrefix = "Notes.wwwroot",
            }),
            ColorScheme = sp.GetService<IColorScheme>(),
            // With its browser process gone, the control can show nothing more: the page opens again in a new one.
            OnProcessFailed = failed =>
            {
                if (failed.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return false;
                sp.GetRequiredService<MainForm>().OpenPageAgain();
                return true;
            },
        });
        builder.Services.AddLogging(logging => logging.AddConsole());
        builder.Services.AddShenoraColorScheme();
        builder.Services.AddSingleton(sp => new SessionProfiles(sp.GetRequiredService<ShenoraPaths>().DataArea("sessions")));
        builder.Services.AddSingleton(line);
        builder.Services.AddSingleton<Installation>();
        builder.Services.AddIpcModule<NotesModule>();
        builder.Services.AddSingleton<MainForm>();
        builder.OnStopping(_ => Console.WriteLine("CONSUMER: stopped"));

        builder.UseWindows(new WindowsHostOptions
        {
            MainForm = sp => sp.GetRequiredService<MainForm>(),
            // The saved choice of a user who picked light. The page changes it to dark, on any machine a real change.
            ColorScheme = ColorScheme.Light,
            SingleInstance = new SingleInstanceHostOptions { OnActivated = (_, launch) => Driven.Activated(launch.Arguments) },
        });

        using (var app = builder.Build()) app.Run();
        Console.WriteLine("CONSUMER: ended");
    }
}
