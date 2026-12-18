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

/// <summary>
/// Runs only where the temp folder's volume gives new folders short (8.3) names: a test that writes a path in them (review
/// round 38, D N-2). Elsewhere it's skipped, and says why.
/// </summary>
public sealed class ShortNamesFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Kept = new(() =>
    {
        var mine = Path.Combine(Path.GetTempPath(), "aperture-tests", "short-names-" + Guid.NewGuid().ToString("N"));
        try
        {
            var longOne = Directory.CreateDirectory(Path.Combine(mine, "A folder with a long name")).FullName;
            return Path.GetFileName(ShortPath.Of(longOne)).Contains('~', StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(mine, recursive: true); } catch (Exception) { } // the folder this made, nothing else
        }
    });

    public ShortNamesFactAttribute()
    {
        if (!Kept.Value)
            Skip = "This volume gives new folders no short (8.3) names.";
    }
}
