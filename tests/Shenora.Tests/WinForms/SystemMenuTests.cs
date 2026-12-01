using Shenora.Core.Shell;
using System.Runtime.InteropServices;
using Shenora.Chromium;
using Shenora.Core.Ipc;
using Shenora.Tests.TestSupport;
using Shenora.Windows;

namespace Shenora.Tests.WinForms;

/// <summary>
/// The window's system menu, as a page's caption opens it (<c>SHOW_SYSTEM_MENU</c>, a <c>ChromiumView</c>'s drag area)
/// and as the system opens it itself (Alt+Space, the taskbar). The menu is a modal loop that waits for a person, so the
/// system's <c>TrackPopupMenu</c> is replaced: the fake reads the items as the menu would open with them, and picks.
/// Whether the real menu opens is the WinForms probe's to measure.
/// </summary>
public class SystemMenuTests
{
    private const int SC_SIZE = 0xF000, SC_MOVE = 0xF010, SC_MINIMIZE = 0xF020, SC_MAXIMIZE = 0xF030, SC_CLOSE = 0xF060,
        SC_RESTORE = 0xF120;
    private const int WS_SYSMENU = 0x00080000, GWL_STYLE = -16;
    private const uint MF_BYCOMMAND = 0, MF_GRAYED = 1, MF_DISABLED = 2;

    /// <summary>Replaces the system's menu for one test, and records each time it would have opened.</summary>
    private sealed class FakeMenu : IDisposable
    {
        private readonly Func<nint, Point, nint, int> _real = FormCaption.TrackMenu;
        public readonly List<(Dictionary<int, bool> Items, Point At, nint Window)> Opened = [];

        public FakeMenu(int choose = 0) =>
            FormCaption.TrackMenu = (menu, at, window) => { Opened.Add((Items(menu), at, window)); return choose; };

        public void Dispose() => FormCaption.TrackMenu = _real;
    }

    [Fact]
    public void A_frameless_window_has_a_system_menu_for_Alt_Space_and_the_taskbar() => Sta.Run(() =>
    {
        using var form = Frameless();

        Assert.NotEqual(0, GetWindowLong(form.Handle, GWL_STYLE) & WS_SYSMENU);
        Assert.NotEqual(0, GetSystemMenu(form.Handle, false));
    });

    /// <summary>A window that maximizes its own way, as an app's own frameless form may: Normal to the system.</summary>
    private sealed class OwnMaximizeForm : Form, IAppMaximizable
    {
        // Hidden from the designer: WFO1000 reads a settable public property on a Form as designer state.
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public WindowPlacement AppPlacement { get; set; }

        public Rectangle AppRestoreBounds => Rectangle.Empty;

        public readonly List<int> Commands = [];

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0112) Commands.Add((int)m.WParam & 0xFFF0);   // WM_SYSCOMMAND
            base.WndProc(ref m);
        }
    }

    // Such a window looks Normal to the system, which would offer Maximize, Move and Size.
    [Fact]
    public void A_window_maximized_its_own_way_offers_restore_and_not_move_size_or_maximize() => Sta.Run(() =>
    {
        using var form = new OwnMaximizeForm { ShowInTaskbar = false, AppPlacement = WindowPlacement.Maximized };
        _ = form.Handle;
        Assert.Equal(FormWindowState.Normal, form.WindowState);   // the system's view of it
        using var fake = new FakeMenu(choose: SC_RESTORE);

        Assert.True(FormCaption.ShowSystemMenu(form, new Point(40, 20)));

        var (items, at, window) = Assert.Single(fake.Opened);
        Assert.Equal(form.Handle, window);
        Assert.Equal(new Point(40, 20), at);
        Assert.True(items[SC_RESTORE]);
        Assert.False(items[SC_MOVE]);
        Assert.False(items[SC_SIZE]);
        Assert.False(items[SC_MAXIMIZE]);
        Assert.True(items[SC_MINIMIZE]);
        Assert.True(items[SC_CLOSE]);

        // The choice reaches the window after the menu has closed.
        Assert.Empty(form.Commands);
        Application.DoEvents();
        Assert.Equal([SC_RESTORE], form.Commands);
    });

    // A frameless OptimizedForm maximizes the system's way, so the system's own items are right for it.
    [Fact]
    public void A_maximized_frameless_window_offers_what_the_system_offers_a_maximized_window() => Sta.Run(() =>
    {
        using var form = Frameless();
        form.ToggleMaximize();
        Assert.Equal(FormWindowState.Maximized, form.WindowState);
        using var fake = new FakeMenu();

        Assert.True(FormCaption.ShowSystemMenu(form, Point.Empty));

        var items = Assert.Single(fake.Opened).Items;
        Assert.True(items[SC_RESTORE]);
        Assert.False(items[SC_MAXIMIZE]);
        Assert.False(items[SC_MOVE]);
    });

    [Fact]
    public void A_restored_window_offers_move_size_minimize_and_maximize() => Sta.Run(() =>
    {
        using var form = new Form { ShowInTaskbar = false };
        _ = form.Handle;
        using var fake = new FakeMenu();

        Assert.True(FormCaption.ShowSystemMenu(form, Point.Empty));

        var items = Assert.Single(fake.Opened).Items;
        Assert.False(items[SC_RESTORE]);
        Assert.True(items[SC_MOVE]);
        Assert.True(items[SC_SIZE]);
        Assert.True(items[SC_MINIMIZE]);
        Assert.True(items[SC_MAXIMIZE]);
        Application.DoEvents();
        Assert.False(form.IsDisposed);   // nothing chosen, nothing done
    });

    // A form with no ControlBox has no system menu to show.
    [Fact]
    public void A_window_without_a_system_menu_shows_none() => Sta.Run(() =>
    {
        using var form = new Form { ControlBox = false, ShowInTaskbar = false };
        _ = form.Handle;
        using var fake = new FakeMenu();

        Assert.Equal(0, GetWindowLong(form.Handle, GWL_STYLE) & WS_SYSMENU);
        Assert.False(FormCaption.ShowSystemMenu(form, Point.Empty));
        Assert.Empty(fake.Opened);
    });

    // Queued, where the drag's handoff runs inline: the menu is a modal loop, and the route answers before it opens.
    [Fact]
    public void SHOW_SYSTEM_MENU_answers_first_and_opens_the_senders_window_menu() => Sta.Run(() =>
    {
        using var main = new Form { ShowInTaskbar = false };
        using var other = new Form { ShowInTaskbar = false };
        var page = new Control();
        other.Controls.Add(page);
        _ = main.Handle;
        _ = other.Handle;
        var module = new WindowCommandModule(new WindowCommandOptions { Window = main });
        using var fake = new FakeMenu();

        var response = module.HandleMessageAsync(Request()).GetAwaiter().GetResult();
        Assert.True(response.Success);
        Assert.Empty(fake.Opened);   // not inline
        Application.DoEvents();
        Assert.Equal(main.Handle, Assert.Single(fake.Opened).Window);

        using (PageSender.Enter(page)) Assert.True(module.HandleMessageAsync(Request()).GetAwaiter().GetResult().Success);
        Application.DoEvents();
        Assert.Equal(other.Handle, fake.Opened[^1].Window);

        // A page whose window has gone opens nothing.
        var gone = new Control();
        gone.Dispose();
        using (PageSender.Enter(gone)) Assert.True(module.HandleMessageAsync(Request()).GetAwaiter().GetResult().Success);
        Application.DoEvents();
        Assert.Equal(2, fake.Opened.Count);
    });

    [Fact]
    public void A_ChromiumView_drag_areas_right_click_opens_its_forms_menu_where_it_was_released() => Sta.Run(() =>
    {
        using var form = new Form { ShowInTaskbar = false };
        var view = new ChromiumView(new ChromiumEngine(new ChromiumEngineOptions())) { Dock = DockStyle.Fill };
        form.Controls.Add(view);
        _ = form.Handle;
        _ = view.Handle;
        using var fake = new FakeMenu();

        view.BrowserOptions().DragAreaPressed!(new ChromiumDragAreaPress(ChromiumDragAreaAction.ShowSystemMenu, new Point(30, 12)));

        var (_, at, window) = Assert.Single(fake.Opened);
        Assert.Equal(form.Handle, window);
        Assert.Equal(new Point(30, 12), at);
    });

    /// <summary>
    /// Records each keyboard <c>SC_KEYMENU</c> that reaches the system's default handling, and stops it there: on an
    /// active window the system's own is a modal menu loop.
    /// </summary>
    private sealed class KeyMenuForm(bool frameless) : OptimizedForm(new OptimizedFormOptions { FramelessChrome = frameless })
    {
        public readonly List<nint> KeyMenus = [];

        protected override void DefWndProc(ref Message m)
        {
            if (m.Msg == WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == SC_KEYMENU)
            {
                KeyMenus.Add(m.LParam);
                return;
            }
            base.DefWndProc(ref m);
        }
    }

    // A lone Alt (or F10) asks for a menu bar. A frameless window shows none, and the system's answer, on an active
    // window, was menu mode on an invisible system menu that took the next key from the page. Alt+Space still opens the menu,
    // and a framed window, whose caption shows the system's cue, keeps the system's answer. Whether the menu loop runs is
    // measured on an active window in the WinForms probe: an inactive one never enters it.
    [Fact]
    public void A_frameless_window_answers_a_lone_Alt_itself_and_leaves_Alt_Space_to_the_system() => Sta.Run(() =>
    {
        using var frameless = new KeyMenuForm(frameless: true) { ShowInTaskbar = false };
        using var framed = new KeyMenuForm(frameless: false) { ShowInTaskbar = false };
        _ = frameless.Handle;
        _ = framed.Handle;

        foreach (var form in new[] { frameless, framed })
        {
            SendMessage(form.Handle, WM_SYSCOMMAND, SC_KEYMENU, 0);
            SendMessage(form.Handle, WM_SYSCOMMAND, SC_KEYMENU, ' ');
        }

        Assert.Equal([(nint)' '], frameless.KeyMenus);
        Assert.Equal([0, (nint)' '], framed.KeyMenus);
    });

    // A menu strip is what a lone Alt is for, and WinForms activates the form's MainMenuStrip, or else the first MenuStrip
    // among its controls: the frameless chrome leaves the key to it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_frameless_window_with_a_menu_strip_leaves_a_lone_Alt_to_WinForms(bool main) => Sta.Run(() =>
    {
        using var form = new KeyMenuForm(frameless: true) { ShowInTaskbar = false };
        var panel = new Panel();
        var strip = new MenuStrip();
        strip.Items.Add("File");
        panel.Controls.Add(strip);
        form.Controls.Add(panel);
        if (main) form.MainMenuStrip = strip;
        _ = form.Handle;

        SendMessage(form.Handle, WM_SYSCOMMAND, SC_KEYMENU, 0);

        Assert.True(strip.Items[0].Selected || form.KeyMenus.Contains(0),
            $"the lone Alt reached neither the strip nor the system (selected: {strip.Items[0].Selected}, system: [{string.Join(", ", form.KeyMenus)}])");
    });

    private const int WM_SYSCOMMAND = 0x0112, SC_KEYMENU = 0xF100;

    private static OptimizedForm Frameless()
    {
        var form = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true })
        {
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(0, 0, 800, 600),
            ShowInTaskbar = false,
        };
        _ = form.Handle;
        return form;
    }

    private static IpcRequest Request() => IpcRequests.Create(WindowCommandModule.Module, WindowCommandModule.ShowSystemMenuType);

    private static Dictionary<int, bool> Items(nint menu)
    {
        var items = new Dictionary<int, bool>();
        foreach (var command in new[] { SC_RESTORE, SC_MOVE, SC_SIZE, SC_MINIMIZE, SC_MAXIMIZE, SC_CLOSE })
        {
            var state = GetMenuState(menu, (uint)command, MF_BYCOMMAND);
            Assert.True(state != uint.MaxValue, $"the system menu has no item 0x{command:X}");
            items[command] = (state & (MF_GRAYED | MF_DISABLED)) == 0;
        }
        return items;
    }

    [DllImport("user32")] private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32")] private static extern nint GetSystemMenu(nint hwnd, bool revert);
    [DllImport("user32")] private static extern uint GetMenuState(nint menu, uint item, uint flags);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
}
