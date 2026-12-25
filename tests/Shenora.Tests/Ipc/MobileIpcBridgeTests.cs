using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Shenora;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Mobile;
using Shenora.Tests.TestSupport;

namespace Shenora.Tests.Ipc;

/// <summary>
/// <c>MobileIpcBridge</c> on MAUI's real <c>HybridWebView</c>: the event hook, the dispatcher timer, and what becomes of
/// both when the control loses its native view. Only that view and the UI thread are stand-ins (<see cref="MauiUiThread"/>).
/// </summary>
public class MobileIpcBridgeTests
{
    private sealed class Harness : IDisposable
    {
        public readonly MauiUiThread Ui = new();
        public readonly EventBus Bus = new();
        public readonly MessageDispatcher Dispatcher = new();
        public readonly List<string> Lines = [];
        public readonly HybridWebView Control;
        public readonly MobileIpcBridge Bridge;

        public Harness()
        {
            Control = Ui.Run(() => new HybridWebView());
            Bridge = Ui.Run(() => new MobileIpcBridge(Control, new MobileIpcBridgeOptions
            {
                Dispatcher = Dispatcher,
                EventBus = Bus,
                Log = AppCallback.Logger(line => { lock (Lines) Lines.Add(line); }),
            }));
            Ui.Run(Bridge.Attach);
        }

        /// <summary>A new native view, which loads the page again. That is what a new handler is.</summary>
        public StandInWebView Show() => Ui.Run(() =>
        {
            var handler = new StandInHybridWebViewHandler();
            Control.Handler = handler;
            return handler.PlatformView;
        });

        /// <summary>
        /// As Android delivers it: MAUI's <c>[JavascriptInterface]</c> method raises the event itself, on the web view's
        /// own JavaBridge thread, and the page's script waits until it returns.
        /// </summary>
        public void FromAndroidPage(params string[] messages)
        {
            var javaBridge = new Thread(() => { foreach (var message in messages) ((IHybridWebView)Control).RawMessageReceived(message); });
            javaBridge.Start();
            Assert.True(javaBridge.Join(TimeSpan.FromSeconds(10)), "the page's script is still waiting for the host");
        }

        /// <summary>As iOS delivers it: on the main thread.</summary>
        public void FromIosPage(string message) => Ui.Run(() => ((IHybridWebView)Control).RawMessageReceived(message));

        public void Tick() => Ui.Run(() => Assert.Single(Ui.Timers).Elapse());

        public void Dispose()
        {
            Ui.Run(Bridge.Dispose);
            Ui.Dispose();
            Assert.Empty(Ui.Escaped);
        }
    }

    private static string Json(string type, string id) => IpcJson.Serialize(new IpcRequest { Id = id, Module = "APP", Type = type });

    private static readonly string Ready =
        IpcJson.Serialize(new IpcRequest { Id = "h1", Module = IpcHostBridge.HandshakeModule, Type = IpcHostBridge.HandshakeType });

    [Fact]
    public async Task An_Android_request_runs_on_the_UI_thread_and_resumes_there()
    {
        using var h = new Harness();
        var view = h.Show();
        var threads = new List<int>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Dispatcher.MapModule("APP", routes => routes.RouteAsync("WHERE", async (_, _) =>
        {
            threads.Add(Environment.CurrentManagedThreadId);
            await gate.Task;
            threads.Add(Environment.CurrentManagedThreadId);
            answered.SetResult();
            return "done";
        }));

        h.FromAndroidPage(Json("WHERE", "r1"));
        gate.SetResult();
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        h.Ui.Drain();

        Assert.Equal([h.Ui.ThreadId, h.Ui.ThreadId], threads);
        var (message, writtenOn) = Assert.Single(view.Written);
        Assert.Contains("\"id\":\"r1\"", message);
        Assert.Equal(h.Ui.ThreadId, writtenOn);
    }

    [Fact]
    public async Task A_slow_handler_does_not_hold_the_Android_page_script()
    {
        using var h = new Harness();
        h.Show();
        using var release = new ManualResetEventSlim();
        h.Dispatcher.MapRoute("APP", "BUSY", _ => { release.Wait(TimeSpan.FromSeconds(10)); return null; });

        // The page's call into the host is synchronous on Android, so a handler run inside it freezes the page.
        var page = Task.Run(() => h.FromAndroidPage(Json("BUSY", "r1")));
        var first = await Task.WhenAny(page, Task.Delay(TimeSpan.FromSeconds(2)));
        release.Set();
        await page;

        Assert.True(first == page, "the page's script waited for the handler");
    }

    [Fact]
    public void Android_requests_are_handled_in_the_order_the_page_sent_them()
    {
        using var h = new Harness();
        h.Show();
        var seen = new List<string>();
        h.Dispatcher.MapRoute("APP", "NEXT", request => { seen.Add(request.Id); return null; });
        var ids = Enumerable.Range(0, 200).Select(i => $"r{i}").ToArray();

        h.FromAndroidPage([.. ids.Select(id => Json("NEXT", id))]);
        h.Ui.Drain();

        Assert.Equal(ids, seen);
    }

    [Fact]
    public void An_iOS_request_is_handled_before_its_event_returns()
    {
        // Already on the main thread, so nothing is queued behind whatever else the app posted there.
        using var h = new Harness();
        var view = h.Show();
        h.Dispatcher.MapRoute("APP", "PING", _ => "pong");

        h.FromIosPage(Json("PING", "r1"));

        Assert.Contains("pong", Assert.Single(view.Messages));
    }

    [Fact]
    public void What_is_pushed_while_there_is_no_native_view_waits_for_the_next_page()
    {
        using var h = new Harness();
        h.Show();
        h.FromAndroidPage(Ready);
        h.Ui.Drain();

        // MAUI's SendRawMessage does nothing at all without a handler, and says nothing either.
        var away = h.Ui.Run(() =>
        {
            h.Bus.Emit("APP", "TICK");
            ((IElement)h.Control).Handler = null;
            Assert.Single(h.Ui.Timers).Elapse();
            return h.Bridge.NotificationReport;
        });
        Assert.Equal((0, 1, 0), (away.Delivered, away.Pending, away.Unsent));

        var next = h.Show();
        h.FromAndroidPage(Ready);
        h.Ui.Drain();
        h.Tick();

        Assert.Single(next.Messages, message => message.Contains("TICK", StringComparison.Ordinal));
        var back = h.Bridge.NotificationReport;
        Assert.Equal((1, 0, 0), (back.Delivered, back.Pending, back.Unsent));
    }

    [Fact]
    public void A_new_native_view_gets_nothing_until_its_own_page_is_ready()
    {
        using var h = new Harness();
        var first = h.Show();
        h.FromAndroidPage(Ready);
        h.Ui.Drain();
        h.Bus.Emit("APP", "ONE");
        h.Tick();
        Assert.Contains(first.Messages, message => message.Contains("ONE", StringComparison.Ordinal));

        // The same bridge and control, a new view: its document has still to load, and has no listeners yet.
        var second = h.Show();
        Assert.False(h.Bridge.IsClientReady);
        h.Bus.Emit("APP", "TWO");
        h.Tick();
        Assert.Empty(second.Messages);

        h.FromAndroidPage(Ready);
        h.Ui.Drain();
        h.Tick();
        Assert.Contains(second.Messages, message => message.Contains("TWO", StringComparison.Ordinal));
        Assert.DoesNotContain(first.Messages, message => message.Contains("TWO", StringComparison.Ordinal));
    }

    [Fact]
    public void Dispose_stops_the_timer_and_lets_go_of_the_control()
    {
        var h = new Harness();
        var view = h.Show();
        var handled = 0;
        h.Dispatcher.MapRoute("APP", "PING", _ => { handled++; return null; });
        h.FromAndroidPage(Ready);
        h.Ui.Drain();
        var before = view.Messages.Length;

        h.Ui.Run(h.Bridge.Dispose);
        h.Bus.Emit("APP", "LATE");
        h.FromAndroidPage(Json("PING", "r1"));
        h.Tick();

        Assert.False(Assert.Single(h.Ui.Timers).IsRunning);
        Assert.Equal(0, handled);
        Assert.Equal(before, view.Messages.Length);
        h.Show();   // a view shown again later is nothing to a bridge that is gone
        h.Dispose();
    }

    [Fact]
    public void A_request_the_page_sent_before_the_bridge_went_still_runs()
    {
        // The save a page posts as its window is recreated: its answer has nowhere to go, but the work was asked for.
        var h = new Harness();
        var view = h.Show();
        var saved = false;
        h.Dispatcher.MapRoute("APP", "SAVE", _ => { saved = true; return null; });

        h.Ui.Run(() =>
        {
            h.FromAndroidPage(Json("SAVE", "r1"));   // the UI thread is busy with this, so the request waits its turn
            h.Bridge.Dispose();
        });
        h.Ui.Drain();

        Assert.True(saved);
        Assert.Empty(view.Messages);
        h.Dispose();
    }
}
