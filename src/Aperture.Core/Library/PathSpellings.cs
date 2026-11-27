namespace Aperture.Core.Library;

/// <summary>
/// One path in either of its spellings (0.9.3 review rounds 25–29): as written, and with the <c>\\?\</c> (<c>\\?\UNC\</c>
/// for a share) the shell gives a long one with in Aperture.exe, which isn't long-path aware: a library folder is kept as
/// the shell gives it (as 0.9.2 kept it), and so is a folder of this library Move to moves into (built from it); a folder
/// picked in Move to's dialog, or a recent one, is kept without it. A file's tags are one file's under either spelling:
/// read and merged under either, written by the path without the prefix, a text transform that never takes two names for
/// one.
/// </summary>
public sealed class PathSpellings : IEqualityComparer<string>
{
    /// <summary>Paths equal case aside (as the tags' column and the window compare them) and the prefix aside.</summary>
    public static PathSpellings Comparer { get; } = new();

    private PathSpellings()
    {
    }

    /// <summary>A path's key: without the prefix (<see cref="FileMoves.WithoutPrefix"/>).</summary>
    public static string Key(string path) => FileMoves.WithoutPrefix(path);

    /// <summary>The spellings a path's tags may be kept under: its key first, then (a drive's or a share's path) with the prefix.</summary>
    public static IReadOnlyList<string> Of(string path)
    {
        var key = Key(path);
        if (key.Length >= 3 && char.IsAsciiLetter(key[0]) && key[1] == ':' && key[2] == '\\')
            return [key, @"\\?\" + key];
        if (key.StartsWith(@"\\", StringComparison.Ordinal) && !key.StartsWith(@"\\?\", StringComparison.Ordinal)
            && !key.StartsWith(@"\\.\", StringComparison.Ordinal))
            return [key, @"\\?\UNC\" + key[2..]];
        return [key];
    }

    public bool Equals(string? x, string? y) =>
        StringComparer.OrdinalIgnoreCase.Equals(x is null ? null : Key(x), y is null ? null : Key(y));

    public int GetHashCode(string obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(Key(obj));
}
