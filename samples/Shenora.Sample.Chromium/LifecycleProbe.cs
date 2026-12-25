using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shenora.Chromium;
using Shenora.Core.Shell;
using Shenora.Sample.Logic;

namespace Shenora.Sample.Chromium;

/// <summary>
/// CEF's half of <see cref="LifecycleSteps"/>, through Chromium's own DevTools port: it opens in development only, so
/// the sample runs as development while the probe is on, with its packaged page. What browsers are open is Chromium's own
/// list of its targets, not the kit's account of them.
/// </summary>
internal sealed class LifecycleProbe : LifecycleSteps
{
    private readonly Action _close;
    private readonly DevTools _devTools;
    private readonly string _page;      // the main window's page: its target, and the session attached to it
    private readonly string _session;

    private LifecycleProbe(Action close, DevTools devTools, string page, string session) =>
        (_close, _devTools, _page, _session) = (close, devTools, page, session);

    /// <summary>The port for the shell's options: a free one while the probe is on, else none.</summary>
    public static int Port { get; } = On ? FreePort() : 0;

    /// <summary>Say how far the app's end has come, so a slow one says where its time went.</summary>
    public static void Mark(string reached)
    {
        if (On) Say($"INFO {reached}");
    }

    // Everything of the shell's runs on CEF's UI thread, so a thing that holds it holds every window, the close among them.
    private static async Task WatchUiThreadAsync(IUiDispatcher ui)
    {
        while (true)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!ui.Post(answered.SetResult)) return;
            await answered.Task;
            if (clock.ElapsedMilliseconds > 500) Say($"INFO CEF's UI thread did not answer for {clock.ElapsedMilliseconds} ms");
            await Task.Delay(100);
        }
    }

    /// <summary>Start the probe if the environment asks for it; otherwise nothing.</summary>
    public static void StartIfAsked(ShenoraApplication app)
    {
        if (!On) return;
        var windows = app.Services.GetRequiredService<ChromiumWindows>();
        _ = Task.Run(() => WatchUiThreadAsync(app.Services.GetRequiredService<IUiDispatcher>()));
        // Off CEF's UI thread: nothing here touches the shell, only the port and the window's close.
        _ = Task.Run(async () =>
        {
            try
            {
                var devTools = await DevTools.ConnectAsync(Port);
                string? page = null;
                for (var i = 0; page is null && i < 200; i++)
                {
                    page = (await devTools.PagesAsync()).FirstOrDefault(t => t.Url.EndsWith("/chromium.html", StringComparison.Ordinal))?.Id;
                    if (page is null) await Task.Delay(100);
                }
                if (page is null) throw new InvalidOperationException("the main window's page never opened");
                await new LifecycleProbe(() => windows.Close(ChromiumWindows.MainWindowName), devTools, page, await devTools.AttachAsync(page)).RunAsync();
            }
            catch (Exception ex)
            {
                Say($"FAIL the probe itself: {ex}");
                windows.Close(ChromiumWindows.MainWindowName);
            }
        });
    }

    protected override string ShellName => "chromium";

    protected override async Task<string> EvaluateAsync(string script)
    {
        // A page whose renderer is gone answers nothing until the next one is up.
        try
        {
            var answer = await _devTools.CallAsync("Runtime.evaluate", new { expression = script, returnByValue = true }, _session).WaitAsync(TimeSpan.FromSeconds(2));
            return answer.TryGetProperty("result", out var result) && result.TryGetProperty("value", out var value) ? value.GetRawText() : "null";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { return "null"; }
    }

    protected override Task CallPageAsync(string method, string parametersJson) =>
        _devTools.CallAsync(method, JsonSerializer.Deserialize<JsonElement>(parametersJson), _session).WaitAsync(TimeSpan.FromSeconds(5));

    protected override async Task ReloadPageAsync() => await EvaluateAsync("location.reload()");

    protected override Task<long> CrashPageAsync() => Crash(_session);

    protected override async Task<long> CrashStreamAsync() =>
        await Crash(await _devTools.AttachAsync(await StreamBrowserAsync() ?? throw new InvalidOperationException("no browser is open")));

    protected override async Task<string?> StreamBrowserAsync() => (await SessionPagesAsync()).FirstOrDefault(t => !_pooled.Contains(t.Id))?.Id;

    // Chromium's list says nothing of whose a page is.
    protected override async Task PooledAsync(string? stream) =>
        _pooled = (await SessionPagesAsync()).Select(t => t.Id).Where(id => id != stream).ToHashSet();

    private HashSet<string> _pooled = [];

    protected override async Task<int> SessionBrowsersAsync() => (await SessionPagesAsync()).Count;

    protected override async Task<bool> HeldAsync() => await StreamBrowserAsync() is not null;

    // The kit waits for a profile to settle before it opens it again (ChromiumSessionHost.ProfileSettle).
    protected override bool OpensHeldProfile => false;

    protected override void CloseWindow() => _close();

    private async Task<List<Target>> SessionPagesAsync() => (await _devTools.PagesAsync()).Where(t => t.Id != _page).ToList();

    private Task<long> Crash(string session)
    {
        var gone = _devTools.GoneAsync(session);
        return EndRendererAsync(() => _devTools.CallAsync("Page.crash", new { }, session), gone);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record Target(string Id, string Url);

    /// <summary>Chromium's DevTools over its port: one socket to the browser, and a session on it for each page.</summary>
    private sealed class DevTools(ClientWebSocket socket)
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _waiting = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _gone = new();
        private readonly SemaphoreSlim _sending = new(1, 1);
        private int _id;

        public static async Task<DevTools> ConnectAsync(int port)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            for (var i = 0; ; i++)
            {
                try
                {
                    using var about = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/version"));
                    var socket = new ClientWebSocket();
                    await socket.ConnectAsync(new Uri(about.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!), CancellationToken.None);
                    var devTools = new DevTools(socket);
                    _ = devTools.ReadAsync();
                    return devTools;
                }
                catch (Exception ex) when (i < 100 && ex is HttpRequestException or TaskCanceledException or WebSocketException) { await Task.Delay(100); }
            }
        }

        public async Task<JsonElement> CallAsync(string method, object parameters, string? session = null)
        {
            var id = Interlocked.Increment(ref _id);
            var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting[id] = answer;
            var message = new Dictionary<string, object> { ["id"] = id, ["method"] = method, ["params"] = parameters };
            if (session is not null) message["sessionId"] = session;
            await _sending.WaitAsync();
            try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None); }
            finally { _sending.Release(); }
            return await answer.Task;
        }

        public async Task<string> AttachAsync(string target) =>
            (await CallAsync("Target.attachToTarget", new { targetId = target, flatten = true })).GetProperty("sessionId").GetString()!;

        /// <summary>Completes as Chromium says that the session's renderer crashed, or that its page is gone: the app closes a
        /// browser whose renderer died at once, and then only its end is told.</summary>
        public Task GoneAsync(string session) => _gone.GetOrAdd(session, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        private void Heard(JsonElement message)
        {
            var session = message.GetProperty("method").GetString() switch
            {
                "Inspector.targetCrashed" => message.GetProperty("sessionId").GetString(),
                "Target.detachedFromTarget" => message.GetProperty("params").GetProperty("sessionId").GetString(),
                _ => null,
            };
            if (session is not null && _gone.TryRemove(session, out var gone)) gone.TrySetResult();
        }

        public async Task<List<Target>> PagesAsync() =>
            (await CallAsync("Target.getTargets", new { })).GetProperty("targetInfos").EnumerateArray()
                .Where(t => t.GetProperty("type").GetString() == "page")
                .Select(t => new Target(t.GetProperty("targetId").GetString()!, t.GetProperty("url").GetString()!)).ToList();

        private async Task ReadAsync()
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            try
            {
                while (true)
                {
                    var part = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (part.MessageType == WebSocketMessageType.Close) break;
                    message.Write(buffer, 0, part.Count);
                    if (!part.EndOfMessage) continue;
                    using var json = JsonDocument.Parse(Encoding.UTF8.GetString(message.ToArray()));
                    message.SetLength(0);
                    if (!json.RootElement.TryGetProperty("id", out var id))
                    {
                        Heard(json.RootElement);
                        continue;
                    }
                    if (!_waiting.TryRemove(id.GetInt32(), out var answer)) continue;
                    if (json.RootElement.TryGetProperty("error", out var error)) answer.TrySetException(new InvalidOperationException(error.GetRawText()));
                    else answer.TrySetResult(json.RootElement.GetProperty("result").Clone());
                }
            }
            catch (WebSocketException) { /* the app is closing */ }
            foreach (var answer in _waiting.Values) answer.TrySetException(new InvalidOperationException("the DevTools port has closed"));
            foreach (var gone in _gone.Values) gone.TrySetException(new InvalidOperationException("the DevTools port has closed"));
        }
    }
}
