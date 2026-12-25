using Microsoft.Extensions.Time.Testing;
using Shenora.Core.Events;
using Shenora.Sample.Logic;

namespace Shenora.Tests.Samples;

/// <summary>The mobile sample's tick, whose page is made again while the app and its bus live on.</summary>
public class HeartbeatTests
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task A_page_made_again_does_not_leave_the_last_ones_tick_running()
    {
        var bus = new EventBus();
        var time = new FakeTimeProvider();
        using var ticks = new SemaphoreSlim(0);
        using var subscription = bus.Subscribe("APP", Heartbeat.Tick, _ => { ticks.Release(); return Task.CompletedTask; });

        // Three pages, each unloaded before the next: what three font-size changes do.
        for (var page = 0; page < 3; page++)
        {
            using var heartbeat = new Heartbeat(bus, "APP", Every, time);
            time.Advance(Every);
            Assert.True(await ticks.WaitAsync(TimeSpan.FromSeconds(5)), $"page {page} heard no tick");
            Assert.False(await ticks.WaitAsync(TimeSpan.FromMilliseconds(100)), $"page {page} heard an earlier page's tick too");
        }

        time.Advance(Every);
        Assert.False(await ticks.WaitAsync(TimeSpan.FromMilliseconds(100)), "a tick outlived every page");
    }
}
