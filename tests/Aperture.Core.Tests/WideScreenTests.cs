using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>When a wide-window test runs (<see cref="WideScreen"/>): only where Windows allows a window that wide.</summary>
public class WideScreenTests
{
    [Theory]
    [InlineData(1600, 1036, 96u, false)]  // a CI runner's 1024-pixel screen
    [InlineData(1000, 1036, 96u, true)]
    [InlineData(1600, 3852, 96u, true)]   // two 1920 monitors
    [InlineData(1600, 2000, 144u, false)] // 150 %: 2400 pixels needed
    [InlineData(1600, 2400, 144u, true)]
    public void AWindowFits_OnlyWhereWindowsAllowsItsWidth(double width, int widestPixels, uint dpi, bool fits) =>
        Assert.Equal(fits, WideScreen.Fits(width, widestPixels, dpi));
}
