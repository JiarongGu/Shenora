using Shenora;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;
using Shenora.Windows;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace Notes;

internal sealed class MainForm : Form
{
    private readonly WebViewHostOptions _options;
    private readonly IMessageDispatcher _dispatcher;
    private readonly IEventBus _events;
    private WebView2Control? _web;
    private WebViewIpcBridge? _bridge;

    public MainForm(WebViewHostOptions options, IMessageDispatcher dispatcher, IEventBus events)
    {
        _options = options;
        _dispatcher = dispatcher;
        _events = events;
        Text = "Notes";
        ClientSize = new Size(900, 640);
        dispatcher.MapModule(new WindowCommandModule(new WindowCommandOptions { Window = this }));
        Load += (_, _) => OpenPage();
    }

    /// <summary>The page's browser process is gone, and the control with it. Posted: this is asked for inside its event.</summary>
    public void OpenPageAgain() => BeginInvoke(OpenPage);

    private async void OpenPage()
    {
        _bridge?.Dispose();
        _web?.Dispose();
        _web = new WebView2Control { Dock = DockStyle.Fill };
        Controls.Add(_web);
        var host = new WebViewHost(_web, _options);
        // Before InitializeAsync: what is emitted while WebView2 starts is kept for the page from here on.
        _bridge = new WebViewIpcBridge(_web, new WebViewIpcBridgeOptions
        {
            Dispatcher = _dispatcher,
            EventBus = _events,
            Log = AppCallback.Logger(Console.WriteLine),
            Shell = new ShellInfo
            {
                Name = "winforms",
                Capabilities = [ShellCapability.WindowChrome, ShellCapability.ColorScheme],
            },
        });
        try
        {
            await host.InitializeAsync();
            _bridge.Attach();
            host.Navigate();
        }
        catch (OperationCanceledException)
        {
            // The window was closed while WebView2 started: nothing failed, and there is nobody to tell.
            Console.WriteLine("CONSUMER: closed while it was starting");
        }
        catch (Exception ex)
        {
            // No message box: nobody may be looking, and the driver reads this line.
            Console.WriteLine($"CONSUMER: the page did not open: {ex.GetType().Name}: {ex.Message}");
            Environment.ExitCode = 1;
            Close();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _bridge?.Dispose();
        base.Dispose(disposing);
    }
}
