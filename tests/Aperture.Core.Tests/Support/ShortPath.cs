using System.Runtime.InteropServices;

namespace Aperture.Core.Tests.Support;

/// <summary>A path in short (8.3) names, as Windows gives it.</summary>
public static class ShortPath
{
    /// <summary>
    /// <paramref name="longPath"/> (one that's there) in its short names; itself where the volume keeps none, or none can be
    /// had.
    /// </summary>
    public static string Of(string longPath)
    {
        var buffer = new System.Text.StringBuilder(32_768);
        var length = GetShortPathName(longPath, buffer, buffer.Capacity);
        return length is > 0 and < 32_768 ? buffer.ToString() : longPath;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetShortPathName(string longPath, System.Text.StringBuilder shortPath, int length);
}
