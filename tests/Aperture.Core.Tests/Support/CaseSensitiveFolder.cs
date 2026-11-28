using System.ComponentModel;
using System.Diagnostics;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// A folder Windows treats as case-sensitive, as the Windows Subsystem for Linux makes its folders: there a.jpg and A.jpg
/// are two files (0.9.3 review round 23, D-1).
/// </summary>
public static class CaseSensitiveFolder
{
    /// <summary>Makes <paramref name="folder"/> (one that's there and empty) case-sensitive; false where Windows won't.</summary>
    public static bool TryEnable(string folder)
    {
        var start = new ProcessStartInfo("fsutil.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "file", "setCaseSensitiveInfo", folder, "enable" })
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            // A minute: a slow fsutil isn't "Windows won't" (review round 46, D F-4: under heavy load it outlived 10 s).
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // no fsutil
        }
    }
}

/// <summary>Runs only where a folder can be made case-sensitive (NTFS, Windows 10 1803 on, with its support turned on).</summary>
public sealed class CaseSensitiveFolderFactAttribute : FactAttribute
{
    public CaseSensitiveFolderFactAttribute()
    {
        using var probe = new TempDir();
        if (!CaseSensitiveFolder.TryEnable(probe.Path))
            Skip = "Needs a folder Windows can make case-sensitive (fsutil file setCaseSensitiveInfo).";
    }
}
