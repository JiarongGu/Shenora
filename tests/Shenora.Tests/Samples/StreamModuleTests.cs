using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Sessions;
using Shenora.Core.Shell;
using Shenora.Sample.Logic;
using Shenora.Tests.TestSupport;

namespace Shenora.Tests.Samples;

/// <summary>
/// The sample's stream from the page's messages to its last event, while its browser is slow to start: stopped, reloaded
/// away, asked for twice, or dead before it was handed over. Everything between the page and the engine is the kit's own
/// (host bridge, dispatcher, tracker, bus, pump, <see cref="StreamingSession"/>); only the browser is a fake, whose
/// start and navigation the test finishes when it chooses.
/// </summary>
public class StreamModuleTests
{
    private const string Url = "https://sample.local/";

    /// <summary>A shell whose browsers take as long to make as the test says.</summary>
    private sealed class SlowHost(TestUiThread ui) : ISessionHost
    {
        public sealed class Start(SessionBrowserDefinition definition)
        {
            public readonly TaskCompletionSource<ISessionBrowser> Made = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly FakeSessionBrowser Browser = new() { Definition = definition };
        }

        public List<Start> Starts { get; } = [];
        public IUiDispatcher Ui => ui;
        public ISessionBrowserContext CreateContext() => throw new NotSupportedException();
        public Task<ISessionWindow> OpenWindowAsync(SessionWindowDefinition definition, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        // It does not watch the token: an engine already making a browser finishes making it.
        public Task<ISessionBrowser> CreateAsync(SessionBrowserDefinition definition, CancellationToken cancellationToken)
        {
            var start = new Start(definition);
            lock (Starts) Starts.Add(start);
            return start.Made.Task;
        }
    }

    /// <summary>A page and its window: messages are handled on the UI thread, as each shell's bridge does.</summary>
    private sealed class Desk : IDisposable
    {
        private readonly TestUiThread _ui = new();
        private readonly ServiceProvider _services;
        private readonly NotificationPump _pump;
        private readonly IpcHostBridge _bridge;
        private readonly SlowHost _host;
        private readonly List<JsonElement> _events = [];

        public readonly StreamModule Streams;

        /// <summary>What the navigation guard says, and when: a navigation is under way until it does.</summary>
        public Func<Uri, Task<bool>> Guard = _ => Task.FromResult(true);

        public Desk()
        {
            _host = new SlowHost(_ui);
            var services = new ServiceCollection();
            services.AddSingleton<IEventBus, EventBus>();
            services.AddShenoraRequests(new IpcRequestTrackerOptions { GracePeriod = TimeSpan.Zero });
            services.UseMessageDispatcher((_, _) => { });
            _services = services.BuildServiceProvider();
            var events = _services.GetRequiredService<IEventBus>();
            Streams = new StreamModule(_host, new SessionBrowserOptions { ProfileDirectory = "unused" }, (uri, _) => Guard(uri), events);
            var dispatcher = _services.GetRequiredService<IMessageDispatcher>();
            dispatcher.MapModule(Streams);
            _pump = new NotificationPump(new NotificationPumpOptions { EventBus = events });
            _pump.Open();
            _bridge = new IpcHostBridge(new IpcHostBridgeOptions { Dispatcher = dispatcher, Pump = _pump });
        }

        /// <summary>One message from the page, and its answer. The request's id is <paramref name="stream"/>'s START when it is one.</summary>
        public Task<JsonElement> Send(string type, string? stream, object? payload = null, string? id = null, string module = StreamModule.Module)
        {
            var json = IpcJson.Serialize(new { id = id ?? Guid.NewGuid().ToString(), module, type, scope = stream, payload });
            return Bounded(_ui.InvokeAsync(async () => JsonDocument.Parse((await _bridge.HandleIncomingAsync(json))!).RootElement));
        }

        public Task<JsonElement> Start(string stream) => Send("START", stream, new { url = Url }, id: $"start-{stream}");

        /// <summary>What <c>invoke({ signal })</c> posts when its signal fires.</summary>
        public Task<JsonElement> CancelStart(string stream) =>
            Send("CANCEL", null, new { requestId = $"start-{stream}" }, module: "SHENORA.REQUESTS");

        public Task<JsonElement> Click(string stream) =>
            Send("INPUT", stream, new { input = """{"type":"mouse","event":"pressed","fx":0.5,"fy":0.5}""" });

        /// <summary>The nth browser this shell was asked for, once it has been.</summary>
        public async Task<SlowHost.Start> Browser(int n)
        {
            await Until(() => { lock (_host.Starts) return _host.Starts.Count > n; }, $"browser {n} was never asked for");
            lock (_host.Starts) return _host.Starts[n];
        }

        public int BrowsersAskedFor { get { lock (_host.Starts) return _host.Starts.Count; } }

        public async Task<FakeSessionBrowser> Finish(int n)
        {
            var start = await Browser(n);
            start.Made.TrySetResult(start.Browser);
            return start.Browser;
        }

        /// <summary>The engine reports the renderer gone, on the UI thread, as it does.</summary>
        public Task KillRenderer(FakeSessionBrowser browser) => OnUi(() =>
            browser.Definition!.OnGone!(new SessionProcessReport("RenderProcessExited", "crashed", 1, Terminal: true)));

        public Task Paint(FakeSessionBrowser browser) => OnUi(() => browser.RaiseDevToolsEvent("Page.screencastFrame",
            """{"sessionId":1,"data":"AAEC","metadata":{"deviceWidth":800,"deviceHeight":600}}"""));

        public Task OnUi(Action work) => Bounded(_ui.InvokeAsync(() => { work(); return Task.FromResult(true); }));

        /// <summary>The page goes away for good: the window closes.</summary>
        public void CloseWindow() => _bridge.Dispose();

        /// <summary>Everything the page has been told so far, oldest first.</summary>
        public List<JsonElement> Events()
        {
            _pump.Flush(json =>
            {
                _events.AddRange(JsonDocument.Parse(json).RootElement.GetProperty("payload").EnumerateArray()
                    .Where(e => e.GetProperty("module").GetString() == StreamModule.Module));
                return true;
            });
            return _events;
        }

        /// <summary>The reasons one stream was said to have ended, by the stream the event names.</summary>
        public List<string?> Ends(string? stream) => Events()
            .Where(e => e.GetProperty("type").GetString() == "ENDED" && Scope(e) == stream)
            .Select(e => e.GetProperty("payload").GetProperty("reason").GetString()).ToList();

        /// <summary>Let everything already posted run: nothing here is waited for by the clock.</summary>
        public async Task Settle()
        {
            for (var i = 0; i < 20; i++) { await OnUi(() => { }); await Task.Delay(2); }
        }

        public void Dispose()
        {
            _bridge.Dispose();
            _pump.Dispose();
            _services.Dispose();
            _ui.Dispose();
        }
    }

    private static string? Scope(JsonElement e) => e.TryGetProperty("scope", out var scope) ? scope.GetString() : null;

    private static Task<T> Bounded<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    private static async Task Until(Func<bool> condition, string otherwise)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(10); !condition(); await Task.Delay(2))
            if (DateTime.UtcNow > deadline) throw new TimeoutException(otherwise);
    }

    private static bool Ok(JsonElement answer) => answer.GetProperty("success").GetBoolean();

    private static string? Code(JsonElement answer) =>
        Ok(answer) ? "(success)" : answer.GetProperty("error").GetProperty("code").GetString();

    /// <summary>Start a stream and see it running.</summary>
    private static async Task<FakeSessionBrowser> Run(Desk desk, string stream, int browser)
    {
        var start = desk.Start(stream);
        var made = await desk.Finish(browser);
        Assert.Equal("(success)", Code(await start));
        return made;
    }

    [Fact]
    public async Task Stopped_while_its_browser_starts_it_is_answered_at_once_and_the_browser_is_closed_when_it_comes()
    {
        using var desk = new Desk();
        var start = desk.Start("a");
        await desk.Browser(0);

        Assert.True(Ok(await desk.Send("STOP", "a")));

        // The browser is still being made, and may never be: the page is not kept waiting for it.
        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(await start));
        var late = await desk.Finish(0);
        await Until(() => late.IsClosed, "the browser nobody wants was left open, holding the profile");
        Assert.Empty(desk.Ends("a"));   // its START said so; a stream that never was has no end
    }

    /// <summary>The stop reaches the START while its page loads. Its teardown comes after the next stream is up.</summary>
    [Fact]
    public async Task Stopped_while_its_page_loads_it_does_not_take_the_next_stream_down()
    {
        using var desk = new Desk();
        var loading = new TaskCompletionSource<bool>();
        desk.Guard = _ => loading.Task;
        var first = desk.Start("a");
        var stale = await desk.Finish(0);
        await desk.Settle();

        await desk.CancelStart("a");
        await desk.Send("STOP", "a");
        desk.Guard = _ => Task.FromResult(true);
        var running = await Run(desk, "b", browser: 1);

        loading.TrySetResult(true);
        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(await first));
        await Until(() => stale.IsClosed, "the stopped START left its browser open");
        await desk.Settle();

        Assert.False(running.IsClosed, "the stopped START closed the stream that replaced it");
        Assert.Equal("(success)", Code(await desk.Click("b")));
        Assert.Empty(desk.Ends("b"));
    }

    [Fact]
    public async Task Reloaded_while_its_browser_starts_the_old_pages_start_does_not_take_the_new_pages_stream_down()
    {
        using var desk = new Desk();
        var old = desk.Start("a");
        await desk.Browser(0);

        await desk.OnUi(desk.Streams.PageGone);
        var running = await Run(desk, "b", browser: 1);

        var late = await desk.Finish(0);
        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(await old));
        await Until(() => late.IsClosed, "the old page's browser was left open");
        await desk.Settle();

        Assert.False(running.IsClosed, "the old page's START closed the new page's stream");
        Assert.Equal("(success)", Code(await desk.Click("b")));
        Assert.Empty(desk.Ends("b"));
    }

    [Fact]
    public async Task Reloaded_while_it_runs_the_stream_ends_and_the_new_page_can_start_one()
    {
        using var desk = new Desk();
        var orphan = await Run(desk, "a", browser: 0);

        await desk.OnUi(desk.Streams.PageGone);

        await Until(() => orphan.IsClosed, "the old page's stream went on");
        await Run(desk, "b", browser: 1);
    }

    /// <summary>A renderer that dies before the START answers reaches a handle that is not set yet.</summary>
    [Fact]
    public async Task A_renderer_that_dies_while_the_page_loads_fails_the_start_and_leaves_room_for_another()
    {
        using var desk = new Desk();
        var loading = new TaskCompletionSource<bool>();
        desk.Guard = _ => loading.Task;
        var start = desk.Start("a");
        var dead = await desk.Finish(0);
        await desk.Settle();

        await desk.KillRenderer(dead);
        loading.TrySetResult(true);

        Assert.Equal("STREAM_DIED", Code(await start));
        await Until(() => dead.IsClosed, "the dead session's browser was left open");
        Assert.Empty(desk.Ends("a"));
        desk.Guard = _ => Task.FromResult(true);
        await Run(desk, "b", browser: 1);
    }

    [Fact]
    public async Task A_renderer_that_dies_under_a_running_stream_ends_it_once_and_leaves_room_for_another()
    {
        using var desk = new Desk();
        var dead = await Run(desk, "a", browser: 0);

        await desk.KillRenderer(dead);

        await Until(() => dead.IsClosed, "the dead session's browser was left open");
        Assert.Equal("STREAM_NOT_RUNNING", Code(await desk.Click("a")));
        await desk.Settle();
        Assert.Equal(["RendererFailed"], desk.Ends("a"));
        await Run(desk, "b", browser: 1);
    }

    /// <summary>One at a time holds from the moment a START is taken, not from the moment its browser is up.</summary>
    [Fact]
    public async Task A_second_start_while_one_is_under_way_is_refused_and_the_first_goes_on()
    {
        using var desk = new Desk();
        var first = desk.Start("a");
        await desk.Browser(0);

        Assert.Equal("STREAM_ALREADY_RUNNING", Code(await desk.Start("b")));

        await desk.Finish(0);
        Assert.Equal("(success)", Code(await first));
        Assert.Equal(1, desk.BrowsersAskedFor);
    }

    [Fact]
    public async Task What_names_an_earlier_stream_does_not_touch_the_one_running_now()
    {
        using var desk = new Desk();
        await Run(desk, "a", browser: 0);
        await desk.Send("STOP", "a");
        var running = await Run(desk, "b", browser: 1);

        Assert.True(Ok(await desk.Send("STOP", "a")));   // again, or late
        Assert.Equal("STREAM_NOT_RUNNING", Code(await desk.Click("a")));

        Assert.False(running.IsClosed, "a late STOP for the stream before it stopped this one");
        Assert.Equal("(success)", Code(await desk.Click("b")));
    }

    /// <summary>What lets a page tell the end of the stream before from the end of the one it has.</summary>
    [Fact]
    public async Task Frames_and_the_end_name_their_stream()
    {
        using var desk = new Desk();
        var browser = await Run(desk, "a", browser: 0);

        await desk.Paint(browser);
        await Until(() => desk.Events().Exists(e => e.GetProperty("type").GetString() == "FRAME"), "no frame arrived");
        await desk.Send("STOP", "a");
        await desk.Settle();

        Assert.All(desk.Events(), e => Assert.Equal("a", Scope(e)));
        Assert.Equal(["Disposed"], desk.Ends("a"));
    }

    [Fact]
    public async Task A_window_that_closes_while_the_browser_starts_leaves_no_browser_behind()
    {
        using var desk = new Desk();
        var start = desk.Start("a");
        await desk.Browser(0);

        desk.CloseWindow();

        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(await start));
        var late = await desk.Finish(0);
        await Until(() => late.IsClosed, "the browser outlived the window");
    }

    [Fact]
    public async Task A_refused_address_closes_the_browser_and_leaves_room_for_another()
    {
        using var desk = new Desk();
        desk.Guard = _ => Task.FromResult(false);
        var start = desk.Start("a");
        var refused = await desk.Finish(0);

        Assert.Equal("STREAM_REFUSED", Code(await start));
        await Until(() => refused.IsClosed, "the refused session's browser was left open");
        Assert.Empty(desk.Ends("a"));
        desk.Guard = _ => Task.FromResult(true);
        await Run(desk, "b", browser: 1);
    }
}
