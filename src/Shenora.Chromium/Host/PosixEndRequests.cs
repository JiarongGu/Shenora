#if !CEF_WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Shenora.Chromium.Host;

/// <summary>
/// Another program, or a terminal, telling this app to end on Linux and macOS: <c>SIGTERM</c> from the update launcher, a session or
/// service manager and <c>kill</c>, <c>SIGINT</c> from Ctrl+C, <c>SIGHUP</c> from a terminal that closes.
/// <para>
/// 🔴 Chromium takes all three as it starts, and on <c>SIGTERM</c> exits the process there and then, with exit code 0 (measured on Linux,
/// CEF 154): the app's stop hooks never ran and its window's place was not saved, with nothing in any log. So they are taken back once
/// Chromium has started.
/// </para>
/// <para>
/// They are never given back. The update launcher asks an app that is closing already, and an app's services are disposed after
/// <c>Run</c> returned: with the signal's own meaning back by then, either was cut short. An app that hangs is for <c>SIGKILL</c>, which is
/// what every one of those senders goes on to, or <c>SIGQUIT</c>, which is not taken.
/// </para>
/// </summary>
internal sealed class PosixEndRequests
{
    /// <summary>The process's one: a signal is the process's.</summary>
    public static readonly PosixEndRequests Process = new();

    private static readonly PosixSignal[] Signals = [PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP];

    private readonly Lock _gate = new();
    private readonly List<IDisposable> _held = [];
    private PosixSignal? _asked;
    private Action<PosixSignal>? _end;

    /// <summary>Take the signals, once Chromium has taken them: from here on they only ask. The first call does it.</summary>
    public void Take() => Take((signal, asked) => PosixSignalRegistration.Create(signal, context =>
    {
        context.Cancel = true;   // else the process ends on it all the same
        asked(context.Signal);
    }));

    /// <summary>As <see cref="Take()"/>, with <paramref name="hold"/> standing in for the process's signals in tests.</summary>
    internal void Take(Func<PosixSignal, Action<PosixSignal>, IDisposable> hold)
    {
        lock (_gate)
        {
            if (_held.Count > 0) return;
            foreach (var signal in Signals) _held.Add(hold(signal, Ask));
        }
    }

    /// <summary>
    /// Whether the app has been asked to end. When it has not, <paramref name="end"/> runs once when it is, on a thread of the
    /// runtime's: there is one end, however often it is asked for (Ctrl+C reaches an app behind its starter twice).
    /// </summary>
    public bool AskedOr(Action<PosixSignal> end)
    {
        lock (_gate)
        {
            if (_asked is not null) return true;
            _end = end;
            return false;
        }
    }

    private void Ask(PosixSignal signal)
    {
        Action<PosixSignal>? end;
        lock (_gate)
        {
            if (_asked is not null) return;
            _asked = signal;
            end = _end;
        }
        end?.Invoke(signal);
    }
}
#endif
