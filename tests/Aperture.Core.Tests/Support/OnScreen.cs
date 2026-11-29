using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// The suite's rule for what its tests show (windows, dialogs, popups): nothing on a monitor, nothing activated, and
/// nothing Windows could activate (a shown window lacking <c>WS_EX_NOACTIVATE</c>: closing the user's own window would hand
/// it the keyboard). <see cref="Sta.Run(Action)"/> watches every STA test with <see cref="Watch"/>; it sees only while the
/// test's dispatcher runs and as the test ends, so every test that shows a window pumps while it's up.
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
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    private const uint MonitorDefaultToNull = 0;
    private const int ExStyle = -20;               // GWL_EXSTYLE
    private const long NoActivate = 0x08000000;    // WS_EX_NOACTIVATE

    /// <summary>
    /// The one way a test shows a window: off every monitor, shown without activating it, and never activatable
    /// (<c>WS_EX_NOACTIVATE</c>). Returns the window.
    /// </summary>
    public static T OffScreen<T>(T window) where T : Window
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        SetWindowLongPtr(hwnd, ExStyle, (IntPtr)((long)GetWindowLongPtr(hwnd, ExStyle) | NoActivate));
        return window;
    }

    /// <summary>Whether Windows may activate the window (it lacks <c>WS_EX_NOACTIVATE</c>).</summary>
    public static bool Activatable(IntPtr hwnd) => ((long)GetWindowLongPtr(hwnd, ExStyle) & NoActivate) == 0;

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

        /// <summary>Stops watching (looking once more first); says the first window seen breaking the rule, or null.</summary>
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
                if (hwnd == IntPtr.Zero)
                    continue;
                if (_shown(hwnd))
                {
                    _seen = $"showed {NameOf(source)} at {RectOf(hwnd)}, on a monitor";
                    return;
                }
                if (IsWindowVisible(hwnd) && Activatable(hwnd))
                {
                    _seen = $"showed {NameOf(source)}, which Windows can activate (show it through OnScreen.OffScreen)";
                    return;
                }
            }
            if (_active() is var active && active != IntPtr.Zero)
                _seen = $"activated {NameOf(sources.FirstOrDefault(s => s.Handle == active))}";
        }

        private static string NameOf(HwndSource? source) => source?.RootVisual?.GetType().Name ?? "a window";
    }
}
