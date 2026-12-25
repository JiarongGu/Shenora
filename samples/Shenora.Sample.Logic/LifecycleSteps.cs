using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Shenora.Sample.Logic;

/// <summary>
/// The stream pane and the stop panel on a REAL browser engine, from the click to what the page then says: one list of
/// steps for both desktop samples, whose pages show the same two components. The tests cover the same steps with a fake
/// browser; what only this can answer is the engine's half: a profile opened again while the browser before it still
/// closes, a reload that really replaces the document, a window closed over a browser that starts.
/// <para>
/// <c>SHENORA_SAMPLE_LIFECYCLE_PROBE=stops</c> stops and starts streams at different points of a browser's start and of the
/// last one's end; <c>=documents</c> reloads the page and kills browsers under it, and stops slow requests; both close the
/// window while a stream starts. <c>=again</c> only starts a stream, on profiles an earlier run left, and closes the window
/// over it and over a slow request. It prints <c>LIFECYCLE:</c> lines, and is driven by <c>dev.mjs desktop-lifecycle</c>, which gives it a data
/// folder of its own and looks for processes left behind.
/// </para>
/// <para>
/// A shell adds what only it can do (its <c>LifecycleProbe</c>): run a script in its page, click there, reload, and say which
/// browsers are open. A click is the DevTools protocol's (trusted, and through the page's own hit test, so a covered or
/// disabled button is not pressed): nothing here takes the foreground, the mouse or the keyboard.
/// </para>
/// </summary>
public abstract class LifecycleSteps
{
    /// <summary>What was asked for: <c>stops</c>, <c>documents</c>, <c>again</c>, or null for none.</summary>
    public static string? Mode { get; } = Environment.GetEnvironmentVariable("SHENORA_SAMPLE_LIFECYCLE_PROBE") is "stops" or "documents" or "again"
        ? Environment.GetEnvironmentVariable("SHENORA_SAMPLE_LIFECYCLE_PROBE") : null;

    /// <summary>The probe was asked for.</summary>
    public static bool On => Mode is not null;

    // A browser's cold start on a busy machine; what is measured is printed, so a slow pass is visible.
    private static readonly TimeSpan BrowserWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PageWait = TimeSpan.FromSeconds(8);

    private int _documents;

    // ---- what a shell adds ---------------------------------------------------------------------

    /// <summary>The name the shell gives the page in its handshake, which says the bridge of THIS document is up.</summary>
    protected abstract string ShellName { get; }

    /// <summary>Run it in the page and answer its value as JSON; <c>null</c> as text when the page cannot answer now.</summary>
    protected abstract Task<string> EvaluateAsync(string script);

    /// <summary>A DevTools call to the page.</summary>
    protected abstract Task CallPageAsync(string method, string parametersJson);

    /// <summary>Reload the page as a person or the page itself does.</summary>
    protected abstract Task ReloadPageAsync();

    /// <summary>End the page's own renderer, as <see cref="EndRendererAsync"/> does.</summary>
    protected abstract Task<long> CrashPageAsync();

    /// <summary>Which browser the stream runs in, or null while there is none. A new one has another name.</summary>
    protected abstract Task<string?> StreamBrowserAsync();

    /// <summary>End the renderer of the stream's browser, as <see cref="EndRendererAsync"/> does.</summary>
    protected abstract Task<long> CrashStreamAsync();

    /// <summary>Kill the process the stream's browser lives in, and answer once it is gone, with the ms that took; null where
    /// that process is the app.</summary>
    protected virtual Func<Task<long>>? KillStreamAsync => null;

    /// <summary>The pool has a browser, asked while no stream has one: then the one session browser there is, is the pool's.</summary>
    protected virtual async Task<bool> PoolBrowserAsync() => await StreamBrowserAsync() is not null;

    /// <summary>End the renderer of the pool's browser, asked while no stream has one.</summary>
    protected virtual Task<long> CrashPoolAsync() => CrashStreamAsync();

    /// <summary>The pool has a browser now, and keeps it: from here on it is not taken for the stream's.</summary>
    /// <param name="stream">The stream's own, which runs beside it.</param>
    protected virtual Task PooledAsync(string? stream) => Task.CompletedTask;

    /// <summary>How many session browsers are open.</summary>
    protected abstract Task<int> SessionBrowsersAsync();

    /// <summary>The stream's profile is still in use by a browser.</summary>
    protected abstract Task<bool> HeldAsync();

    /// <summary>The shell opens a profile while the browser before still closes, so a run in which none did says nothing.
    /// False where the shell waits for that browser first.</summary>
    protected abstract bool OpensHeldProfile { get; }

    /// <summary>Close the main window as a person closes it.</summary>
    protected abstract void CloseWindow();

    /// <summary>
    /// End a renderer with <c>Page.crash</c>, and answer once the ENGINE says it is gone, with the ms that took. What the app does
    /// about it is timed from there. Timed from the asking, a slow engine read as an app that never heard of the crash, which failed
    /// two runs on a busy machine; asking alone says nothing, for two reasons (both measured):
    /// <list type="bullet">
    /// <item>a browser is listed before its renderer runs, and that renderer dies only once it has started: within 2 s on an idle
    /// machine, after 6 s as three apps started at once;</item>
    /// <item>a page with a navigation under way refuses, and nothing dies: it is asked again.</item>
    /// </list>
    /// </summary>
    /// <param name="ask">The call. It faults when the engine refuses, and is never answered when the renderer dies of it.</param>
    /// <param name="gone">Completes as the engine says the renderer is gone. Listening since before the first asking.</param>
    /// <param name="limit">For the engine; null is a browser's cold start, which this may have to wait out.</param>
    public static async Task<long> EndRendererAsync(Func<Task> ask, Task gone, TimeSpan? limit = null)
    {
        var clock = Stopwatch.StartNew();
        var over = Task.Delay(limit ?? BrowserWait);
        var refusal = "";
        while (!gone.IsCompleted && !over.IsCompleted)
        {
            var asked = ask();
            await Task.WhenAny(asked, gone, over);
            _ = asked.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (asked.IsFaulted) refusal = $"; it refused: {asked.Exception!.GetBaseException().Message}";
            // Refused, so again, a little later; else the news is all there is to wait for.
            await Task.WhenAny(gone, over, asked.IsFaulted ? Task.Delay(10) : gone);
        }
        if (!gone.IsCompleted) throw new TimeoutException($"the engine has not ended the renderer {(limit ?? BrowserWait).TotalSeconds:0} s after it was asked to{refusal}");
        await gone;
        return clock.ElapsedMilliseconds;
    }

    // ---- the run -------------------------------------------------------------------------------

    /// <summary>Every step of <see cref="Mode"/>, and then the window's close.</summary>
    public async Task RunAsync()
    {
        try
        {
            await UntilAsync(async () => await ReadAsync() is { Ready: true, CanStart: true }, BrowserWait, () => "the page is not ready");
            if (Mode == "stops") await StopsAsync();
            else if (Mode == "documents") await DocumentsAsync();
            else
            {
                await Step("the profiles the last run left open again", () => StartStreamingAsync());
                await Step("a slow request is under way as the window closes", async () =>
                {
                    await ClickAsync("btn-work-start");
                    return await PanelAsync("working: 1 of 10");
                });
            }
        }
        catch (Exception ex)
        {
            Say($"FAIL the probe itself: {ex}");
        }

        // The window goes as a person closes it, over a browser that starts or one that streams.
        if (Mode != "again")
        {
            await Step("a stream starts as the window closes", async () =>
            {
                if ((await ReadAsync()).CanStop) await StopAsync();
                await LetGoAsync();
                await ClickAsync("stream-start");
                return await StillStartingAsync(100);
            });
        }
        Say("CLOSE");
        CloseWindow();
    }

    private async Task StopsAsync()
    {
        await Step("stopped while its browser first starts, then started at once", async () =>
        {
            await ClickAsync("stream-start");
            await StillStartingAsync(150);
            await StopAsync();
            return await StartStreamingAsync();
        });
        // Told by what the start has reached and not by a time: a start takes 0.2 s here or 2, as the machine and the last browser have it.
        string? last = null;
        foreach (var (when, reached) in new (string, Func<Task<bool>>)[]
        {
            ("at once", () => Task.FromResult(true)),
            ("as its browser comes up", async () => await StreamBrowserAsync() is { } browser && browser != last),
            ("as it is answered", async () => !(await ReadAsync()).Line.StartsWith("starting ", StringComparison.Ordinal)),
        })
        {
            await Step($"a start right after a running stream's stop is stopped {when}, then started at once", async () =>
            {
                await StreamingAsync();
                last = await StreamBrowserAsync();
                await StopAsync();
                await ClickAsync("stream-start");
                await UntilAsync(reached, BrowserWait, () => "the start did not get there", poll: 1);
                var line = (await ReadAsync()).Line;
                await StopAsync();
                return $"{await StartStreamingAsync()}; stopped at '{line}'";
            });
        }

        // The browser before goes on closing for a while after its session ended, and holds the profile until it has.
        // Short gaps, so that most of these find it closing.
        var reopened = 0;
        await Step("stopped, and its browser lets the profile go", async () =>
        {
            await StreamingAsync();
            if (!await HeldAsync()) throw new InvalidOperationException("no browser held it while it streamed, so nothing here can tell when one lets go");
            await StopAsync();
            return $"{await LetGoAsync()} ms after the stop";
        });
        foreach (var gap in new[] { 0, 50, 100, 200, 300 })
        {
            await Step($"started again {gap} ms after a stop", async () =>
            {
                await StreamingAsync();
                var before = await StreamBrowserAsync();
                await StopAsync();
                await Task.Delay(gap);
                var held = await HeldAsync();
                var started = await StartStreamingAsync();
                var now = await StreamBrowserAsync();
                if (held && now != before) reopened++;
                return $"{started}, the profile {(held ? "still held" : "let go")} by browser {before} at the click, now {now}";
            });
        }
        // What makes those mean anything: a start whose profile was free answers nothing about one that was not.
        if (OpensHeldProfile)
        {
            await Step("a new browser opened the profile while the one before it still closed", () => reopened > 0
                ? Task.FromResult($"{reopened} times")
                : throw new InvalidOperationException("never: every start above found the profile free, or the old browser still good"));
        }

        await Step("stopped, and no browser stays open", async () =>
        {
            await StreamingAsync();
            await StopAsync();
            var open = 0;
            var took = await UntilAsync(async () => (open = await SessionBrowsersAsync()) == 0, PageWait, () => $"{open} session browsers are open");
            return $"none after {took} ms";
        });
    }

    private async Task DocumentsAsync()
    {
        await Step("reloaded while it streams, then started again", async () =>
        {
            await StreamingAsync();
            var before = await StreamBrowserAsync();
            await ReloadAsync();
            // Nobody presses stop here, so the host alone can end the old page's stream.
            await UntilAsync(async () => await StreamBrowserAsync() != before, PageWait, () => "the old page's stream still runs");
            return await StartStreamingAsync();
        });
        await Step("reloaded while it starts, then started again", async () =>
        {
            await StreamingAsync();
            await StopAsync();
            // From a browser that has to be made, or the start is over before the new document loads.
            await LetGoAsync();
            await ClickAsync("stream-start");
            await StillStartingAsync(50);
            await ReloadAsync();
            return await StartStreamingAsync();
        });
        foreach (var (what, how) in new (string, Func<Task<long>>?)[] { ("its renderer dies", CrashStreamAsync), ("its browser process is killed", KillStreamAsync) })
        {
            if (how is null) continue;
            await Step($"{what}, then started again", async () =>
            {
                await StreamingAsync();
                var died = await how();
                var (line, after) = await OverAsync();
                if (!line.StartsWith("ended: ", StringComparison.Ordinal)) throw new InvalidOperationException(line);
                return $"{line}, {after} ms after it was gone ({died} ms to go); {await StartStreamingAsync()}";
            });
            await Step($"{what} while it starts, then started again", async () =>
            {
                for (var attempt = 1; ; attempt++)
                {
                    await StreamingAsync();
                    await StopAsync();
                    await LetGoAsync();
                    await ClickAsync("stream-start");
                    // As soon as there is one: what is left of the start (its setup and its navigation) then has nobody to answer it.
                    await UntilAsync(async () => await StreamBrowserAsync() is not null, PageWait, () => "no browser was made", poll: 1);
                    var died = await how();
                    var (line, after) = await OverAsync();
                    // The start was answered before the renderer was gone, so this one was the step before.
                    if (line.StartsWith("ended: ", StringComparison.Ordinal) && attempt < 5) continue;
                    if (!line.Contains("STREAM_DIED", StringComparison.Ordinal)) throw new InvalidOperationException($"{line} (attempt {attempt})");
                    return $"{line}, {after} ms after it was gone ({died} ms to go, attempt {attempt}); {await StartStreamingAsync()}";
                }
            });
        }
        await Step("the page's own renderer dies while it streams, then started again", async () =>
        {
            await StreamingAsync();
            await ReplaceDocumentAsync("the page did not come back", CrashPageAsync);
            return await StartStreamingAsync();
        });

        await Step("the pool's browser dies as it renders, then rendered again", async () =>
        {
            if ((await ReadAsync()).CanStop) await StopAsync();
            await LetGoAsync();
            // Answered soon after it is gone, either way: RENDER_DIED, wherever in the render the crash came, or rendered when it came last, and then the pool holds a dead one.
            var dying = RenderAsync(BrowserWait);
            await UntilAsync(async () => dying.IsCompleted || await PoolBrowserAsync(), PageWait, () => "no browser was made", poll: 1);
            if (dying.IsCompleted) throw new InvalidOperationException($"over before there was a browser to end: {await dying}");
            var died = await CrashPoolAsync();
            var gone = Stopwatch.StartNew();
            if (await Task.WhenAny(dying, Task.Delay(PageWait)) != dying) throw new TimeoutException($"nothing {PageWait.TotalSeconds:0} s after it was gone; last: {(await ReadAsync()).Rendered}");
            var first = $"{await dying}, {gone.ElapsedMilliseconds} ms after it was gone ({died} ms to go)";
            if (!first.StartsWith("offscreen ", StringComparison.Ordinal) && !first.Contains("RENDER_DIED", StringComparison.Ordinal)) throw new InvalidOperationException(first);
            var again = await RenderAsync(PageWait);
            if (!again.StartsWith("offscreen ", StringComparison.Ordinal)) throw new InvalidOperationException($"{first}; again: {again}");
            await PooledAsync(null);
            return $"{first}; again: {again}";
        });
        await Step("the page rendered off-screen, in a pooled browser that stays", async () =>
        {
            await StreamingAsync();
            var stream = await StreamBrowserAsync();
            var rendered = await RenderAsync(BrowserWait);
            if (!rendered.StartsWith("offscreen ", StringComparison.Ordinal)) throw new InvalidOperationException(rendered);
            await PooledAsync(stream);
            return rendered;
        });
        await Step("a slow request is stopped", async () =>
        {
            var heard = await StopSlowWorkAsync();
            Expect(heard[^1].StartsWith("stopped at ", StringComparison.Ordinal), heard);
            return string.Join(" | ", heard);
        });
        await Step("a slow request that ignores the stop", async () =>
        {
            await ClickAsync("stop-panel", "input");
            var heard = await StopSlowWorkAsync();
            Expect(heard[^1] == "finished, although it was told to stop", heard);
            await ClickAsync("stop-panel", "input");
            return string.Join(" | ", heard);
        });
        await Step("reloaded while a slow request runs, then another is stopped", async () =>
        {
            await ClickAsync("btn-work-start");
            await PanelAsync("working: 2 of 10");
            await ReloadAsync();
            var idle = (await ReadAsync()).Panel;
            if (idle != "slow request: idle") throw new InvalidOperationException($"the new page began with the old one's request: {idle}");
            var heard = await StopSlowWorkAsync();
            Expect(heard[^1].StartsWith("stopped at ", StringComparison.Ordinal), heard);
            return string.Join(" | ", heard);
        });
    }

    // ---- what a person does ------------------------------------------------------------------

    private async Task<string> StartStreamingAsync()
    {
        await ClickAsync("stream-start");
        PageState state = new();
        var took = await UntilAsync(async () =>
        {
            state = await ReadAsync();
            // An error never turns into a picture, so there is nothing to wait for.
            if (state.Line.StartsWith("stream error", StringComparison.Ordinal)) throw new InvalidOperationException(state.Line);
            return state.Line.StartsWith("streaming ", StringComparison.Ordinal);
        }, BrowserWait, () => state.Line);
        return $"{state.Line.Split(" — ")[0]} after {took} ms";
    }

    /// <summary>Render the page off-screen, and answer what the page then says of it.</summary>
    private async Task<string> RenderAsync(TimeSpan limit)
    {
        await ClickAsync("btn-render");
        PageState state = new();
        await UntilAsync(async () => (state = await ReadAsync()).Rendered is not "" and var said && !said.StartsWith("leasing", StringComparison.Ordinal),
            limit, () => state.Rendered);
        return state.Rendered;
    }

    /// <summary>A running stream to begin a step with, whatever the step before it left.</summary>
    private async Task StreamingAsync()
    {
        if (!(await ReadAsync()).Line.StartsWith("streaming ", StringComparison.Ordinal)) await StartStreamingAsync();
    }

    /// <summary>Wait, and make sure the start the step is about is not over: it would be another step's.</summary>
    private async Task<string> StillStartingAsync(int milliseconds)
    {
        await Task.Delay(milliseconds);
        var line = (await ReadAsync()).Line;
        return line.StartsWith("starting ", StringComparison.Ordinal) ? line : throw new InvalidOperationException($"not starting {milliseconds} ms in: {line}");
    }

    private async Task StopAsync()
    {
        await ClickAsync("stream-stop");
        PageState state = new();
        await UntilAsync(async () =>
        {
            state = await ReadAsync();
            if (state.Line.StartsWith("stream error", StringComparison.Ordinal)) throw new InvalidOperationException(state.Line);
            return state.CanStart && !state.CanStop;
        }, PageWait, () => $"still not stopped: {state.Line}");
    }

    private Task<long> LetGoAsync() => UntilAsync(async () => !await HeldAsync(), PageWait, () => "the profile is still held");

    /// <summary>Start the slow request, stop it two steps in, and return every different line the panel showed after that.</summary>
    private async Task<List<string>> StopSlowWorkAsync()
    {
        await ClickAsync("btn-work-start");
        await PanelAsync("working: 2 of 10");
        await ClickAsync("btn-work-stop");

        PageState state = new();
        var heard = new List<string>();
        await UntilAsync(async () =>
        {
            state = await ReadAsync();
            if (heard.Count == 0 || heard[^1] != state.Panel) heard.Add(state.Panel);
            return !state.Panel.StartsWith("working", StringComparison.Ordinal) && !state.Panel.StartsWith("stopping", StringComparison.Ordinal);
        }, PageWait, () => string.Join(" | ", heard));
        Expect(heard.Any(line => line.StartsWith("stopping", StringComparison.Ordinal)), heard);
        return heard;
    }

    /// <summary>Wait for the stop panel to say something that begins so.</summary>
    private async Task<string> PanelAsync(string start)
    {
        PageState state = new();
        await UntilAsync(async () => (state = await ReadAsync()).Panel.StartsWith(start, StringComparison.Ordinal), PageWait, () => state.Panel);
        return state.Panel;
    }

    /// <summary>Wait for the pane to say that its stream is over, or that its start failed, and how long that took.</summary>
    private async Task<(string Line, long After)> OverAsync()
    {
        PageState state = new();
        var took = await UntilAsync(async () => (state = await ReadAsync()).Line.StartsWith("ended: ", StringComparison.Ordinal)
            || state.Line.StartsWith("stream error: ", StringComparison.Ordinal), PageWait, () => state.Line);
        return (state.Line, took);
    }

    private Task ReloadAsync() => ReplaceDocumentAsync("the reload did not replace the document", ReloadPageAsync);

    /// <summary>Do it, and wait for the new document: its own script world, its bridge ready, its pane idle.</summary>
    private async Task ReplaceDocumentAsync(string otherwise, Func<Task> how)
    {
        var mark = $"document{++_documents}";
        await EvaluateAsync($"window.__lifecycle = '{mark}'");
        await how();
        PageState state = new();
        await UntilAsync(async () => (state = await ReadAsync()) is { Ready: true, CanStart: true } && state.Mark != mark,
            // As long as a browser's start: after a crash the page waits for a new process, as that does.
            BrowserWait, () => state.Mark == mark ? otherwise : $"the new document is not ready: {state.Line}");
    }

    // ---- the page ----------------------------------------------------------------------------

    private sealed record PageState
    {
        public bool Ready { get; init; }
        public string? Mark { get; init; }
        public bool CanStart { get; init; }
        public bool CanStop { get; init; }
        public string Line { get; init; } = "";
        public string Panel { get; init; } = "";
        public string Rendered { get; init; } = "";
    }

    private async Task<PageState> ReadAsync() => JsonSerializer.Deserialize<PageState>(await EvaluateAsync($$"""
        (() => {
          const of = (id) => document.querySelector(`[data-testid="${id}"]`);
          const [start, stop, frame] = [of('stream-start'), of('stream-stop'), of('stream-frame')];
          const ready = !!of('shell-capabilities')?.textContent.includes('{{ShellName}}');
          return { ready: ready && !!frame, mark: window.__lifecycle ?? null, canStart: !!start && !start.disabled, canStop: !!stop && !stop.disabled,
                   line: frame?.nextElementSibling?.textContent ?? '', panel: of('stop-panel')?.querySelector('[role=status]')?.textContent ?? '',
                   rendered: of('render-state')?.textContent ?? '' };
        })()
        """), JsonSerializerOptions.Web) ?? new();

    private async Task ClickAsync(string testId, string within = "")
    {
        // Where it is, and whether a click there would reach it: a person cannot press what is covered or disabled either.
        var json = await EvaluateAsync($$"""
            (() => {
              const el = document.querySelector('[data-testid="{{testId}}"] {{within}}'.trim());
              if (!el) return { why: 'is not on the page' };
              if (el.disabled) return { why: 'is disabled' };
              el.scrollIntoView({ block: 'center' });
              const r = el.getBoundingClientRect(), x = r.x + r.width / 2, y = r.y + r.height / 2;
              return el.contains(document.elementFromPoint(x, y)) ? { x, y } : { why: 'is covered' };
            })()
            """);
        using var at = JsonDocument.Parse(json);
        if (at.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"the page did not answer where '{testId}' is");
        if (at.RootElement.TryGetProperty("why", out var why)) throw new InvalidOperationException($"'{testId}' {why.GetString()}");
        foreach (var type in new[] { "mousePressed", "mouseReleased" })
        {
            await CallPageAsync("Input.dispatchMouseEvent", string.Create(CultureInfo.InvariantCulture,
                $$"""{"type":"{{type}}","x":{{at.RootElement.GetProperty("x").GetDouble()}},"y":{{at.RootElement.GetProperty("y").GetDouble()}},"button":"left","clickCount":1}"""));
        }
    }

    // ---- the lines -----------------------------------------------------------------------------

    private async Task Step(string what, Func<Task<string>> body)
    {
        Say($"BEGIN {what}");
        try
        {
            Say($"PASS {what}: {await body()}");
        }
        catch (Exception ex)
        {
            var open = "?";
            try { open = (await SessionBrowsersAsync()).ToString(CultureInfo.InvariantCulture); } catch { /* the failure above is the news */ }
            // A page nobody can see takes no click, as when another window lies over it.
            Say($"FAIL {what}: {ex.Message} [open session browsers: {open}; the page is {await EvaluateAsync("document.visibilityState")}]");
            // A new document, so one failure is not every later step's.
            try { await ReloadAsync(); } catch (Exception again) { Say($"INFO the page did not come back: {again.Message}"); }
        }
    }

    private static async Task<long> UntilAsync(Func<Task<bool>> done, TimeSpan limit, Func<string> last, int poll = 40)
    {
        var clock = Stopwatch.StartNew();
        while (!await done())
        {
            if (clock.Elapsed > limit) throw new TimeoutException($"nothing after {limit.TotalSeconds:0} s; last: {last()}");
            await Task.Delay(poll);
        }
        return clock.ElapsedMilliseconds;
    }

    private static void Expect(bool ok, List<string> heard)
    {
        if (!ok) throw new InvalidOperationException($"the panel said: {string.Join(" | ", heard)}");
    }

    /// <summary>One line for the driver. Unix ms first, for its own clock; ASCII, since a pipe takes the console's code page.</summary>
    public static void Say(string line) => Console.WriteLine(
        $"LIFECYCLE: {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {line.Replace('×', 'x').Replace("…", "...").Replace('—', '-').ReplaceLineEndings(" / ")}");
}
