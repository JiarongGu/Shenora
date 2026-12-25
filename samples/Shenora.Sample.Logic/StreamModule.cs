using Microsoft.Extensions.Logging;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Sessions;

namespace Shenora.Sample.Logic;

/// <summary>
/// THE SEAM TEST for the kit's <see cref="StreamingSession"/> (D21): the app's half of a co-browse pane. The kit ships an
/// off-screen browser that streams frames and takes synthetic input, and no transport, viewer or opinion about what
/// that is for. So the app builds the product: frames are BINARY and this bridge is JSON, so they go out as base64 in
/// notifications. A server-backed app would push the same bytes down a WebSocket, and the session would not know.
/// <para>
/// 🔴 <b>Starting a browser takes seconds, and anything can happen in them</b>: a stop, a reload, another START, a dead
/// renderer. So a START takes the one place there is BEFORE it waits for anything, and everything after it acts on ITS
/// stream and never on "the current one": a stopped START that finished late used to close the stream that had replaced it.
/// </para>
/// <para>
/// The page names each stream, in the request's <c>scope</c>, and every event about it carries the name back. That is how
/// a page tells the end of the stream before from the end of the one it has; the bridge delivers both.
/// </para>
/// <para>Each START has one answer, and each stream that was answered with success has one <c>ENDED</c>.</para>
/// </summary>
/// <param name="sessions">The shell's browsers.</param>
/// <param name="browser">What the streamed browser is made with: the shell's own options, its profile among them.</param>
/// <param name="mayNavigate">The SSRF seam: a page names the address, and this decides.</param>
/// <param name="events">Where frames and ends go out.</param>
/// <param name="logger">Why a START failed. The page gets a code, never the exception's text.</param>
public sealed class StreamModule(
    ISessionHost sessions,
    SessionBrowserOptions browser,
    Func<Uri, CancellationToken, Task<bool>> mayNavigate,
    IEventBus events,
    ILogger? logger = null) : ModuleBase(logger, events)
{
    /// <summary>The module's name on the wire.</summary>
    public const string Module = "STREAM";

    // One stream at a time, purely to keep the sample small: the kit has no such limit. Guarded by the lock, because a
    // stream's end arrives on whatever thread the browser reports it on.
    private readonly Lock _lock = new();
    private LiveStream? _current;

    /// <summary>One stream, from the START that asked for it to its end.</summary>
    private sealed class LiveStream(string? name)
    {
        public string? Name { get; } = name;

        /// <summary>Fires when nobody wants it any more. Never disposed: it has no timer, and a late end may still fire it.</summary>
        public CancellationTokenSource Unwanted { get; } = new();

        /// <summary>Set, under the lock, once its START is answered with success. From then on its end is an event.</summary>
        public StreamingSession? Session { get; set; }

        /// <summary>Why its session ended, once it has.</summary>
        public StreamingSessionEnded? Ended { get; set; }
    }

    /// <inheritdoc />
    public override string ModuleName => Module;

    /// <summary>
    /// The page that started the stream is gone (a reload, a navigation, a crash), so the stream goes too, running or
    /// still starting. The host calls it as the new DOCUMENT loads: only the host sees a reload, since a page's own
    /// cleanup does not run on one, and a reset on the ready handshake would race what the new page has already sent.
    /// </summary>
    public void PageGone() => _ = EndAsync(TakeCurrent(_ => true));

    /// <inheritdoc />
    protected override async Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context, CancellationToken cancellationToken)
    {
        switch (request.Type)
        {
            case "START":
                await StartAsync(PayloadHelper.GetRequiredValue<string>(request.Payload, "url"), request.Scope, context, cancellationToken);
                return new { Started = true };

            case "INPUT":
                // The kit's LEGACY wire shape ON PURPOSE: it exercises the documented adoption shim, the path a
                // migrating app takes. A greenfield app would build SessionInput records from a shape of its own.
                if (!SessionInput.TryParseLegacyJson(PayloadHelper.GetRequiredValue<string>(request.Payload, "input"), out var input))
                    throw new ShenoraException("STREAM_BAD_INPUT");
                StreamingSession? session;
                lock (_lock) session = _current is { } stream && Names(request, stream) ? stream.Session : null;
                if (session is null) throw new ShenoraException("STREAM_NOT_RUNNING");
                await session.DispatchAsync(input!, cancellationToken);
                return null;

            case "STOP":
                // Success with nothing to stop: a page stops what it no longer wants, and need not know if it was there.
                await EndAsync(TakeCurrent(stream => Names(request, stream)));
                return new { Stopped = true };

            default:
                throw UnknownType(request);
        }
    }

    /// <summary>A request that names no stream means whichever there is.</summary>
    private static bool Names(IpcRequest request, LiveStream stream) => request.Scope is null || request.Scope == stream.Name;

    private async Task StartAsync(string url, string? name, IModuleContext context, CancellationToken cancellationToken)
    {
        var stream = new LiveStream(name);
        lock (_lock)
        {
            // Taken here and not when the browser is up, or two STARTs would both find it free.
            if (_current is not null) throw new ShenoraException("STREAM_ALREADY_RUNNING");
            _current = stream;
        }

        // The page gave up on this request, or the stream was stopped, reloaded away or died: one signal for all of them.
        using var given = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stream.Unwanted.Token);
        StreamingSession? session = null;
        try
        {
            session = await StreamingSession.StartAsync(new StreamingSessionOptions
            {
                Host = sessions,
                Browser = browser,
                NavigationGuard = mayNavigate,
                OnEnded = ended => OnEnded(stream, ended, context),
            }, given.Token);
            await session.Controller.NavigateAsync(url, given.Token);

            lock (_lock)
            {
                // The place and the end as well as the token, which hears of a stop a moment AFTER the place was taken:
                // a stream handed over in that moment would have no owner left to end it.
                if (_current != stream || stream.Ended is not null || given.IsCancellationRequested)
                    throw new OperationCanceledException(given.Token);
                stream.Session = session;
            }
        }
        catch (Exception ex)
        {
            // Read BEFORE the dispose below, which ends the session itself and says so through the same OnEnded.
            StreamingSessionEnded? died;
            lock (_lock) died = stream.Ended;
            var unwanted = ex is OperationCanceledException || given.IsCancellationRequested;

            // A browser may be live already, with this the only handle to it: a window and a process holding the profile.
            Release(stream);
            if (session is not null) await session.DisposeAsync();

            // Asked first, because a dead renderer fires the token too.
            if (died is not null || (ex is SessionEndedException && !unwanted))
            {
                AppCallback.Log(context.Logger, () => $"STREAM/START: the browser ended while '{url}' loaded: {died?.Detail ?? ex.Message}", LogLevel.Warning);
                throw new ShenoraException("STREAM_DIED", "url", url);
            }
            if (unwanted) throw new OperationCanceledException(given.Token);
            AppCallback.Log(context.Logger, () => $"STREAM/START failed for '{url}'", LogLevel.Warning, ex);
            throw new ShenoraException("STREAM_REFUSED", "url", url);
        }

        _ = PumpAsync(session, stream, context);
    }

    /// <summary>
    /// The session is over, whoever ended it. On the UI thread, or in a browser's callback, or inside a dispose.
    /// </summary>
    private void OnEnded(LiveStream stream, StreamingSessionEnded ended, IModuleContext context)
    {
        StreamingSession? session;
        lock (_lock)
        {
            stream.Ended = ended;
            session = stream.Session;
        }
        // Its START is still under way and owns the teardown, whatever it is waiting for.
        if (session is null) { stream.Unwanted.Cancel(); return; }

        // 🔴 DISPOSE, don't just forget: a dead renderer ends the session with nobody calling STOP, and its browser
        // would hold the profile for the life of the app.
        Release(stream);
        _ = session.DisposeAsync();
        // WHY it stopped, so a crash and a deliberate stop look different on the page.
        context.Publish("ENDED", new { Reason = ended.Reason.ToString(), ended.Detail }, stream.Name);
    }

    /// <summary>Free the place, if this stream still has it.</summary>
    private void Release(LiveStream stream) => TakeCurrent(current => current == stream);

    private LiveStream? TakeCurrent(Func<LiveStream, bool> wanted)
    {
        lock (_lock)
        {
            if (_current is not { } stream || !wanted(stream)) return null;
            _current = null;   // free at once: what is left of this stream must not hold up the next
            return stream;
        }
    }

    /// <summary>End a stream that was taken out of its place. One still starting is told, and its START cleans up.</summary>
    private async Task EndAsync(LiveStream? stream)
    {
        if (stream is null) return;
        StreamingSession? session;
        lock (_lock) session = stream.Session;
        if (session is null) await stream.Unwanted.CancelAsync();
        else await session.DisposeAsync();
    }

    /// <summary>
    /// The app owns the pump. The channel completing (a dispose, or a dead renderer) ends the loop; a fault in here would
    /// otherwise surface only as an unobserved task exception, long after the fact and with no route to the page.
    /// </summary>
    private static async Task PumpAsync(StreamingSession session, LiveStream stream, IModuleContext context)
    {
        try
        {
            await foreach (var frame in session.Frames.ReadAllAsync().ConfigureAwait(false))
                context.Publish("FRAME", new
                {
                    Bytes = Convert.ToBase64String(frame.Bytes),
                    // The viewer builds a data: URL from it, so the format travels WITH the frame.
                    Format = frame.Format.ToString().ToLowerInvariant(),
                    frame.Width,
                    frame.Height,
                }, stream.Name);
        }
        catch (Exception ex)
        {
            AppCallback.Log(context.Logger, () => "STREAM: the frame pump stopped", LogLevel.Warning, ex);
        }
    }
}
