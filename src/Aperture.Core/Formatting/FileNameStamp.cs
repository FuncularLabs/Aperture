using System.Text.RegularExpressions;

namespace Aperture.Core.Formatting;

/// <summary>
/// Whether a file's name says anything its caption's date doesn't (0.9.3 item 5): "2026-11-14 18.36.12.jpg" or
/// "IMG_20261114_183612.jpg" says no more; "beach.jpg" and "Screenshot_20261114-183612_Chrome.png" do.
/// </summary>
public static partial class FileNameStamp
{
    // Words cameras, phones and apps start a name with, or put in it: IMG_…, PXL_…, GOPR/GH/GX (GoPro), DJI_…, _MG_ and MVI_
    // (Canon), MAH… (Sony), FB_IMG_… (Facebook), IMG-…-WA0001 and "WhatsApp Image …" (WhatsApp), WIN_… (the Windows Camera
    // app), photo_… (Telegram), "Screenshot …".
    private static readonly HashSet<string> Boilerplate = new(StringComparer.OrdinalIgnoreCase)
    {
        "IMG", "VID", "PXL", "MVIMG", "DSC", "DSCN", "DSCF", "PANO", "GOPR", "GH", "GX", "DJI", "MG", "MVI", "MAH", "FB",
        "WA", "WhatsApp", "WIN", "Screenshot", "Screen", "Shot", "Recording", "Image", "Video", "Photo",
    };

    // Words a camera puts after a stamp or a counter (PXL_….MP / .NIGHT / .PORTRAIT, …_BURST001_COVER, WIN_…_Pro, "… at
    // 6.36.12 PM"): boilerplate only in a name that has digits; in a name without any ("Portrait.jpg", "Night.jpg") they're
    // a name.
    private static readonly HashSet<string> AfterAStamp = new(StringComparer.OrdinalIgnoreCase)
    {
        "MP", "NIGHT", "PORTRAIT", "COVER", "BURST", "HDR", "Pro", "at", "AM", "PM",
    };

    /// <summary>
    /// True when nothing is left of <paramref name="fileName"/> but boilerplate: its extension gone, every run of letters
    /// in it is a camera's word (<see cref="Boilerplate"/>; <see cref="AfterAStamp"/> only in a name with a stamp or a
    /// counter), or a single Latin letter beside a digit (the T of an ISO stamp, the E of an iPhone edit); digits (the
    /// stamp, a counter) and separators say nothing. A name with no letters at all is a stamp or a counter.
    /// </summary>
    public static bool IsJustAStamp(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName ?? "");
        var hasDigits = name.Any(char.IsAsciiDigit);
        foreach (Match run in Letters().Matches(name))
        {
            var word = run.Value;
            if (word.Length == 1 && char.IsAsciiLetter(word[0]) && BesideADigit(name, run.Index))
                continue;
            if (!Boilerplate.Contains(word) && !(hasDigits && AfterAStamp.Contains(word)))
                return false;
        }
        return true;
    }

    private static bool BesideADigit(string name, int at) =>
        (at > 0 && char.IsAsciiDigit(name[at - 1])) || (at + 1 < name.Length && char.IsAsciiDigit(name[at + 1]));

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Letters();
}
