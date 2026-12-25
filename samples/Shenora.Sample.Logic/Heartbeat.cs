using Shenora.Core.Events;

namespace Shenora.Sample.Logic;

/// <summary>
/// A <c>TICK</c> on the bus until it is disposed, so a page can SEE that events arrive.
/// <para>
/// 🔴 <b>Whoever starts one owes it an end.</b> The bus lives as long as the app and a phone's page does not: Android
/// makes the page again for a font-size or language change. The mobile sample's loop had no end, so each new page added
/// one more, and every one of them went on ticking at the page that was left.
/// </para>
/// </summary>
public sealed class Heartbeat : IDisposable
{
    /// <summary>The event's type.</summary>
    public const string Tick = "TICK";

    private readonly CancellationTokenSource _stop = new();

    /// <summary>Ticks from now on, the first time after one interval.</summary>
    /// <param name="events">The bus the page's bridge forwards.</param>
    /// <param name="module">The module the event is published under.</param>
    /// <param name="every">The interval.</param>
    /// <param name="time">The clock; the system's by default.</param>
    public Heartbeat(IEventBus events, string module, TimeSpan every, TimeProvider? time = null) =>
        _ = RunAsync(events, module, new PeriodicTimer(every, time ?? TimeProvider.System), _stop.Token);

    private static async Task RunAsync(IEventBus events, string module, PeriodicTimer timer, CancellationToken stop)
    {
        using (timer)
        {
            try
            {
                for (var tick = 1; await timer.WaitForNextTickAsync(stop).ConfigureAwait(false); tick++)
                    events.Emit(module, Tick, new { tick, at = DateTime.UtcNow.ToString("HH:mm:ss") });
            }
            catch (OperationCanceledException) { /* disposed: that is how it ends */ }
        }
    }

    /// <summary>No tick follows.</summary>
    public void Dispose() => _stop.Cancel();
}
