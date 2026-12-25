using Microsoft.Extensions.Logging;
using Shenora;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;

namespace Shenora.Mobile;

/// <summary>
/// The part of <see cref="MobileIpcBridge"/> that is not MAUI: option validation, the host bridge and the pump
/// wired together, the message handler, the flush, and the order the teardown runs in. The bridge hands it the
/// three things only a <c>HybridWebView</c> can do — post to the UI thread, write a raw message, tick a timer.
/// <para>
/// Exists so a test can refuse a post, throw from a write or hold the UI thread, none of which a control will do on
/// request: <c>MobileIpcCoreTests</c> drives it with plain delegates, so keep it free of any MAUI type. What stays in the
/// bridge is the wiring to the control, which <c>MobileIpcBridgeTests</c> runs on MAUI's own over a stand-in native view.
/// </para>
/// </summary>
internal sealed class MobileIpcCore : IDisposable
{
    private readonly MobileIpcBridgeOptions _options;
    private readonly ILogger? _log;
    private readonly NotificationPump _pump;
    private readonly IpcHostBridge _host;
    private readonly IUiDispatcher _ui;
    private readonly Func<string, bool> _sendRaw;
    private readonly Func<TimeSpan, Action, Action> _startTimer;
    private Action? _stopTimer;
    private bool _started;
    private bool _disposed;

    /// <param name="options">Validated now, so a bad value names itself at the call site rather than inside a timer.</param>
    /// <param name="ui">Where a message is handled, and where one is written to the page: both are UI-affine.</param>
    /// <param name="sendRaw">Write one message to the page, false when there is no view to write to. Called on the UI thread.</param>
    /// <param name="startTimer">Run the action on the UI thread at the interval until the returned action is called.</param>
    public MobileIpcCore(MobileIpcBridgeOptions options, IUiDispatcher ui, Func<string, bool> sendRaw,
                         Func<TimeSpan, Action, Action> startTimer)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _sendRaw = sendRaw ?? throw new ArgumentNullException(nameof(sendRaw));
        _startTimer = startTimer ?? throw new ArgumentNullException(nameof(startTimer));

        // Named against THIS type's option names, not the pump's: an adopter setting
        // MaxQueuedNotifications should not get an error about MaxQueued.
        if (options.MaxQueuedNotifications < 1)
            throw new ArgumentOutOfRangeException(nameof(options),
                $"{nameof(MobileIpcBridgeOptions.MaxQueuedNotifications)} must be at least 1 — 0 would silently discard every notification.");
        if (options.NotificationInterval < TimeSpan.FromMilliseconds(1))
            throw new ArgumentOutOfRangeException(nameof(options),
                $"{nameof(MobileIpcBridgeOptions.NotificationInterval)} must be at least 1 ms.");

        _log = options.Log;

        _pump = new NotificationPump(new NotificationPumpOptions
        {
            EventBus = options.EventBus,
            FlushInterval = options.NotificationInterval,
            MaxQueued = options.MaxQueuedNotifications,
            Filter = options.NotificationFilter,
            Log = options.Log,
        });

        _host = new IpcHostBridge(new IpcHostBridgeOptions
        {
            Dispatcher = options.Dispatcher,
            Pump = _pump,
            Shell = options.Shell,
            OnClientReady = options.OnClientReady,
            Log = options.Log,
            // ⚠ This bridge's lifetime is the PAGE's, and on mobile the page dies on every activity
            // recreation. Cancelling in-flight dispatches aborts work whose effects are HOST-side — a save
            // mid-picker died OPERATION_CANCELLED with the user's chosen file left empty (measured). The
            // work completes; the response is dropped with the page.
            CancelInFlightOnDispose = false,
        });
    }

    public bool IsClientReady => _pump.IsOpen;

    public NotificationPumpReport NotificationReport => _pump.Report();

    /// <summary>Start the flush timer. Once; the bridge hooks the message event right after, on the same thread.</summary>
    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException("MobileIpcBridge");
        if (_started) throw new InvalidOperationException("Attach() can only be called once.");
        _started = true;

        _stopTimer = _startTimer(_options.NotificationInterval, () => _pump.Flush(Send));
    }

    public void SendNotification(string module, string type, object? payload, string? scope) =>
        _pump.Enqueue(new IpcNotification { Module = module, Type = type, Payload = payload, Scope = scope });

    /// <summary>
    /// Take a message from the page, on whatever thread the platform raised it. Never throws.
    /// <para>
    /// 🔴 <b>Android raises it OFF the UI thread:</b> MAUI's <c>[JavascriptInterface]</c> method raises the event itself, on
    /// the web view's JavaBridge thread, and the page's script stands still until it returns. Handled right there, a
    /// handler's first segment ran off the UI thread and froze the page, and the rest of it ran on the thread pool,
    /// where every other shell keeps a handler on the UI thread (<c>docs/design/ipc.md</c>). iOS is on the main thread
    /// already, and there this runs inline.
    /// </para>
    /// </summary>
    public void Receive(string? message)
    {
        // Not refused after Dispose: what the page sent before its window went was asked for, and only its answer is dropped.
        if (!_ui.Post(() => HandleMessageAsync(message)))
            Log(() => "[Shenora.Mobile] A message from the page was dropped: the UI thread took no more work");
    }

    /// <summary>
    /// The page that handshook is gone, and so are its listeners: buffer until the next one says it is ready.
    /// ⚠ Only for a document that is certainly gone. A page that survives has spent its one handshake, and would never
    /// hear another event (<see cref="NotificationPump.Close"/>).
    /// </summary>
    public void ResetClientReady(string reason)
    {
        if (!_pump.IsOpen) return;
        _pump.Close();
        Log(() => $"[Shenora.Mobile] Buffering notifications until the client is ready again — {reason}");
    }

    /// <summary>
    /// Handle a message from the page, on the UI thread. Never throws, because its caller is an event handler: anything
    /// escaping re-throws on the UI thread's synchronization context with no caller to observe it.
    /// </summary>
    public async Task HandleMessageAsync(string? message)
    {
        try
        {
            if (message is not { Length: > 0 } json) return;

            // ConfigureAwait(true) — stay on the UI thread: the dispatch pipeline preserves the caller's
            // synchronization context BY DESIGN, and the write below is UI-affine.
            var response = await _host.HandleIncomingAsync(json).ConfigureAwait(true);
            if (response is not null) Send(response);
        }
        catch (Exception ex)
        {
            Log(() => "[Shenora.Mobile] Unhandled error in the IPC message handler", ex);
        }
    }

    /// <summary>False when the page was not given it. A write still queued behind the UI thread counts as given.</summary>
    private bool Send(string json)
    {
        // Through the ONE marshalling owner. A refused post means there is nowhere to post, and dropping is
        // correct — the client's own timeout and re-handshake cover it. Work outlives this bridge by design (its
        // dispatches are not cancelled), so an answer can arrive after Dispose, or be posted just before it: the page
        // that asked is gone, and its view is no longer this bridge's to write to.
        if (_disposed) return false;
        var failed = false;
        return _ui.Post(() =>
        {
            if (_disposed) return;
            try
            {
                if (_sendRaw(json)) return;
                failed = true;
                Log(() => "[Shenora.Mobile] A message for the page was dropped: its web view is gone");
            }
            catch (Exception ex)
            {
                failed = true;
                Log(() => "[Shenora.Mobile] SendRawMessage failed", ex);
            }
        }) && !failed;
    }

    private void Log(Func<string> message, Exception? failure = null) => AppCallback.Log(_log, message, exception: failure);

    /// <summary>
    /// The host bridge FIRST, before the transport and subscriptions go (it cancels nothing here —
    /// CancelInFlightOnDispose is off), then the timer, then the pump.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _host.Dispose();

        _stopTimer?.Invoke();
        _stopTimer = null;

        _pump.Dispose();
    }
}
