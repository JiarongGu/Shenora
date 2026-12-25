using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Sample.Logic;

namespace Shenora.Tests.Ipc;

/// <summary>
/// One slow request from the page's message to its last word, through the composition an app gets by default: host
/// bridge, dispatcher, tracker, bus and pump, over a channel that is a list of strings. The parts have their own
/// tests; these hold what a PAGE can conclude, which no part decides alone. The route is the sample's own.
/// </summary>
public class RequestLifecycleTests
{
    private sealed class Page : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly NotificationPump _pump;
        public readonly IpcHostBridge Host;
        public readonly List<string> Lines = [];

        public Page(int maxQueued = 10_000)
        {
            var services = new ServiceCollection();
            services.AddSingleton<ILoggerFactory>(new AppLogging(Lines));
            services.AddSingleton<IEventBus, EventBus>();
            services.AddShenoraRequests(new IpcRequestTrackerOptions { GracePeriod = TimeSpan.FromMilliseconds(1), ProgressInterval = TimeSpan.Zero });
            // The slow route takes no service; the module's others, which do, are not called.
            services.AddSingleton<IIpcModule>(new PortableSampleModule(null!, null!, null!, null!, null!, null!, null!));
            services.UseMessageDispatcher((_, dispatcher) => dispatcher.MapModule("TEST", routes => routes.RouteAsync(
                "THROWS_WHEN_TOLD", async (_, ct) =>
                {
                    // Not disposed: the delay ends first, and a handler that unwound in time took this one back before it ran.
                    ct.Register(() => throw new InvalidOperationException("the handler's own bug"));
                    await Task.Delay(Timeout.Infinite, ct);
                    return null;
                })));
            _services = services.BuildServiceProvider();
            _pump = new NotificationPump(new NotificationPumpOptions
            {
                EventBus = _services.GetRequiredService<IEventBus>(), MaxQueued = maxQueued,
            });
            _pump.Open();
            Host = new IpcHostBridge(new IpcHostBridgeOptions
            {
                Dispatcher = _services.GetRequiredService<IMessageDispatcher>(), Pump = _pump,
            });
        }

        /// <summary>Post one request, and the answer the page will get. Bounded: a lost token would hang the suite.</summary>
        public async Task<JsonElement> SendAsync(string id, string module, string type, object? payload = null)
        {
            var json = await Host.HandleIncomingAsync(IpcJson.Serialize(new { id, module, type, payload }))
                .WaitAsync(TimeSpan.FromSeconds(10));
            return JsonDocument.Parse(json!).RootElement;
        }

        public Task<JsonElement> StartWork(string id, bool finishAnyway) => SendAsync(id, PortableSampleModule.Module,
            "SLOW_WORK", new { steps = 20, stepMs = 15, finishAnyway });

        public Task<JsonElement> Cancel(string id) => SendAsync($"cancel-{id}", "SHENORA.REQUESTS", "CANCEL", new { requestId = id });

        /// <summary>The next batch the page is given, or null.</summary>
        public JsonElement? NextBatch()
        {
            string? sent = null;
            _pump.Flush(json => { sent = json; return true; });
            return sent is null ? null : JsonDocument.Parse(sent).RootElement;
        }

        /// <summary>Wait for a snapshot of the request that satisfies the test, as a page folding batches sees it.</summary>
        public async Task<JsonElement> SnapshotAsync(string id, Func<JsonElement, bool> wanted)
        {
            for (var deadline = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < deadline; await Task.Delay(5))
            {
                if (NextBatch() is not { } batch) continue;
                foreach (var status in batch.GetProperty("payload").EnumerateArray().Select(n => n.GetProperty("payload")))
                    if (status.GetProperty("id").GetString() == id && wanted(status)) return status;
            }
            throw new TimeoutException($"No such snapshot of {id} arrived.");
        }

        public void Dispose()
        {
            Host.Dispose();
            _pump.Dispose();
            _services.Dispose();
        }
    }

    private sealed class AppLogging(List<string> lines) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => AppCallback.Logger(line => { lock (lines) lines.Add(line); });
        public void Dispose() { }
    }

    private static double Steps(JsonElement status) =>
        status.TryGetProperty("progress", out var progress) ? progress.GetProperty("value").GetDouble() : 0;

    private static string? Code(JsonElement response) => response.GetProperty("error").GetProperty("code").GetString();

    [Fact]
    public async Task A_slow_request_reports_progress_and_its_answer_says_that_it_stopped()
    {
        using var page = new Page();
        var answer = page.StartWork("r1", finishAnyway: false);
        await page.SnapshotAsync("r1", status => Steps(status) >= 2);

        Assert.True((await page.Cancel("r1")).GetProperty("success").GetBoolean());

        var response = await answer;
        Assert.False(response.GetProperty("success").GetBoolean());
        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(response));
        var last = await page.SnapshotAsync("r1", status => status.GetProperty("state").GetString() == "cancelled");
        Assert.InRange(Steps(last), 2, 19);
    }

    /// <summary>
    /// The case a page gets wrong if it takes "cancel was accepted" for "it stopped": the request's OWN answer is the only
    /// thing that says how it ended.
    /// </summary>
    [Fact]
    public async Task A_handler_that_ignores_the_stop_answers_with_its_result()
    {
        using var page = new Page();
        var answer = page.StartWork("r1", finishAnyway: true);
        await page.SnapshotAsync("r1", status => Steps(status) >= 1);

        Assert.True((await page.Cancel("r1")).GetProperty("success").GetBoolean());

        var response = await answer;
        Assert.True(response.GetProperty("success").GetBoolean());
        Assert.Equal(20, response.GetProperty("data").GetProperty("steps").GetInt32());
        Assert.True(response.GetProperty("data").GetProperty("toldToStop").GetBoolean());
    }

    [Fact]
    public async Task A_page_that_lost_progress_is_told_and_can_read_where_the_request_is_now()
    {
        using var page = new Page(maxQueued: 1);
        var answer = page.StartWork("r1", finishAnyway: false);

        // Nobody flushes while the page is away, so all but the newest snapshot is pushed out of the queue.
        JsonElement now = default;
        for (var deadline = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < deadline; await Task.Delay(5))
        {
            var all = (await page.SendAsync("list", "SHENORA.REQUESTS", "LIST")).GetProperty("data");
            now = all.EnumerateArray().SingleOrDefault(status => status.GetProperty("id").GetString() == "r1");
            if (now.ValueKind == JsonValueKind.Object && Steps(now) >= 3) break;
        }

        Assert.InRange(Steps(now), 3, 20);   // where it is now, whatever was lost on the way
        Assert.True(page.NextBatch()!.Value.GetProperty("dropped").GetInt64() >= 2);
        await page.Cancel("r1");
        await answer;
    }

    [Fact]
    public async Task A_page_that_goes_away_stops_what_it_was_waiting_for()
    {
        using var page = new Page();
        var answer = page.StartWork("r1", finishAnyway: false);
        await page.SnapshotAsync("r1", status => Steps(status) >= 1);

        page.Host.Dispose();

        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(await answer));
    }

    /// <summary>A handler's own bug in its cancellation callback used to vanish: the tracker had no logger unless the app set one.</summary>
    [Fact]
    public async Task What_a_handler_throws_when_told_to_stop_reaches_the_apps_log()
    {
        using var page = new Page();
        var answer = page.SendAsync("r1", "TEST", "THROWS_WHEN_TOLD");
        await page.SnapshotAsync("r1", _ => true);

        await page.Cancel("r1");

        Assert.Equal(IpcErrorCodes.OperationCancelled, Code(await answer));
        lock (page.Lines) Assert.Contains(page.Lines, line => line.Contains("Request cancel signal failed", StringComparison.Ordinal));
    }
}
