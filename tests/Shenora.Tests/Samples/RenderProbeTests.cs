using Shenora.Core.Ipc;
using Shenora.Core.Sessions;
using Shenora.Sample.Logic;
using Shenora.Tests.TestSupport;

namespace Shenora.Tests.Samples;

/// <summary>
/// A page that stops waiting for a render gives its session back, or its place in the queue. The route used to look at
/// neither: a stopped render kept one of the pool's two browsers until it was done, for nobody.
/// <para>
/// And what a failed render tells the page: whether the ADDRESS is no good or the BROWSER went, whatever it was doing as it
/// went. One crash used to be answered in two ways, <c>UNKNOWN_ERROR</c> or the refusal of an address that was fine.
/// </para>
/// </summary>
public class RenderProbeTests
{
    private sealed class Pool : IDisposable
    {
        private readonly TestUiThread _ui = new();
        public readonly FakeSessionHost Host;
        public readonly RenderSessionPool Sessions;
        public readonly MessageDispatcher Dispatcher = new();
        public readonly TaskCompletionSource<bool> Guard = new();

        public Pool(TimeSpan? opTimeout = null)
        {
            Host = new FakeSessionHost(_ui);
            Sessions = new RenderSessionPool(new RenderSessionPoolOptions
            {
                Host = Host,
                Browser = new SessionBrowserOptions { ProfileDirectory = "unused" },
                Capacity = 1,
                NavigationGuard = (_, ct) => Guard.Task.WaitAsync(ct),
                OpTimeout = opTimeout ?? TimeSpan.FromSeconds(60),
            });
            Dispatcher.MapRenderProbe(Sessions);
        }

        public Task<IpcResponse> Probe(CancellationToken page = default, string url = "https://sample.local/") =>
            Dispatcher.DispatchAsync(IpcRequests.Create("RENDER", "PROBE", payload: new { url }), page);

        /// <summary>The nth browser, once there is one.</summary>
        public async Task<FakeSessionBrowser> Browser(int n)
        {
            for (var i = 0; i < 1000 && Host.Created.Count <= n; i++) await Task.Delay(5);
            return Host.Created[n];
        }

        /// <summary>The engine reports the browser gone, on the UI thread, as it does.</summary>
        public Task Die(FakeSessionBrowser browser) => _ui.InvokeAsync(() =>
        {
            browser.Definition!.OnGone!(new SessionProcessReport("RenderProcessExited", "crashed", 1, Terminal: true));
            return Task.FromResult(true);
        });

        /// <summary>The next render gets an answer, in as many browsers as this says were made by then.</summary>
        public async Task Renders(int browsers)
        {
            Assert.Equal("(rendered)", Code(await Soon(Probe())));
            Assert.Equal(browsers, Host.Created.Count);
        }

        public void Dispose()
        {
            Sessions.Dispose();
            _ui.Dispose();
        }
    }

    [Fact]
    public async Task Stopped_in_the_queue_it_is_answered_as_stopped_and_not_as_busy()
    {
        using var pool = new Pool();
        await using var other = await pool.Sessions.LeaseAsync();
        using var page = new CancellationTokenSource();
        var probe = pool.Probe(page.Token);

        await page.CancelAsync();

        Assert.Equal(IpcErrorCodes.OperationCancelled, (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Error?.Code);
    }

    [Fact]
    public async Task Stopped_while_its_page_loads_it_gives_the_session_back()
    {
        using var pool = new Pool();
        using var page = new CancellationTokenSource();
        var probe = pool.Probe(page.Token);
        for (var i = 0; i < 500 && pool.Host.Created.Count == 0; i++) await Task.Delay(5);

        await page.CancelAsync();

        Assert.Equal(IpcErrorCodes.OperationCancelled, (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Error?.Code);
        await using var next = await pool.Sessions.LeaseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string? Code(IpcResponse answer) => answer.Success ? "(rendered)" : answer.Error?.Code;

    private static Task<T> Soon<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task A_browser_that_goes_as_it_is_made_is_told_as_that_and_the_next_render_works()
    {
        using var pool = new Pool();
        pool.Guard.SetResult(true);
        pool.Host.Refuses = new SessionEndedException("the renderer ended while the browser was being made");

        Assert.Equal("RENDER_DIED", Code(await Soon(pool.Probe())));

        await pool.Renders(browsers: 1);
    }

    [Fact]
    public async Task A_browser_that_goes_as_the_page_loads_is_told_as_that_and_the_next_render_works()
    {
        using var pool = new Pool();
        var probe = pool.Probe();   // the guard has not answered yet, so the navigation is under way
        await pool.Die(await pool.Browser(0));

        Assert.Equal("RENDER_DIED", Code(await Soon(probe)));

        pool.Guard.SetResult(true);
        await pool.Renders(browsers: 2);
    }

    /// <summary>The page has loaded, and the browser goes under the read of its document, or of its title.</summary>
    [Theory]
    [InlineData("document.documentElement.outerHTML")]
    [InlineData("document.title")]
    public async Task A_browser_that_goes_as_the_page_is_read_is_told_as_that_and_the_next_render_works(string read)
    {
        using var pool = new Pool();
        var probe = pool.Probe();
        var browser = await pool.Browser(0);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.Script = script =>
        {
            if (script != read) return Task.FromResult<string?>("\"x\"");
            reading.TrySetResult();
            return new TaskCompletionSource<string?>().Task;
        };
        pool.Guard.SetResult(true);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pool.Die(browser);

        Assert.Equal("RENDER_DIED", Code(await Soon(probe)));

        await pool.Renders(browsers: 2);
    }

    /// <summary>Its script never lets go, so the pool gives up on the browser; the address may be fine.</summary>
    [Fact]
    public async Task A_page_that_stops_answering_is_told_as_that_and_the_next_render_works()
    {
        using var pool = new Pool(opTimeout: TimeSpan.FromMilliseconds(300));
        var probe = pool.Probe();
        (await pool.Browser(0)).Script = _ => new TaskCompletionSource<string?>().Task;
        pool.Guard.SetResult(true);

        Assert.Equal("RENDER_TIMED_OUT", Code(await Soon(probe)));

        await pool.Renders(browsers: 2);
    }

    /// <summary>Nothing is wrong with the browser, which the next render gets.</summary>
    [Theory]
    [InlineData("https://sample.local/")]   // the guard says no
    [InlineData("file:///etc/hosts")]       // not the web
    [InlineData("nonsense")]
    public async Task An_address_that_is_refused_is_told_as_that_and_the_browser_is_kept(string url)
    {
        using var pool = new Pool();
        pool.Guard.SetResult(false);

        Assert.Equal("RENDER_REFUSED", Code(await Soon(pool.Probe(url: url))));

        Assert.Equal("RENDER_REFUSED", Code(await Soon(pool.Probe(url: url))));
        Assert.Single(pool.Host.Created);
    }

    /// <summary>A shell that cannot make one at all is the app's own mistake: no code of the render's hides it from the log.</summary>
    [Fact]
    public async Task A_shell_that_cannot_make_a_browser_is_not_told_as_a_render_that_failed()
    {
        using var pool = new Pool();
        pool.Host.Refuses = new InvalidOperationException("OffscreenSessions is off");

        Assert.Equal(IpcErrorCodes.UnknownError, Code(await Soon(pool.Probe())));
    }

    [Fact]
    public async Task The_app_closing_over_a_queued_render_is_a_stop_and_not_a_busy_pool()
    {
        using var pool = new Pool();
        await using var other = await pool.Sessions.LeaseAsync();
        var probe = pool.Probe();

        pool.Sessions.Dispose();

        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(await Soon(probe)));
    }
}
