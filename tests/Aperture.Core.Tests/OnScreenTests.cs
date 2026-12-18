using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The suite's rule that nothing a test shows is on a monitor or activated (<see cref="OnScreen"/>; review round 46, R F-1
/// and D F-1), and its watch in <see cref="Sta.Run(Action)"/>. None of these shows anything on a monitor or activates a
/// window: a window "on a monitor" or "active" is the watch's own look, given.
/// </summary>
public class OnScreenTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static Window OffScreenWindow() => OnScreen.OffScreen(new Window { Width = 200, Height = 100 });

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    // A popup's window as WPF makes one (review round 47, R R-2): a presentation source that isn't a Window, a WS_POPUP
    // tool window that's never activated, shown without activating it; off screen here.
    private static HwndSource APopupsWindowOffScreen()
    {
        var source = new HwndSource(new HwndSourceParameters("a popup's window")
        {
            PositionX = -20000, PositionY = -20000, Width = 120, Height = 40,
            WindowStyle = unchecked((int)0x80000000),        // WS_POPUP
            ExtendedWindowStyle = 0x08000000 | 0x00000080,   // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
        })
        {
            RootVisual = new Border { Width = 120, Height = 40 },
        };
        ShowWindow(source.Handle, 4); // SW_SHOWNOACTIVATE
        return source;
    }

    private static void ShowsAWindowOffScreen()
    {
        var window = OffScreenWindow();
        try
        {
            window.Show();
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(100));
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ARectangleOffEveryMonitor_IsOnNone_AndOneAtTheOrigin_IsOnTheMainOne()
    {
        Assert.False(OnScreen.OnAMonitor(new OnScreen.Rect(-20000, -20000, -19800, -19900)));
        Assert.True(OnScreen.OnAMonitor(new OnScreen.Rect(0, 0, 10, 10))); // the main monitor's top-left is (0, 0)
    }

    [Fact]
    public void AWindowShownOffScreen_OrMadeOnAMonitorButNeverShown_IsntShown()
    {
        Sta.Run(() =>
        {
            var off = OffScreenWindow();
            var hidden = new Window
            {
                Width = 200, Height = 100, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0,
                ShowActivated = false, ShowInTaskbar = false,
            };
            try
            {
                off.Show();
                var shown = new WindowInteropHelper(off).Handle;
                Assert.True(off.IsVisible);
                Assert.False(OnScreen.Shown(shown));

                var made = new WindowInteropHelper(hidden).EnsureHandle(); // its window made, at (0, 0), and never shown
                Assert.True(OnScreen.OnAMonitor(OnScreen.RectOf(made)), $"made at {OnScreen.RectOf(made)}");
                Assert.False(OnScreen.Shown(made));
            }
            finally
            {
                off.Close();
                hidden.Close();
            }
        });
    }

    [Fact]
    public void TheWatch_SaysAWindowItsLookFindsShown_WhileTheDispatcherRuns()
    {
        Sta.Run(() =>
        {
            var all = OnScreen.Watch(_ => true);
            var none = OnScreen.Watch(_ => false);
            ShowsAWindowOffScreen(); // shown while the dispatcher runs, and closed again before the watches stop
            Assert.StartsWith("showed Window at (", all.Stop(), StringComparison.Ordinal);
            Assert.Null(none.Stop());

            var window = OffScreenWindow();
            try
            {
                var stopped = OnScreen.Watch(_ => true);
                window.Show();
                Assert.StartsWith("showed Window at (", stopped.Stop(), StringComparison.Ordinal); // it looks once more as it stops
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheWatch_SeesAPopupsWindow_NotOnlyWindows()
    {
        // Review round 47, R R-2: every other test of the watch shows a Window, so a watch that looked at Windows only
        // (lens R's R-own-3) passed them all; round 46's case was a popup's.
        Sta.Run(() =>
        {
            var popup = APopupsWindowOffScreen();
            try
            {
                var all = OnScreen.Watch(_ => true);
                Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(100));
                Assert.StartsWith("showed Border at (", all.Stop(), StringComparison.Ordinal);
                Assert.True(IsWindowVisible(popup.Handle));
                Assert.False(OnScreen.Shown(popup.Handle)); // shown, off every monitor
                Assert.Equal(IntPtr.Zero, OnScreen.ActiveWindow());
            }
            finally
            {
                popup.Dispose();
            }
        });
    }

    [Fact]
    public void AWindowShownNotActivated_IsntThisThreadsActiveWindow()
    {
        Sta.Run(() =>
        {
            var window = OffScreenWindow();
            try
            {
                window.Show();
                Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(100));
                Assert.True(window.IsVisible);
                Assert.False(window.IsActive);
                Assert.Equal(IntPtr.Zero, OnScreen.ActiveWindow());
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheWatch_SaysAWindowItsLookFindsActive()
    {
        Sta.Run(() =>
        {
            var window = OffScreenWindow();
            try
            {
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                var active = OnScreen.Watch(_ => false, () => handle);
                var none = OnScreen.Watch(_ => false, () => IntPtr.Zero);
                Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(100));
                Assert.Equal("activated Window", active.Stop());
                Assert.Null(none.Stop());
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheWatch_LooksOnlyAtItsOwnThreadsWindows()
    {
        using var shown = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var other = Task.Run(() => Sta.Run(() =>
        {
            var window = OffScreenWindow();
            try
            {
                window.Show();
                shown.Set();
                Sta.PumpUntil(() => done.IsSet, Wait);
            }
            finally
            {
                window.Close();
            }
        }));
        try
        {
            Sta.Run(() =>
            {
                Assert.True(shown.Wait(Wait));
                var watch = OnScreen.Watch(_ => true);
                Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(100));
                Assert.Null(watch.Stop()); // the other thread's window, shown all the while, isn't this thread's
            });
        }
        finally
        {
            done.Set();
            other.GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void AWindowShownThroughTheHelper_CantBeActivated_AndATestShowingOneWithout_Fails()
    {
        Sta.Run(() =>
        {
            var window = OffScreenWindow();
            try
            {
                window.Show();
                Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(100));
                window.ShowInTaskbar = true; // WPF rewrites the window's styles here; the helper's must survive
                window.ShowInTaskbar = false;
                Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(50));
                Assert.False(OnScreen.Activatable(new WindowInteropHelper(window).Handle));
            }
            finally
            {
                window.Close();
            }
        });

        // Off screen and shown without activating it, as the suite's windows were before the helper: Windows can still
        // activate it (closing the user's own window does), so the test fails.
        var failed = Assert.Throws<Xunit.Sdk.XunitException>(() => Sta.Run(() =>
        {
            var plain = new Window
            {
                Width = 200, Height = 100, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                ShowActivated = false, ShowInTaskbar = false,
            };
            try
            {
                plain.Show();
                Assert.True(OnScreen.Activatable(new WindowInteropHelper(plain).Handle));
                Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(100));
            }
            finally
            {
                plain.Close();
            }
        }));
        Assert.Contains("showed Window, which Windows can activate", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATestThatShowedSomethingOnAMonitor_Fails_AndSaysWhatElseFailed()
    {
        var failed = Assert.Throws<Xunit.Sdk.XunitException>(() => Sta.Run(ShowsAWindowOffScreen, shown: _ => true));
        Assert.Contains("showed Window at (", failed.Message, StringComparison.Ordinal);
        Assert.Null(failed.InnerException);
        var activated = Assert.Throws<Xunit.Sdk.XunitException>(() =>
            Sta.Run(ShowsAWindowOffScreen, shown: _ => false, active: () => (IntPtr)1));
        Assert.Contains("activated a window", activated.Message, StringComparison.Ordinal);

        Sta.Run(ShowsAWindowOffScreen, shown: _ => false);
        Sta.Run(ShowsAWindowOffScreen); // off screen: the suite's own look passes it

        var both = Assert.Throws<Xunit.Sdk.XunitException>(() => Sta.Run(() =>
        {
            ShowsAWindowOffScreen();
            throw new InvalidOperationException("its own failure");
        }, shown: _ => true));
        Assert.Equal("its own failure", both.InnerException?.Message);
    }
}
