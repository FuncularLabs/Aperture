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
    // app), photo_… (Telegram), signal-… (Signal), …_iOS (an iPhone's, uploaded by OneDrive), RPReplay_… (an iPhone's screen
    // recording), "Screenshot …".
    private static readonly HashSet<string> Boilerplate = new(StringComparer.OrdinalIgnoreCase)
    {
        "IMG", "VID", "PXL", "MVIMG", "DSC", "DSCN", "DSCF", "PANO", "GOPR", "GH", "GX", "DJI", "MG", "MVI", "MAH", "FB",
        "WA", "WhatsApp", "WIN", "Screenshot", "Screen", "Shot", "Recording", "Image", "Video", "Photo", "iOS", "signal",
        "RPReplay",
    };

    // Words a camera puts after a stamp or a counter (PXL_….MP / .NIGHT / .PORTRAIT, …_BURST001_COVER, WIN_…_Pro, "… at
    // 6.36.12 PM"): boilerplate only in a name that has digits; in a name without any ("Portrait.jpg", "Night.jpg") they're
    // a name.
    private static readonly HashSet<string> AfterAStamp = new(StringComparer.OrdinalIgnoreCase)
    {
        "MP", "NIGHT", "PORTRAIT", "COVER", "BURST", "HDR", "RAW", "Final", "Pro", "at", "AM", "PM",
    };

    /// <summary>
    /// True when nothing is left of <paramref name="fileName"/> but boilerplate: its extension gone, every run of letters
    /// in it is a camera's word (<see cref="Boilerplate"/>; <see cref="AfterAStamp"/> only in a name with a stamp or a
    /// counter), or a single Latin letter beside a digit, or one separator from one (the T of an ISO stamp, the E of an
    /// iPhone edit, DJI's _D); digits (the
    /// stamp, a counter, in any script's digits) and separators say nothing, nor do a counter's brackets and tilde. Anything
    /// else (🎂, ★★★, #, with a counter or a year or without) says something: a name (review rounds 13–14).
    /// </summary>
    public static bool IsJustAStamp(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName ?? "");
        if (name.Any(c => !char.IsLetter(c) && !char.IsDigit(c) && !IsSeparator(c) && c is not ('(' or ')' or '~')))
            return false;
        var hasDigits = name.Any(char.IsDigit);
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

    // Next to a digit, or one separator away from one (DJI's …_0001_D: review round 5, R nit 5).
    private static bool BesideADigit(string name, int at) => DigitNear(name, at - 1, -1) || DigitNear(name, at + 1, +1);

    private static bool DigitNear(string name, int i, int step)
    {
        if (i < 0 || i >= name.Length)
            return false;
        if (char.IsDigit(name[i]))
            return true;
        var next = i + step;
        return IsSeparator(name[i]) && next >= 0 && next < name.Length && char.IsDigit(name[next]);
    }

    // _, -, . and any space: the narrow no-break one macOS 13 puts before a 12-hour time's AM or PM, a no-break space
    // (review round 15, R F-1: read as "something else", every Mac screenshot had a name line).
    private static bool IsSeparator(char c) => c is '_' or '-' or '.' || char.IsWhiteSpace(c);

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Letters();
}
