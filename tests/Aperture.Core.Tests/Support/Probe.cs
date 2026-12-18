using System.Diagnostics;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// tests/Aperture.MoveProbe: a process that isn't long-path aware, as Aperture.exe isn't. This test host is, and so hides
/// what a path of 260 characters or more does to Windows' own calls (0.9.2 review round 15, R F-1; 0.9.3 review round 23,
/// R-1: the shell spells such a path another way there).
/// </summary>
public static class Probe
{
    /// <summary>Runs the probe with <paramref name="arguments"/>: the lines it prints. A probe that fails or hangs fails the test.</summary>
    public static string[] Run(params string[] arguments)
    {
        var exe = AppContext.BaseDirectory.Replace(@"\Aperture.Core.Tests\bin\", @"\Aperture.MoveProbe\bin\", StringComparison.Ordinal)
            + "Aperture.MoveProbe.exe";
        Assert.True(File.Exists(exe), $"the probe isn't built: {exe}");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync(); // read aside, so a hung probe is timed out, then killed
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("the probe didn't finish in 60 s");
        }
        Assert.True(process.ExitCode == 0, $"the probe failed ({process.ExitCode}): {errors.Result}");
        return output.Result.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
}
