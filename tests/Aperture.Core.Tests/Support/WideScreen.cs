using System.Runtime.InteropServices;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// Whether Windows lets a window be as wide as a test asks. No window may be wider than the largest Windows allows (about
/// the screen's width), so on a narrow screen a toolbar test's wide window is made narrower, and the test reads another
/// width's layout (0.9.3's release CI: a runner's 1024-pixel screen failed the tests at 1280–1600).
/// </summary>
public static class WideScreen
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();

    private const int MaxTrackWidth = 59; // SM_CXMAXTRACK: the widest a window may be, in pixels

    /// <summary>Whether a window <paramref name="width"/> wide (device-independent units) fits on this PC.</summary>
    public static bool Fits(double width) => Fits(width, GetSystemMetrics(MaxTrackWidth), GetDpiForSystem());

    public static bool Fits(double width, int widestPixels, uint dpi) => width * dpi / 96.0 <= widestPixels;
}

/// <summary>Runs only where a window <c>width</c> wide fits (<see cref="WideScreen"/>).</summary>
public sealed class WideScreenFactAttribute : FactAttribute
{
    public WideScreenFactAttribute(double width)
    {
        if (!WideScreen.Fits(width))
            Skip = $"Needs a window {width} wide; Windows allows less on this screen.";
    }
}

/// <summary>Runs only where a window <c>width</c> wide fits (<see cref="WideScreen"/>).</summary>
public sealed class WideScreenTheoryAttribute : TheoryAttribute
{
    public WideScreenTheoryAttribute(double width)
    {
        if (!WideScreen.Fits(width))
            Skip = $"Needs a window {width} wide; Windows allows less on this screen.";
    }
}
