namespace Shenora.Core.Sessions;

/// <summary>
/// The browser under a session is gone, or the session was disposed under the call: its renderer died, or the browser
/// itself closed. Nothing asked of this session is answered any more, and a NEW one works: dispose it, and lease or start
/// another. That is what tells it from the other <see cref="InvalidOperationException"/>s a session throws, such as a
/// refusal by the navigation guard, which the next session would meet again.
/// </summary>
/// <param name="message">What ended, for the host's log.</param>
public sealed class SessionEndedException(string message) : InvalidOperationException(message);
