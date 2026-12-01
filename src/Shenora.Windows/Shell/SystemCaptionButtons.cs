using System.Runtime.InteropServices;

namespace Shenora.Windows;

/// <summary>
/// The caption buttons the system would give a window: what an <see cref="OptimizedForm"/> that paints its own holds
/// until the page reports where it drew them.
/// </summary>
internal static class SystemCaptionButtons
{
    private const int DWMWA_CAPTION_BUTTON_BOUNDS = 5;
    private const int SM_CXSIZE = 30, SM_CYCAPTION = 4, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;

    /// <summary>The cluster's size, in the window's physical px: see <see cref="Cluster(Rectangle?, int)"/>.</summary>
    public static Size Cluster(nint hwnd, int dpi) =>
        Cluster(DwmGetWindowAttribute(hwnd, DWMWA_CAPTION_BUTTON_BOUNDS, out var r, Marshal.SizeOf<RECT>()) == 0
            ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)
            : null, dpi);

    /// <summary>
    /// The bounds the system reports for the window's caption buttons (DWM's, which follow its theme and DPI), when they
    /// can be read: DWM leaves them undefined for a window that is minimized or not shown. Otherwise three buttons of the
    /// system's caption metrics at <paramref name="dpi"/>, a framed title bar's height.
    /// </summary>
    public static Size Cluster(Rectangle? reported, int dpi)
    {
        // Three buttons side by side are wider than tall; anything else was not a reading.
        if (reported is { Width: > 0, Height: > 0 } bounds && bounds.Height < bounds.Width) return bounds.Size;
        var d = (uint)(dpi > 0 ? dpi : 96);
        return new Size(3 * GetSystemMetricsForDpi(SM_CXSIZE, d),
            GetSystemMetricsForDpi(SM_CYCAPTION, d) + GetSystemMetricsForDpi(SM_CYSIZEFRAME, d) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, d));
    }

    /// <summary>
    /// Minimize, maximize and close, a third of <paramref name="cluster"/> each, at the top right of a client
    /// <paramref name="clientWidth"/> wide; none when the cluster leaves no room beside it.
    /// </summary>
    public static CaptionButtonRegion[] Layout(Size cluster, int clientWidth)
    {
        if (cluster.Width <= 0 || cluster.Height <= 0 || cluster.Width >= clientWidth) return [];
        var left = clientWidth - cluster.Width;
        var third = cluster.Width / 3;
        return
        [
            new(CaptionButtonKind.Minimize, new Rectangle(left, 0, third, cluster.Height)),
            new(CaptionButtonKind.Maximize, new Rectangle(left + third, 0, third, cluster.Height)),
            new(CaptionButtonKind.Close, new Rectangle(left + 2 * third, 0, cluster.Width - 2 * third, cluster.Height)),
        ];
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out RECT value, int size);
    [DllImport("user32")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
