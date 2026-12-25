using Microsoft.Extensions.Logging;

namespace Shenora.Core.Ipc;

/// <summary>
/// The logger of the dispatcher handling the current logical call, for a module that was given none.
/// <see cref="MessageDispatcher.DispatchAsync"/> sets it. ⚠ Unlike <see cref="IpcRequestScopeAccessor"/> it needs no
/// request id: a module called directly from another's route still belongs to the host whose log this is.
/// </summary>
internal static class DispatchLogger
{
    private static readonly AsyncLocal<ILogger?> Slot = new();

    /// <summary>That logger, or null outside a dispatch.</summary>
    internal static ILogger? Current
    {
        get => Slot.Value;
        set => Slot.Value = value;
    }
}
