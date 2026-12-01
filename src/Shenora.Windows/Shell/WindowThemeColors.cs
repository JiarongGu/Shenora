namespace Shenora.Windows;

/// <summary>
/// The page's own colours in its <c>SET_THEME</c>, which an <see cref="OptimizedForm"/> wears (mirrored by the client's
/// <c>WindowThemeColors</c>). Each is optional: one the page leaves out keeps the colour the window has.
/// </summary>
internal sealed class WindowThemeColors
{
    /// <summary>The page's background: the window's fill, which shows before the page draws and while it resizes, and
    /// what the caption buttons' fallback colours derive from.</summary>
    public Color? Background { get; init; }

    /// <summary>The window's 1 px edge (Windows 11).</summary>
    public Color? Border { get; init; }
}
