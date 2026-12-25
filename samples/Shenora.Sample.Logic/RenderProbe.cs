using System.Text.Json;
using Shenora.Core.Ipc;
using Shenora.Core.Sessions;

namespace Shenora.Sample.Logic;

/// <summary>
/// The route-builder shape (<see cref="PortableSampleModule"/> shows the <see cref="ModuleBase"/> one): lease a pooled
/// off-screen session, render the requested page, and prove its script ran. The title and the length come from the LIVE
/// DOM, not from the response's bytes; the e2e drives this.
/// <para>
/// A failure's code says what to do about it, whichever call it came from: <c>RENDER_REFUSED</c>, this address will not be
/// rendered; <c>RENDER_BUSY</c>, <c>RENDER_DIED</c> and <c>RENDER_TIMED_OUT</c>, ask again (the pool has put the browser that
/// died or stopped answering aside, and makes another). Anything else is a mistake of the app's, and stays in the host's log.
/// </para>
/// </summary>
public static class RenderProbe
{
    /// <summary>Map <c>RENDER</c> / <c>PROBE</c> over the app's pool.</summary>
    public static void MapRenderProbe(this IMessageDispatcher dispatcher, RenderSessionPool pool) =>
        dispatcher.MapModule("RENDER", routes => routes.RouteAsync("PROBE", async (request, ct) =>
        {
            var url = PayloadHelper.GetRequiredValue<string>(request.Payload, "url");
            // Bound the lease: with Capacity 2, two wedged sessions would otherwise hang every
            // later PROBE request forever with no response. A real queue wait is fine; an
            // indefinite one is a structured RENDER_BUSY.
            //
            // LINKED to the request's own token, here and in every call below: a page that stopped waiting must not
            // keep its place in the queue, nor one of the two browsers.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                RenderSession session;
                // Its own limit alone: a page that stopped waiting, and a pool that closes with the app, are a cancellation.
                try { session = await pool.LeaseAsync(wait.Token); }
                catch (OperationCanceledException) when (wait.IsCancellationRequested && !ct.IsCancellationRequested) { throw new ShenoraException("RENDER_BUSY", "url", url); }
                await using (session) return await RenderAsync(session, url, ct);
            }
            // Around all of it: a renderer dies while its browser is being made, or loads, or is read, as it likes.
            catch (SessionEndedException) { throw new ShenoraException("RENDER_DIED", "url", url); }
        }));

    private static async Task<object?> RenderAsync(RenderSession session, string url, CancellationToken ct)
    {
        try
        {
            try { await session.NavigateAsync(url, ct); }
            // The guard (or the http/https gate) refused the data-driven URL: cross the bridge as a structured error, not as
            // leaked exception text.
            catch (Exception ex) when (ex is ArgumentException or (InvalidOperationException and not SessionEndedException and not ObjectDisposedException))
            {
                throw new ShenoraException("RENDER_REFUSED", "url", url);
            }
            var html = await session.GetHtmlAsync(ct) ?? "";
            var titleJson = await session.ExecuteScriptAsync("document.title", ct) ?? "\"\"";
            return new { Length = html.Length, Title = JsonSerializer.Deserialize<string>(titleJson) };
        }
        // The page stopped answering. Not around the lease, whose own timeout is a profile that did not open: that names the
        // folder, and belongs in the host's log.
        catch (TimeoutException) { throw new ShenoraException("RENDER_TIMED_OUT", "url", url); }
    }
}
