using Shenora.Core.Shell;
using Shenora.Windows;
using Shenora.Tests.TestSupport;
using Shenora.Core.Ipc;

namespace Shenora.Tests.WebView2;

/// <summary>
/// Route tests over a real (invisible, handle-created) form. Routes that mutate the form post
/// via BeginInvoke — <c>Application.DoEvents()</c> pumps the queued posts on the test thread.
/// START_DRAG/START_RESIZE never enter the OS move/size loop here (it needs a live interactive window — the sample
/// e2e's subject): they are asserted at the response level, and START_DRAG's decision to hand off through
/// <c>FormCaption.ButtonDown</c>, which answers that the button is up.
/// </summary>
public class WindowCommandModuleTests
{
    private static IpcRequest Request(string type, object? payload = null) =>
        IpcRequests.Create(WindowCommandModule.Module, type, payload: payload);

    private static Form CreateForm()
    {
        var form = new Form();
        _ = form.Handle; // BeginInvoke and Close→FormClosed need a created handle
        return form;
    }

    [Fact]
    public async Task Minimize_posts_to_the_form()
    {
        using var form = CreateForm();
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = form });

        var response = await facade.HandleMessageAsync(Request("MINIMIZE"));
        Application.DoEvents();

        Assert.True(response.Success);
        Assert.Equal(FormWindowState.Minimized, form.WindowState);
    }

    [Fact]
    public async Task Toggle_maximize_defaults_to_window_state()
    {
        using var form = CreateForm();
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = form });

        await facade.HandleMessageAsync(Request("TOGGLE_MAXIMIZE"));
        Application.DoEvents();
        Assert.Equal(FormWindowState.Maximized, form.WindowState);

        await facade.HandleMessageAsync(Request("TOGGLE_MAXIMIZE"));
        Application.DoEvents();
        Assert.Equal(FormWindowState.Normal, form.WindowState);
    }

    [Fact]
    public async Task Toggle_maximize_uses_the_seam_when_provided()
    {
        using var form = CreateForm();
        var toggled = 0;
        var facade = new WindowCommandModule(new WindowCommandOptions
        {
            Window = form,
            ToggleMaximize = () => toggled++,
        });

        await facade.HandleMessageAsync(Request("TOGGLE_MAXIMIZE"));
        Application.DoEvents();

        Assert.Equal(1, toggled);
        Assert.Equal(FormWindowState.Normal, form.WindowState); // the default path was replaced
    }

    [Fact]
    public async Task Is_maximized_reads_the_seam_or_window_state()
    {
        using var form = CreateForm();
        var byState = new WindowCommandModule(new WindowCommandOptions { Window = form });
        var bySeam = new WindowCommandModule(new WindowCommandOptions
        {
            Window = form,
            IsMaximized = () => true, // e.g. OptimizedForm.IsAppMaximized — never in WindowState
        });

        var stateResponse = await byState.HandleMessageAsync(Request("IS_MAXIMIZED"));
        var seamResponse = await bySeam.HandleMessageAsync(Request("IS_MAXIMIZED"));

        Assert.False(IpcJson.SerializeToElement(stateResponse.Data!).GetProperty("maximized").GetBoolean());
        Assert.True(IpcJson.SerializeToElement(seamResponse.Data!).GetProperty("maximized").GetBoolean());
    }

    [Fact]
    public async Task Close_posts_to_the_form()
    {
        using var form = CreateForm();
        var closed = false;
        form.FormClosed += (_, _) => closed = true;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = form });

        await facade.HandleMessageAsync(Request("CLOSE"));
        Application.DoEvents();

        Assert.True(closed);
    }

    [Theory]
    [InlineData("START_DRAG")]
    [InlineData("START_RESIZE")]
    public async Task Drag_and_resize_routes_answer_success(string type)
    {
        using var form = CreateForm();
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = form });

        // DISPATCHED FROM A WORKER THREAD ON PURPOSE — do not "simplify" this to a direct await.
        // The handoff body calls SendMessage(WM_NCLBUTTONDOWN), which enters the OS modal move/size
        // loop and does not return until the loop ends. H4.2 made the dispatcher run a body INLINE
        // when the caller is already on the UI thread (correct: the loop must start while the mouse
        // button is down), and this form's UI thread is the test thread — so awaiting directly ran
        // the modal loop IN THE TEST. It blocked ~17 s in the suite and hung indefinitely when run
        // alone; collection-level parallelism had been masking it in the wall clock since H4.2, and
        // the old "deliberately NOT pumped" comment here had silently become false.
        // From a worker thread the state check passes, InvokeRequired is true, and the body is
        // BeginInvoke'd to a queue this test never pumps — which is what the comment always claimed.
        var response = await Task.Run(() => facade.HandleMessageAsync(Request(type, new { edge = "topLeft" })));

        Assert.True(response.Success);
        Assert.False(form.IsDisposed); // the handoff was queued, never run — no modal loop entered
    }

    /// <summary>Stands in for the primary button's state, which the move loop is started only while down, and counts the
    /// asks; it answers up, so no loop starts.</summary>
    private sealed class ButtonUp : IDisposable
    {
        private readonly Func<bool> _real = FormCaption.ButtonDown;
        public int Asked;

        public ButtonUp() => FormCaption.ButtonDown = () => { Asked++; return false; };

        public void Dispose() => FormCaption.ButtonDown = _real;
    }

    // A real maximize has true restore bounds, so the page's drag goes to the system's loop, which drags the window off
    // its strip and restores it. Only a maximize the system cannot see, the window's own, is refused: the system would
    // drag the maximized size with stale restore bounds.
    [Fact]
    public void A_drag_starts_from_a_real_maximize_and_not_from_a_maximize_the_system_cannot_see() => Sta.Run(() =>
    {
        using var form = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true })
        {
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(0, 0, 800, 600),
            ShowInTaskbar = false,
        };
        _ = form.Handle;
        form.Maximize();
        using var button = new ButtonUp();

        // On the form's thread, as the transport dispatches it: the handoff runs inline.
        Assert.True(new WindowCommandModule(new WindowCommandOptions { Window = form })
            .HandleMessageAsync(Request("START_DRAG")).GetAwaiter().GetResult().Success);
        Assert.Equal(1, button.Asked);

        using var own = new Form { ShowInTaskbar = false };
        _ = own.Handle;
        Assert.True(new WindowCommandModule(new WindowCommandOptions { Window = own, IsMaximized = () => true })
            .HandleMessageAsync(Request("START_DRAG")).GetAwaiter().GetResult().Success);
        using var placed = new AppMaximizedForm { ShowInTaskbar = false };
        _ = placed.Handle;
        Assert.True(new WindowCommandModule(new WindowCommandOptions { Window = placed })
            .HandleMessageAsync(Request("START_DRAG")).GetAwaiter().GetResult().Success);
        Application.DoEvents();
        Assert.Equal(1, button.Asked);
    });

    [Fact]
    public async Task Set_theme_requires_the_seam_and_passes_dark()
    {
        using var form = CreateForm();
        var applied = new List<bool>();
        var without = new WindowCommandModule(new WindowCommandOptions { Window = form });
        var with = new WindowCommandModule(new WindowCommandOptions
        {
            Window = form,
            ApplyTheme = applied.Add,
        });

        var refused = await without.HandleMessageAsync(Request("SET_THEME", new { dark = false }));
        Assert.Equal(IpcErrorCodes.NoRoute, refused.Error!.Code);

        var accepted = await with.HandleMessageAsync(Request("SET_THEME", new { dark = false }));
        Application.DoEvents();
        Assert.True(accepted.Success);
        Assert.Equal([false], applied);
    }

    // The page's theme carries its own colours and an OptimizedForm wears them, with no callback, so an app keeps no copy
    // of the page's palette in C#. The form keeps what the page sent last: a theme with no colours changes light or dark.
    [Fact]
    public void An_optimized_form_wears_the_pages_theme_colours_and_keeps_the_last_it_sent() => Sta.Run(() =>
    {
        using var form = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true, BackColor = Color.Black })
        {
            ShowInTaskbar = false,
        };
        var written = new List<(int Attribute, int Value)>();
        form.DwmWriteSink = (attribute, value) => written.Add((attribute, value));
        _ = form.Handle;
        var module = new WindowCommandModule(new WindowCommandOptions { Window = form });
        IpcResponse Send(object payload)
        {
            var response = module.HandleMessageAsync(Request("SET_THEME", payload)).GetAwaiter().GetResult();
            Application.DoEvents();
            return response;
        }

        written.Clear();
        Assert.True(Send(new { dark = false, colors = new { background = "#f6f7f8", border = "#d1d3d8" } }).Success);
        Assert.Equal(Color.FromArgb(0xf6, 0xf7, 0xf8), form.BackColor);
        Assert.Contains((DWMWA_USE_IMMERSIVE_DARK_MODE, 0), written);
        Assert.Contains((DWMWA_BORDER_COLOR, 0xd8d3d1), written);   // COLORREF, 0x00BBGGRR

        written.Clear();
        Assert.True(Send(new { dark = true }).Success);
        Assert.Equal(Color.FromArgb(0xf6, 0xf7, 0xf8), form.BackColor);
        Assert.Contains((DWMWA_USE_IMMERSIVE_DARK_MODE, 1), written);
        Assert.Contains((DWMWA_BORDER_COLOR, 0xd8d3d1), written);

        var bad = Send(new { dark = true, colors = new { background = "white" } });
        Assert.Equal(IpcErrorCodes.InvalidPayloadValue, bad.Error!.Code);
        Assert.Equal(Color.FromArgb(0xf6, 0xf7, 0xf8), form.BackColor);
    });

    // An app's own theme callback still runs, after the form has taken the page's colours.
    [Fact]
    public void The_theme_callback_runs_after_the_form_has_taken_the_pages_colours() => Sta.Run(() =>
    {
        using var form = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true }) { ShowInTaskbar = false };
        _ = form.Handle;
        Color? backWhenCalled = null;
        var module = new WindowCommandModule(new WindowCommandOptions { Window = form, ApplyTheme = _ => backWhenCalled = form.BackColor });

        module.HandleMessageAsync(Request("SET_THEME", new { dark = true, colors = new { background = "#111316" } })).GetAwaiter().GetResult();
        Application.DoEvents();

        Assert.Equal(Color.FromArgb(0x11, 0x13, 0x16), backWhenCalled);
    });

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_BORDER_COLOR = 34;

    [Fact]
    public async Task Close_splash_requires_the_seam_and_calls_it()
    {
        using var form = CreateForm();
        var closed = 0;
        var without = new WindowCommandModule(new WindowCommandOptions { Window = form });
        var with = new WindowCommandModule(new WindowCommandOptions { Window = form, CloseSplash = () => closed++ });

        var refused = await without.HandleMessageAsync(Request(WindowCommandModule.CloseSplashType));
        Assert.Equal(IpcErrorCodes.NoRoute, refused.Error!.Code);

        var accepted = await with.HandleMessageAsync(Request(WindowCommandModule.CloseSplashType));
        Application.DoEvents();
        Assert.True(accepted.Success);
        Assert.Equal(1, closed);
    }

    // ── SET_CAPTION_BUTTONS (P5.6) ────────────────────────────────────────────────────────────────
    // The page re-sends this on every layout change, so the parser has to be TOTAL: one odd entry
    // must not cost the other buttons their hit-test, since the result is a caption button that
    // silently stops responding.

    [Fact]
    public async Task Caption_buttons_are_refused_until_the_seam_is_wired()
    {
        using var form = CreateForm();
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = form });

        var response = await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTONS",
            new { buttons = new[] { new { kind = "maximize", x = 10, y = 0, width = 30, height = 30 } } }));

        // Same shape as SET_THEME: an optional route is NO_HANDLER until its callback exists.
        Assert.Equal(IpcErrorCodes.NoRoute, response.Error!.Code);
    }

    [Fact]
    public async Task Caption_buttons_reach_the_seam_with_every_kind_mapped()
    {
        using var form = CreateForm();
        IReadOnlyList<CaptionButtonRegion>? received = null;
        var facade = new WindowCommandModule(new WindowCommandOptions
        {
            Window = form,
            CoordinateSpace = form,
            SetCaptionButtons = r => received = r,
        });

        await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTONS", new
        {
            buttons = new[]
            {
                new { kind = "minimize", x = 700, y = 0, width = 30, height = 30 },
                new { kind = "maximize", x = 730, y = 0, width = 30, height = 30 },
                new { kind = "close", x = 760, y = 0, width = 30, height = 30 },
            },
        }));
        Application.DoEvents(); // the seam is invoked through a posted body

        Assert.NotNull(received);
        Assert.Equal(
            [CaptionButtonKind.Minimize, CaptionButtonKind.Maximize, CaptionButtonKind.Close],
            received!.Select(r => r.Kind));
        Assert.Equal(30, received[0].Bounds.Width);
    }

    [Theory]
    [InlineData("MAXIMIZE")]   // case-insensitive: the wire is app-authored text
    [InlineData("Maximize")]
    public async Task Caption_button_kinds_are_case_insensitive(string kind)
    {
        using var form = CreateForm();
        IReadOnlyList<CaptionButtonRegion>? received = null;
        var facade = new WindowCommandModule(new WindowCommandOptions
        {
            Window = form,
            CoordinateSpace = form,
            SetCaptionButtons = r => received = r,
        });

        await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTONS",
            new { buttons = new[] { new { kind, x = 1, y = 2, width = 30, height = 30 } } }));
        Application.DoEvents();

        Assert.Equal(CaptionButtonKind.Maximize, Assert.Single(received!).Kind);
    }

    [Fact]
    public async Task A_bad_entry_is_skipped_without_costing_the_others_their_hit_test()
    {
        using var form = CreateForm();
        IReadOnlyList<CaptionButtonRegion>? received = null;
        var facade = new WindowCommandModule(new WindowCommandOptions
        {
            Window = form,
            CoordinateSpace = form,
            SetCaptionButtons = r => received = r,
        });

        await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTONS", new
        {
            buttons = new object[]
            {
                new { kind = "telepathy", x = 0, y = 0, width = 30, height = 30 },  // unknown kind
                new { kind = "maximize", x = 730, y = 0, width = 0, height = 30 },   // zero size
                new { kind = "close", x = 760, y = 0, width = 30, height = 30 },     // fine
            },
        }));
        Application.DoEvents();

        // Rejecting the whole batch over one odd entry would drop the good button's hit-test as
        // collateral — and a caption button that stops responding is invisible until someone clicks.
        Assert.Equal(CaptionButtonKind.Close, Assert.Single(received!).Kind);
    }

    [Fact]
    public async Task An_empty_or_missing_button_list_clears_rather_than_failing()
    {
        using var form = CreateForm();
        IReadOnlyList<CaptionButtonRegion>? received = null;
        var facade = new WindowCommandModule(new WindowCommandOptions
        {
            Window = form,
            CoordinateSpace = form,
            SetCaptionButtons = r => received = r,
        });

        var response = await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTONS", new { buttons = Array.Empty<object>() }));
        Application.DoEvents();

        // Clearing is a legitimate instruction — a page that hides its title bar must be able to
        // hand every pixel back.
        Assert.True(response.Success);
        Assert.Empty(received!);
    }

    [Fact]
    public async Task Unknown_types_answer_structured_no_route()
    {
        using var form = CreateForm();
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = form });

        var response = await facade.HandleMessageAsync(Request("NOPE"));

        Assert.False(response.Success);
        Assert.Equal(IpcErrorCodes.NoRoute, response.Error!.Code);
        Assert.Equal(WindowCommandModule.Module, response.Error.Parameters!["module"]);
    }

    // The module is mapped once, for the main window, so a page in any other (a SecondaryWindows window's) must
    // command its own: before, its close button closed the app's main window.
    [Fact]
    public async Task A_page_in_another_window_commands_its_own_window()
    {
        using var main = CreateForm();
        using var other = CreateForm();
        var page = new Control();
        other.Controls.Add(page);
        bool mainClosed = false, otherClosed = false;
        main.FormClosed += (_, _) => mainClosed = true;
        other.FormClosed += (_, _) => otherClosed = true;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main });

        using (PageSender.Enter(page)) await facade.HandleMessageAsync(Request("MINIMIZE"));
        Application.DoEvents();
        Assert.Equal(FormWindowState.Minimized, other.WindowState);
        Assert.Equal(FormWindowState.Normal, main.WindowState);

        using (PageSender.Enter(page)) await facade.HandleMessageAsync(Request("CLOSE"));
        Application.DoEvents();
        Assert.True(otherClosed);
        Assert.False(mainClosed);
    }

    // A request still in flight as its window closes: its page is out of the window by then, and it must not fall
    // back to the main one.
    [Fact]
    public async Task A_page_whose_window_is_gone_commands_nothing()
    {
        using var main = CreateForm();
        var mainClosed = false;
        main.FormClosed += (_, _) => mainClosed = true;
        var page = new Control();
        page.Dispose();
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main, IsMaximized = () => true });

        IpcResponse close, maximized;
        using (PageSender.Enter(page))
        {
            close = await facade.HandleMessageAsync(Request("CLOSE"));
            maximized = await facade.HandleMessageAsync(Request("IS_MAXIMIZED"));
        }
        Application.DoEvents();

        Assert.True(close.Success);
        Assert.False(mainClosed);
        Assert.False(IpcJson.SerializeToElement(maximized.Data!).GetProperty("maximized").GetBoolean());
    }

    [Fact]
    public async Task A_page_whose_window_is_gone_still_has_no_route_for_what_it_never_had()
    {
        using var main = CreateForm();
        var page = new Control();
        page.Dispose();
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main, ApplyTheme = _ => { } });

        IpcResponse theme, unknown;
        using (PageSender.Enter(page))
        {
            theme = await facade.HandleMessageAsync(Request("SET_THEME", new { dark = true }));
            unknown = await facade.HandleMessageAsync(Request("NOPE"));
        }

        Assert.Equal(IpcErrorCodes.NoRoute, theme.Error!.Code);
        Assert.Equal(IpcErrorCodes.NoRoute, unknown.Error!.Code);
    }

    // Held weakly, so work a page started does not keep it alive; once collected, that page is gone, not "no page".
    [Fact]
    public async Task A_page_whose_control_was_collected_commands_nothing()
    {
        using var main = CreateForm();
        var mainClosed = false;
        main.FormClosed += (_, _) => mainClosed = true;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main });

        var scope = EnterAsACollectablePage();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        IpcResponse close;
        using (scope) close = await facade.HandleMessageAsync(Request("CLOSE"));
        Application.DoEvents();

        Assert.True(close.Success);
        Assert.False(mainClosed);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static PageSender.Scope EnterAsACollectablePage() => PageSender.Enter(new Control());

    // An MDI child or a TopLevel = false panel is inside the main window: its page commands the main window, with the
    // options' callbacks, not the embedded form.
    [Fact]
    public async Task A_page_in_a_form_embedded_in_the_main_one_commands_the_main_window()
    {
        using var main = CreateForm();
        var embedded = new Form { TopLevel = false };
        main.Controls.Add(embedded);
        var page = new Control();
        embedded.Controls.Add(page);
        var toggled = 0;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main, ToggleMaximize = () => toggled++ });

        using (PageSender.Enter(page)) await facade.HandleMessageAsync(Request("TOGGLE_MAXIMIZE"));
        Application.DoEvents();

        Assert.Equal(1, toggled);
        Assert.Equal(FormWindowState.Normal, embedded.WindowState);
    }

    [Fact]
    public async Task A_page_in_an_MDI_child_commands_the_MDI_parent()
    {
        using var main = CreateForm();
        main.IsMdiContainer = true;
        var child = new Form { MdiParent = main };
        var page = new Control();
        child.Controls.Add(page);
        var toggled = 0;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main, ToggleMaximize = () => toggled++ });

        using (PageSender.Enter(page)) await facade.HandleMessageAsync(Request("TOGGLE_MAXIMIZE"));
        Application.DoEvents();

        Assert.Equal(1, toggled);
    }

    private sealed class AppMaximizedForm : Form, IAppMaximizable
    {
        public WindowPlacement AppPlacement => WindowPlacement.Maximized;
        public Rectangle AppRestoreBounds => Bounds;
    }

    [Fact]
    public async Task Another_window_that_maximizes_itself_is_read_by_its_placement()
    {
        using var main = CreateForm();
        using var other = new AppMaximizedForm();
        _ = other.Handle;
        var page = new Control();
        other.Controls.Add(page);
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main });

        IpcResponse maximized;
        using (PageSender.Enter(page)) maximized = await facade.HandleMessageAsync(Request("IS_MAXIMIZED"));

        Assert.True(IpcJson.SerializeToElement(maximized.Data!).GetProperty("maximized").GetBoolean());
    }

    // Two pages in the main window: each one's rectangles are its own, whatever the options' coordinate space.
    [Fact]
    public async Task A_page_in_the_main_window_is_read_against_its_own_control()
    {
        using var main = CreateForm();
        var first = new Control { Bounds = new Rectangle(0, 0, 100, 100) };
        var second = new Control { Bounds = new Rectangle(120, 60, 200, 200) };
        main.Controls.Add(first);
        main.Controls.Add(second);
        _ = first.Handle;
        _ = second.Handle;
        IReadOnlyList<CaptionButtonRegion>? received = null;
        var facade = new WindowCommandModule(new WindowCommandOptions
        {
            Window = main,
            CoordinateSpace = first,
            SetCaptionButtons = regions => received = regions,
        });

        using (PageSender.Enter(second))
            await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTONS",
                new { buttons = new[] { new { kind = "close", x = 10, y = 0, width = 30, height = 30 } } }));
        Application.DoEvents();

        var scale = DpiHelper.ScaleFromDeviceDpi(second.DeviceDpi);
        var expected = main.PointToClient(second.PointToScreen(new Point((int)Math.Round(10 * scale), 0)));
        Assert.Equal(expected, Assert.Single(received!).Bounds.Location);
    }

    [Fact]
    public async Task A_page_in_the_options_window_gets_the_options_callbacks()
    {
        using var main = CreateForm();
        var page = new Control();
        main.Controls.Add(page);
        var toggled = 0;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main, ToggleMaximize = () => toggled++ });

        using (PageSender.Enter(page)) await facade.HandleMessageAsync(Request("TOGGLE_MAXIMIZE"));
        Application.DoEvents();

        Assert.Equal(1, toggled);
    }

    [Fact]
    public async Task Another_windows_theme_has_no_route_and_never_reaches_the_options_callback()
    {
        using var main = CreateForm();
        using var other = CreateForm();
        var page = new Control();
        other.Controls.Add(page);
        bool? applied = null;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main, ApplyTheme = dark => applied = dark });

        IpcResponse response;
        using (PageSender.Enter(page)) response = await facade.HandleMessageAsync(Request("SET_THEME", new { dark = false }));
        Application.DoEvents();

        Assert.Equal(IpcErrorCodes.NoRoute, response.Error!.Code);
        Assert.Null(applied);
    }

    // An OptimizedForm elsewhere wears its own page's theme; the options' callback is still the main window's alone.
    [Fact]
    public void Another_optimized_form_wears_its_pages_theme_without_the_options_callback() => Sta.Run(() =>
    {
        using var main = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true }) { ShowInTaskbar = false };
        using var other = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true }) { ShowInTaskbar = false };
        var page = new Control();
        other.Controls.Add(page);
        _ = main.Handle;
        _ = other.Handle;
        bool? applied = null;
        var module = new WindowCommandModule(new WindowCommandOptions { Window = main, ApplyTheme = dark => applied = dark });

        IpcResponse response;
        using (PageSender.Enter(page))
            response = module.HandleMessageAsync(Request("SET_THEME", new { dark = true, colors = new { background = "#202124" } }))
                .GetAwaiter().GetResult();
        Application.DoEvents();

        Assert.True(response.Success);
        Assert.Equal(Color.FromArgb(0x20, 0x21, 0x24), other.BackColor);
        Assert.NotEqual(Color.FromArgb(0x20, 0x21, 0x24), main.BackColor);
        Assert.Null(applied);
    });

    [Fact]
    public async Task An_optimized_form_elsewhere_maximizes_and_takes_caption_buttons_through_its_own_members()
    {
        using var main = CreateForm();
        using var other = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true })
        {
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(0, 0, 800, 600),
            ShowInTaskbar = false,
        };
        // The page does not fill its window, so its CSS px must be read against the page, not the form.
        var page = new Control { Bounds = new Rectangle(100, 50, 600, 400) };
        other.Controls.Add(page);
        _ = other.Handle;
        _ = page.Handle;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = main });

        IpcResponse captions;
        using (PageSender.Enter(page))
            captions = await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTONS",
                new { buttons = new[] { new { kind = "close", x = 10, y = 0, width = 30, height = 30 } } }));
        Application.DoEvents();

        Assert.True(captions.Success);
        var scale = DpiHelper.ScaleFromDeviceDpi(page.DeviceDpi);
        var centre = other.PointToScreen(new Point(100 + (int)(25 * scale), 50 + (int)(15 * scale)));
        Assert.Equal(20 /* HTCLOSE */, (int)SendMessage(other.Handle, 0x0084 /* WM_NCHITTEST */, IntPtr.Zero,
            (IntPtr)(((centre.Y & 0xFFFF) << 16) | (centre.X & 0xFFFF))));

        IpcResponse maximized;
        using (PageSender.Enter(page))
        {
            await facade.HandleMessageAsync(Request("TOGGLE_MAXIMIZE"));
            Application.DoEvents();
            maximized = await facade.HandleMessageAsync(Request("IS_MAXIMIZED"));
        }

        // The window the page is in, not the main one.
        Assert.Equal(WindowPlacement.Maximized, other.AppPlacement);
        Assert.Equal(FormWindowState.Maximized, other.WindowState);
        Assert.True(IpcJson.SerializeToElement(maximized.Data!).GetProperty("maximized").GetBoolean());
        Assert.Equal(FormWindowState.Normal, main.WindowState);
        other.SetCaptionButtons(null);
    }

    // The page colours the buttons the window paints; a window that does not paint them has no route for it.
    [Fact]
    public async Task Caption_button_colours_reach_a_window_that_paints_its_buttons()
    {
        using var form = new OptimizedForm(new OptimizedFormOptions { FramelessChrome = true, NativeCaptionButtons = true })
        {
            ShowInTaskbar = false,
        };
        _ = form.Handle;
        var facade = new WindowCommandModule(new WindowCommandOptions { Window = form });
        var colors = new
        {
            surface = "#305080", hover = "#ffffff22", pressed = "#fff1", glyph = "#fff",
            closeHover = "#c42b1c", closePressed = "#c42b1ce6", inactiveGlyph = "#ffffff5a",
        };

        Assert.True((await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTON_COLORS", new { colors }))).Success);
        Application.DoEvents();
        var set = Assert.IsType<CaptionButtonColors>(form.CaptionButtonColors);
        Assert.Equal(Color.FromArgb(255, 0x30, 0x50, 0x80), set.Surface);
        Assert.Equal(Color.FromArgb(0x11, 255, 255, 255), set.Pressed);
        Assert.Equal(Color.FromArgb(0x5A, 255, 255, 255), set.InactiveGlyph);
        Assert.Null(set.CloseGlyphHot);

        var bad = await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTON_COLORS", new { colors = colors with { glyph = "white" } }));
        Assert.Equal(IpcErrorCodes.InvalidPayloadValue, bad.Error!.Code);

        Assert.True((await facade.HandleMessageAsync(Request("SET_CAPTION_BUTTON_COLORS"))).Success);
        Application.DoEvents();
        Assert.Null(form.CaptionButtonColors);   // back to the fallback

        using var plain = CreateForm();
        var none = await new WindowCommandModule(new WindowCommandOptions { Window = plain })
            .HandleMessageAsync(Request("SET_CAPTION_BUTTON_COLORS", new { colors }));
        Assert.Equal(IpcErrorCodes.NoRoute, none.Error!.Code);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
