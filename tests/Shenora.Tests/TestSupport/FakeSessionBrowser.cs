using Shenora.Core.Sessions;

namespace Shenora.Tests.TestSupport;

/// <summary>
/// A session browser with no engine behind it (D91): the sessions' own accounting and rules, proven without a browser
/// process. It records what was asked of it; a navigation completes at once, successfully, unless told otherwise.
/// </summary>
internal sealed class FakeSessionBrowser : ISessionBrowser
{
    public List<string> Navigations { get; } = [];
    public bool IsClosed { get; private set; }

    /// <summary>What the host was asked to make this browser with, when a <see cref="FakeSessionHost"/> made it.</summary>
    public SessionBrowserDefinition? Definition { get; init; }

    /// <summary>The page asks for a window, as <c>window.open</c> does: true when the session's policy allows it.</summary>
    public bool OpenWindow(string uri) =>
        SessionPolicy.Decide(Definition?.Options.OnWindowRequest, new SessionWindowRequest(uri, UserInitiated: false)).Allow;

    /// <summary>False: a navigation never completes, as a renderer that stopped answering.</summary>
    public bool CompletesNavigations { get; set; } = true;

    public string Source { get; set; } = string.Empty;

    public event Action<SessionNavigationResult>? NavigationCompleted;

    public event Action? DocumentStarted;

    /// <summary>The server answers: the page begins to arrive, on the UI thread, as a shell reports it.</summary>
    public void Arrive() => DocumentStarted?.Invoke();

    public Func<string, bool>? CancelNavigation { get; set; }

    public bool CancelDownloads { get; set; }

    public void Navigate(string url)
    {
        Navigations.Add(url);
        if (CancelNavigation?.Invoke(url) == true) return;
        Source = url;
        if (CompletesNavigations) NavigationCompleted?.Invoke(new SessionNavigationResult(url, true, "Unknown"));
    }

    /// <summary>What a script answers; null answers <c>null</c> at once.</summary>
    public Func<string, Task<string?>>? Script { get; set; }

    public Task<string?> ExecuteScriptAsync(string javaScript) => Script?.Invoke(javaScript) ?? Task.FromResult<string?>("null");

    /// <summary>What a DevTools call answers; null answers <c>{}</c> at once.</summary>
    public Func<string, Task<string>>? DevTools { get; set; }

    public Task<string> CallDevToolsAsync(string method, string parametersJson) => DevTools?.Invoke(method) ?? Task.FromResult("{}");

    private readonly List<(string Name, Action<string> Handler)> _devToolsEvents = [];

    public IDisposable OnDevToolsEvent(string eventName, Action<string> onEvent)
    {
        var entry = (eventName, onEvent);
        _devToolsEvents.Add(entry);
        return new Subscription(() => _devToolsEvents.Remove(entry));
    }

    /// <summary>The browser raises a DevTools event, as Chromium does for a screencast frame. On the UI thread.</summary>
    public void RaiseDevToolsEvent(string eventName, string parametersJson)
    {
        foreach (var (name, handler) in _devToolsEvents.ToArray())
            if (name == eventName) handler(parametersJson);
    }

    public Task<IReadOnlyList<SessionCookie>> GetCookiesAsync(string origin) =>
        Task.FromResult<IReadOnlyList<SessionCookie>>([]);

    public void Focus() { }

    public void Close() => IsClosed = true;

    private sealed class Subscription(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}
