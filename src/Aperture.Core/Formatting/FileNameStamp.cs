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

    // Words a camera puts after a stamp (PXL_….MP / .NIGHT / .PORTRAIT, …_BURST001_COVER, WIN_…_Pro, "… at 6.36.12 PM"):
    // boilerplate only in a name with a date stamp or a camera's word; after a bare counter ("Final 2.jpg") or alone
    // ("Portrait.jpg") they're a name (0.9.4 item 6).
    private static readonly HashSet<string> AfterAStamp = new(StringComparer.OrdinalIgnoreCase)
    {
        "MP", "NIGHT", "PORTRAIT", "COVER", "BURST", "HDR", "RAW", "Final", "Pro", "at", "AM", "PM",
    };

    // Cameras' prefixes that are a stamp only in a view that doesn't mix cameras, and only with a counter of two digits
    // or more (SAM_0001, CIMG42). One digit (Sam1, Sam_2, Pict-1) is a name. Samsung's, Casio's, HTC's, and PICT.
    private static readonly HashSet<string> PrefixesUnlessMixed = new(StringComparer.OrdinalIgnoreCase)
    {
        "SAM", "CIMG", "IMAG", "PICT",
    };

    // The prefixes a view mixes when its files carry two or more of them.
    private static readonly HashSet<string> CameraPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "IMG", "PXL", "DSC", "DSCN", "DSCF", "SAM", "CIMG", "IMAG", "PICT",
    };

    // A date written with a month's name ("Jun 12, 2025, 06_13_09 PM"), and a weekday's name in one.
    private static readonly HashSet<string> Months = new(StringComparer.OrdinalIgnoreCase)
    {
        "Jan", "January", "Feb", "February", "Mar", "March", "Apr", "April", "May", "Jun", "June", "Jul", "July", "Aug",
        "August", "Sep", "Sept", "September", "Oct", "October", "Nov", "November", "Dec", "December",
    };

    private static readonly HashSet<string> Weekdays = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mon", "Monday", "Tue", "Tues", "Tuesday", "Wed", "Wednesday", "Thu", "Thur", "Thurs", "Thursday", "Fri", "Friday",
        "Sat", "Saturday", "Sun", "Sunday",
    };

    /// <summary>
    /// True when nothing is left of <paramref name="fileName"/> but boilerplate: its extension gone, every run of letters
    /// in it is a camera's word (<see cref="Boilerplate"/>; <see cref="AfterAStamp"/> only in a name with a date stamp or
    /// a camera's word), a month's or weekday's name in a date written with one, or a single Latin letter beside a digit, or
    /// one separator from one (the T of an ISO stamp, the E of an iPhone edit, DJI's _D); digits (the stamp, a counter, in
    /// any script's digits) and separators say nothing, nor do a counter's brackets and tilde. Anything else (🎂, ★★★, #,
    /// with a counter or a year or without) says something: a name.
    /// </summary>
    /// <param name="fileName">The file's name.</param>
    /// <param name="camerasMixed">The view mixes cameras' prefixes (<see cref="CameraPrefixesMixed"/>): SAM_, CIMG, IMAG
    /// and PICT are names then. They are names, mixed or not, when only one digit follows.</param>
    public static bool IsJustAStamp(string fileName, bool camerasMixed = false)
    {
        var name = Path.GetFileNameWithoutExtension(fileName ?? "");
        if (name.Any(c => !char.IsLetter(c) && !char.IsDigit(c) && !IsSeparator(c) && c is not ('(' or ')' or '~')))
            return false;
        bool IsCameras(Match run) =>
            Boilerplate.Contains(run.Value)
            || (!camerasMixed && PrefixesUnlessMixed.Contains(run.Value) && IsAPrefix(name, run) && HasMultiDigitCounter(name, run));
        var runs = Letters().Matches(name);
        var monthDate = HasAYear(name) && runs.Any(r => Months.Contains(r.Value) && BesideADay(name, r.Index, r.Length));
        var stamped = monthDate || HasADateStamp(name) || runs.Any(IsCameras);
        foreach (Match run in runs)
        {
            var word = run.Value;
            if (word.Length == 1 && char.IsAsciiLetter(word[0]) && BesideADigit(name, run.Index))
                continue;
            if (IsCameras(run) || (stamped && AfterAStamp.Contains(word)))
                continue;
            if (monthDate && (Weekdays.Contains(word) || (Months.Contains(word) && BesideADay(name, run.Index, run.Length))))
                continue;
            return false;
        }
        return true;
    }

    /// <summary>The camera's prefix a file's name starts with (IMG, PXL, DSC, SAM, CIMG, …), in capitals; or null.</summary>
    public static string? CameraPrefixOf(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName ?? "");
        var first = Letters().Match(name);
        return first.Success && IsAPrefix(name, first) && CameraPrefixes.Contains(first.Value) ? first.Value.ToUpperInvariant() : null;
    }

    // A camera's prefix starts the name and runs into "_", "-" or a digit (SAM_0001, CIMG0001); "Sam" alone is a name.
    private static bool IsAPrefix(string name, Match run)
    {
        var after = run.Index + run.Length;
        return run.Index == 0 && after < name.Length && (name[after] is '_' or '-' || char.IsDigit(name[after]));
    }

    // Two digits or more, right after the prefix or one "_" or "-" from it. One digit is a name (Sam1, Sam-2).
    private static bool HasMultiDigitCounter(string name, Match run)
    {
        var i = run.Index + run.Length;
        if (i < name.Length && name[i] is '_' or '-')
            i++;
        var digits = 0;
        while (i < name.Length && char.IsDigit(name[i]))
        {
            digits++;
            if (digits >= 2)
                return true;
            i++;
        }
        return false;
    }

    /// <summary>Whether the names carry two or more cameras' prefixes: a view that mixes cameras.</summary>
    public static bool CameraPrefixesMixed(IEnumerable<string> fileNames)
    {
        string? seen = null;
        foreach (var name in fileNames)
        {
            if (CameraPrefixOf(name) is not { } prefix)
                continue;
            if (seen is not null && seen != prefix)
                return true;
            seen = prefix;
        }
        return false;
    }

    // A date and time as a camera writes them: a run of six digits or more (20261114, 183612), or three runs (2026-11-14).
    private static bool HasADateStamp(string name)
    {
        var runs = Digits().Matches(name);
        return runs.Count >= 3 || runs.Any(r => r.Length >= 6);
    }

    // A year: a run of exactly four digits.
    private static bool HasAYear(string name) => Digits().Matches(name).Any(r => r.Length == 4);

    // A day's number (one or two digits) one or two separators from the word, either side ("Jun 12", "12 June").
    private static bool BesideADay(string name, int at, int length)
    {
        foreach (Match day in Digits().Matches(name))
            if (day.Length <= 2 && (Gap(name, at + length, day.Index) || Gap(name, day.Index + day.Length, at)))
                return true;
        return false;
    }

    private static bool Gap(string name, int from, int to)
    {
        if (to - from is not (1 or 2))
            return false;
        for (var i = from; i < to; i++)
            if (!IsSeparator(name[i]))
                return false;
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

    // _, -, ., a comma ("Jun 12, 2025") and any space: the narrow no-break one macOS 13 puts before a 12-hour time's AM or
    // PM, a no-break space (review round 15, R F-1: read as "something else", every Mac screenshot had a name line).
    private static bool IsSeparator(char c) => c is '_' or '-' or '.' or ',' || char.IsWhiteSpace(c);

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Letters();

    [GeneratedRegex(@"\p{Nd}+")]
    private static partial Regex Digits();
}
