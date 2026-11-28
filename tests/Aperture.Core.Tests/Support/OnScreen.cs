using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// The suite's rule for what its tests show (windows, dialogs, popups): nothing on a monitor, so nothing flashes up over
/// the user's work or takes a click meant for it; and nothing activated, so nothing takes the keyboard from what the user
/// is typing in. <see cref="Sta.Run(Action)"/> watches every STA test with <see cref="Watch"/> and fails one seen to break
/// either (review round 46: the tag picks' popup, which WPF keeps on the screen whatever its window's place, flashed up
/// topmost on this PC's left monitor 3–4 times a run, R F-1 / D F-1; and the toolbar tests' window, activated, held the
/// keyboard for up to 51 s, D F-1: Keyboard.ClearFocus activated it, the watch's first run). Activated is the thread's own
/// active window, set whether or not Windows then lets it take the keyboard (that depends on how long the user has been
/// idle). Seen means while the test's dispatcher runs (every 10 ms) and as the test ends: a window shown and closed again,
/// or activated and let go, with no pumping between, isn't seen (review round 47, R R-1). Every test that shows a window
/// pumps while it's up.
/// </summary>
public static class OnScreen
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;

        public Rect(int left, int top, int right, int bottom) => (Left, Top, Right, Bottom) = (left, top, right, bottom);

        public override readonly string ToString() => $"({Left}, {Top})–({Right}, {Bottom})";
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Rect rect, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();

    private const uint MonitorDefaultToNull = 0;

    /// <summary>Whether any of the rectangle (screen pixels) is on a monitor.</summary>
    public static bool OnAMonitor(Rect rect) => MonitorFromRect(ref rect, MonitorDefaultToNull) != IntPtr.Zero;

    /// <summary>Whether the window is shown, and on a monitor.</summary>
    public static bool Shown(IntPtr hwnd) => IsWindowVisible(hwnd) && GetWindowRect(hwnd, out var rect) && OnAMonitor(rect);

    /// <summary>This thread's active window (its own, whether or not it has the keyboard), or none.</summary>
    public static IntPtr ActiveWindow() => GetActiveWindow();

    /// <summary>Where the window is (screen pixels).</summary>
    public static Rect RectOf(IntPtr hwnd)
    {
        GetWindowRect(hwnd, out var rect);
        return rect;
    }

    /// <summary>
    /// Watches this thread's windows (its presentation sources: windows, dialogs, popups) while its dispatcher runs, every
    /// 10 ms, and once more at <see cref="Watcher.Stop"/>. <paramref name="shown"/> says whether a window is shown on a monitor, and
    /// <paramref name="active"/> which of this thread's windows is active (tests of the watch give their own); unset,
    /// <see cref="Shown"/> and <see cref="ActiveWindow"/>.
    /// </summary>
    public static Watcher Watch(Func<IntPtr, bool>? shown = null, Func<IntPtr>? active = null) =>
        new(shown ?? Shown, active ?? ActiveWindow);

    public sealed class Watcher
    {
        private readonly Func<IntPtr, bool> _shown;
        private readonly Func<IntPtr> _active;
        private readonly DispatcherTimer _timer;
        private string? _seen;

        internal Watcher(Func<IntPtr, bool> shown, Func<IntPtr> active)
        {
            _shown = shown;
            _active = active;
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Background, (_, _) => Look(),
                Dispatcher.CurrentDispatcher);
        }

        /// <summary>Stops watching (looking once more first); says the first window seen on a monitor or activated, or null.</summary>
        public string? Stop()
        {
            Look();
            _timer.Stop();
            return _seen;
        }

        private void Look()
        {
            if (_seen is not null)
                return;
            // Only this thread's: the presentation sources are the process's, and tests run side by side.
            var sources = PresentationSource.CurrentSources.OfType<HwndSource>().Where(s => s.CheckAccess() && !s.IsDisposed).ToList();
            foreach (var source in sources)
            {
                var hwnd = source.Handle;
                if (hwnd == IntPtr.Zero || !_shown(hwnd))
                    continue;
                _seen = $"showed {NameOf(source)} at {RectOf(hwnd)}, on a monitor";
                return;
            }
            if (_active() is var active && active != IntPtr.Zero)
                _seen = $"activated {NameOf(sources.FirstOrDefault(s => s.Handle == active))}";
        }

        private static string NameOf(HwndSource? source) => source?.RootVisual?.GetType().Name ?? "a window";
    }
}
