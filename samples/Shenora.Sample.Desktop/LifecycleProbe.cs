using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Shenora.Sample.Logic;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace Shenora.Sample.Desktop;

/// <summary>
/// WebView2's half of <see cref="LifecycleSteps"/>. It takes the place of the startup self-checks, which use the system's
/// media controls and its audio. F5 is POSTED to the web view, as a person's reaches it.
/// </summary>
/// <param name="form">The main window.</param>
/// <param name="web">Its web view, showing the sample's page.</param>
/// <param name="streamProfile">The profile the stream's browsers open. Chromium keeps a lock file in it for as long as a
/// browser process holds it.</param>
internal sealed class LifecycleProbe(Form form, WebView2Control web, string streamProfile) : LifecycleSteps
{
    private static bool _started;
    private readonly string _lock = Path.Combine(streamProfile, "EBWebView", "lockfile");

    /// <summary>Begin, once: every document says it is ready, and the probe itself reloads the page.</summary>
    public static void Start(Form form, WebView2Control web, string streamProfile)
    {
        if (!On || _started) return;
        _started = true;
        _ = new LifecycleProbe(form, web, streamProfile).RunAsync();
    }

    protected override string ShellName => "winforms";

    protected override Task<string> EvaluateAsync(string script) => web.CoreWebView2.ExecuteScriptAsync(script);

    protected override Task CallPageAsync(string method, string parametersJson) => web.CoreWebView2.CallDevToolsProtocolMethodAsync(method, parametersJson);

    protected override Task ReloadPageAsync()
    {
        PostF5();
        return Task.CompletedTask;
    }

    protected override Task<long> CrashPageAsync() => Crash(web.CoreWebView2);

    protected override Task<long> CrashStreamAsync() => Crash(StreamBrowser() ?? throw new InvalidOperationException("no browser is open"));

    protected override Task<string?> StreamBrowserAsync() => Task.FromResult(StreamBrowser() is { } core ? $"{core.BrowserProcessId}/{core.GetHashCode():x}" : null);

    /// <summary>The process this app's own browser runs in, by the id the browser gives.</summary>
    protected override Func<Task<long>>? KillStreamAsync => async () =>
    {
        using var process = Process.GetProcessById((int)(StreamBrowser() ?? throw new InvalidOperationException("no browser is open")).BrowserProcessId);
        var clock = Stopwatch.StartNew();
        process.Kill();
        await process.WaitForExitAsync();
        return clock.ElapsedMilliseconds;
    };

    // The kit's own parked forms: one is a live browser, holding the profile.
    protected override Task<int> SessionBrowsersAsync() => Task.FromResult(SessionForms().Count());

    protected override Task<bool> HeldAsync() => Task.FromResult(File.Exists(_lock));

    protected override bool OpensHeldProfile => true;

    protected override void CloseWindow() => PostMessageW(form.Handle, WmClose, 0, 0);

    protected override Task<bool> PoolBrowserAsync() => Task.FromResult(PoolBrowser() is not null);

    protected override Task<long> CrashPoolAsync() => Crash(PoolBrowser() ?? throw new InvalidOperationException("the pool has no browser"));

    /// <summary>The stream's live browser, from the kit's own parked form.</summary>
    private static CoreWebView2? StreamBrowser() => LastBrowser(SessionForms());

    // A pool keeps all of its browsers in one parked form.
    private static CoreWebView2? PoolBrowser() => LastBrowser(Forms("Render sessions"));

    private static CoreWebView2? LastBrowser(IEnumerable<Form> forms) =>
        forms.SelectMany(form => form.Controls.OfType<WebView2Control>()).Select(web => web.CoreWebView2).LastOrDefault(core => core is not null);

    private static IEnumerable<Form> SessionForms() => Forms("Session browser");

    private static IEnumerable<Form> Forms(string caption) => Application.OpenForms.Cast<Form>().Where(form => form.Text == caption);

    private static Task<long> Crash(CoreWebView2 core)
    {
        // The browser's own report, heard here beside the kit's.
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.BrowserProcessExited) gone.TrySetResult();
        };
        return EndRendererAsync(() => core.CallDevToolsProtocolMethodAsync("Page.crash", "{}"), gone.Task);
    }

    // ---- posted, never sent as input: the window need not be in front --------------------------

    private const int WmClose = 0x0010, WmKeyDown = 0x0100, WmKeyUp = 0x0101, VkF5 = 0x74;

    private void PostF5()
    {
        web.Focus();
        // The keyboard belongs to the innermost of WebView2's own windows, whose class is Chromium's.
        nint target = 0;
        EnumChildWindows(web.Handle, (child, _) =>
        {
            var name = new char[64];
            if (new string(name, 0, GetClassNameW(child, name, name.Length)) == "Chrome_WidgetWin_1") target = child;
            return true;
        }, 0);
        if (target == 0) throw new InvalidOperationException("the web view has no browser window to press F5 in");
        PostMessageW(target, WmKeyDown, VkF5, 0x003F0001);
        PostMessageW(target, WmKeyUp, VkF5, unchecked((nint)0xC03F0001));
    }

    private delegate bool EnumProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint parent, EnumProc each, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, [Out] char[] name, int max);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, int message, nint wParam, nint lParam);
}
