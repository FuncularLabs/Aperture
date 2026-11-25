using System.Text.RegularExpressions;

namespace Aperture.Core.Formatting;

/// <summary>
/// Whether a file's name says anything its caption's date doesn't (0.9.3 item 5): "2026-11-14 18.36.12.jpg" or
/// "IMG_20261114_183612.jpg" says no more; "beach.jpg" and "Screenshot_20261114-183612_Chrome.png" do.
/// </summary>
public static partial class FileNameStamp
{
    // Words cameras, phones and apps put around a stamp or a counter: IMG_…, PXL_….MP / .NIGHT / .PORTRAIT, …_BURST001_COVER,
    // IMG-…-WA0001 (WhatsApp), WIN_…_Pro (the Windows Camera app), "Screenshot … at …" (macOS).
    private static readonly HashSet<string> Boilerplate = new(StringComparer.OrdinalIgnoreCase)
    {
        "IMG", "VID", "PXL", "MVIMG", "DSC", "DSCN", "DSCF", "PANO", "BURST", "COVER", "MP", "NIGHT", "PORTRAIT", "WA",
        "WIN", "Pro", "Screenshot", "Screen", "Shot", "Recording", "at",
    };

    /// <summary>
    /// True when nothing is left of <paramref name="fileName"/> but boilerplate: its extension gone, every run of letters
    /// in it is one of the cameras' words, or a single Latin letter (the T of an ISO stamp, the E of an iPhone edit);
    /// digits (the stamp, a counter) and separators say nothing. A name with no letters at all is a stamp or a counter.
    /// </summary>
    public static bool IsJustAStamp(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName ?? "");
        foreach (Match run in Letters().Matches(name))
        {
            var word = run.Value;
            if (word.Length == 1 && char.IsAsciiLetter(word[0]))
                continue;
            if (!Boilerplate.Contains(word))
                return false;
        }
        return true;
    }

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Letters();
}
