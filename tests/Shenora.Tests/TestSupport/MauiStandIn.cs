using System.Collections.Concurrent;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Handlers;

namespace Shenora.Tests.TestSupport;

/// <summary>
/// The two things MAUI's plain <c>net10.0</c> library leaves to a platform: a UI thread and the native web view.
/// Everything between them is MAUI's own shipped code, the real <c>HybridWebView</c> control among it, so
/// <c>MobileIpcBridge</c> runs here as an app runs it. What stays a device's to prove is the native view itself.
/// </summary>
internal sealed class MauiUiThread : SynchronizationContext, IDispatcher, IDispatcherProvider, IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly ConcurrentQueue<Exception> _escaped = new();
    private readonly Thread _thread;

    public MauiUiThread()
    {
        _thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var work in _work.GetConsumingEnumerable())
            {
                // On a device this is a process that died. Kept, so a test says it rather than the test host going down.
                try { work(); } catch (Exception ex) { _escaped.Enqueue(ex); }
            }
        }) { IsBackground = true, Name = "MAUI UI (stand-in)" };
        _thread.Start();
    }

    public int ThreadId => _thread.ManagedThreadId;

    /// <summary>What reached the top of the UI thread with nobody to catch it.</summary>
    public IReadOnlyCollection<Exception> Escaped => _escaped;

    public List<ManualTimer> Timers { get; } = [];

    /// <summary>Run on the UI thread and wait. MAUI finds a control's dispatcher by the thread that makes it.</summary>
    public T Run<T>(Func<T> body)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            DispatcherProvider.SetCurrent(this);
            try { done.SetResult(body()); } catch (Exception ex) { done.SetException(ex); }
        });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    public void Run(Action body) => Run(() => { body(); return true; });

    /// <summary>Everything posted so far has run.</summary>
    public void Drain() => Run(() => { });

    bool IDispatcher.IsDispatchRequired => Environment.CurrentManagedThreadId != ThreadId;

    bool IDispatcher.Dispatch(Action action) => TryAdd(action);

    bool IDispatcher.DispatchDelayed(TimeSpan delay, Action action) => TryAdd(action);

    IDispatcherTimer IDispatcher.CreateTimer()
    {
        var timer = new ManualTimer();
        Timers.Add(timer);
        return timer;
    }

    IDispatcher? IDispatcherProvider.GetForCurrentThread() => Environment.CurrentManagedThreadId == ThreadId ? this : null;

    public override void Post(SendOrPostCallback d, object? state) => TryAdd(() => d(state));

    private bool TryAdd(Action action)
    {
        try { return _work.TryAdd(action); } catch (InvalidOperationException) { return false; }
    }

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    /// <summary>A dispatcher timer that ticks when the test says so.</summary>
    internal sealed class ManualTimer : IDispatcherTimer
    {
        public TimeSpan Interval { get; set; }
        public bool IsRepeating { get; set; }
        public bool IsRunning { get; private set; }
        public event EventHandler? Tick;
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;

        /// <summary>One interval has passed. Nothing happens on a stopped timer, as on a device. Call on the UI thread.</summary>
        public void Elapse() { if (IsRunning) Tick?.Invoke(this, EventArgs.Empty); }
    }
}

/// <summary>What the page was given, and on which thread it was written.</summary>
internal sealed class StandInWebView
{
    public ConcurrentQueue<(string Message, int ThreadId)> Written { get; } = new();
    public string[] Messages => [.. Written.Select(write => write.Message)];
}

/// <summary>MAUI's handler with <see cref="StandInWebView"/> in the place of Android's WebView or a WKWebView.</summary>
internal sealed class StandInHybridWebViewHandler() : ViewHandler<IHybridWebView, StandInWebView>(
    new PropertyMapper<IHybridWebView, StandInHybridWebViewHandler>(),
    new CommandMapper<IHybridWebView, StandInHybridWebViewHandler>
    {
        // The command MAUI's HybridWebView.SendRawMessage invokes on whichever handler it has, and on none when it has none.
        [nameof(HybridWebView.SendRawMessage)] = (handler, _, argument) =>
            handler.PlatformView.Written.Enqueue((((HybridWebViewRawMessage)argument!).Message!, Environment.CurrentManagedThreadId)),
    })
{
    protected override StandInWebView CreatePlatformView() => new();
}
