using Shenora.Core.Sessions;
using Shenora.Tests.TestSupport;

namespace Shenora.Tests.Sessions;

/// <summary>
/// A pooled browser whose renderer dies: whoever holds it hears at once, and nobody is handed it again. A dead renderer
/// answers nothing, so an operation waiting for it waited out the pool's own limits (measured in the Chromium sample: a
/// render still had no answer after 40 s).
/// </summary>
public class RenderSessionRendererDeathTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private static RenderSessionPool Pool(FakeSessionHost host) => new(new RenderSessionPoolOptions
    {
        Host = host,
        Browser = new SessionBrowserOptions { ProfileDirectory = Path.Combine(Path.GetTempPath(), "shenora-tests", "pool-deaths") },
    });

    private static void Die(FakeSessionBrowser browser) =>
        browser.Definition!.OnGone!(new SessionProcessReport("RenderProcessExited", "Crashed", 1, Terminal: true));

    [Fact]
    public async Task An_operation_under_way_fails_at_once_and_so_does_the_next()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        using var pool = Pool(host);
        await using var lease = await pool.LeaseAsync();
        var browser = Assert.Single(host.Created);
        browser.CompletesNavigations = false;
        var navigating = lease.NavigateAsync("https://example.com/");

        Die(browser);

        await Assert.ThrowsAsync<SessionEndedException>(() => navigating.WaitAsync(Soon));
        await Assert.ThrowsAsync<SessionEndedException>(() => lease.ExecuteScriptAsync("1").WaitAsync(Soon));
    }

    /// <summary>What a browser that is gone still says is no answer: WebView2 said <c>null</c> for a script asked in the
    /// moment its engine was killed (measured), and may as well throw an exception of its own.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_from_a_dead_browser_is_not_one(bool answers)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        using var pool = Pool(host);
        await using var lease = await pool.LeaseAsync();
        var browser = Assert.Single(host.Created);
        browser.Script = _ =>
        {
            Die(browser);
            return answers ? Task.FromResult<string?>("null") : throw new InvalidDataException("the engine's own");
        };

        // From the UI thread, where the call is over before anyone waits for it: both ends are there to choose from.
        await Assert.ThrowsAsync<SessionEndedException>(() => ui.InvokeAsync(() => lease.ExecuteScriptAsync("1")).WaitAsync(Soon));
    }

    [Fact]
    public async Task The_next_lease_gets_another_browser()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        using var pool = Pool(host);
        await using (await pool.LeaseAsync()) Die(host.Created[0]);

        await using var next = await pool.LeaseAsync();
        await next.NavigateAsync("https://example.com/").WaitAsync(Soon);

        Assert.Equal(2, host.Created.Count);
        Assert.True(host.Created[0].IsClosed);
    }

    [Fact]
    public async Task One_that_died_while_nobody_had_it_is_not_leased()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        using var pool = Pool(host);
        await using (await pool.LeaseAsync()) { }
        await ui.InvokeAsync(() => Task.FromResult(true));   // the return's reset has run
        Die(host.Created[0]);

        await using var next = await pool.LeaseAsync();
        await next.NavigateAsync("https://example.com/").WaitAsync(Soon);
        await ui.InvokeAsync(() => Task.FromResult(true));

        Assert.Equal(2, host.Created.Count);
        Assert.True(host.Created[0].IsClosed);
    }

    /// <summary>The reset asks the renderer for a blank page, and a return keeps its place until that is over. A renderer that
    /// died never answers, so the next lease waited out the whole <see cref="RenderSessionPoolOptions.ResetTimeout"/> (measured
    /// on both engines: 5 s, where a new browser takes under one).</summary>
    [Fact]
    public async Task One_that_dies_as_it_is_reset_frees_its_place_at_once()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        using var pool = new RenderSessionPool(new RenderSessionPoolOptions
        {
            Host = host,
            Browser = new SessionBrowserOptions { ProfileDirectory = "unused" },
            Capacity = 1,
            ResetTimeout = TimeSpan.FromMinutes(5),
        });
        var lease = await pool.LeaseAsync();
        host.Created[0].CompletesNavigations = false;
        await lease.DisposeAsync();
        await ui.InvokeAsync(() => Task.FromResult(true));   // the reset is under way

        Die(host.Created[0]);

        await using var next = await pool.LeaseAsync().WaitAsync(Soon);
        await next.NavigateAsync("https://example.com/").WaitAsync(Soon);
        Assert.Equal(["about:blank"], host.Created[0].Navigations);
        Assert.Equal(2, host.Created.Count);
        Assert.True(host.Created[0].IsClosed);
    }
}
