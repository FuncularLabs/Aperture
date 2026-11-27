using Aperture.Core.Settings;

namespace Aperture.Core.Library;

/// <summary>
/// Move to's recent folders (0.9.3 item 2), pure: which to offer, and the history after a move. Paths are compared as
/// Windows names folders, case aside, and kept without a trailing separator or a \\?\ prefix; nothing is read from disk.
/// </summary>
public static class MoveHistory
{
    /// <summary>How many folders the history keeps: the least recently used go first.</summary>
    public const int Capacity = 20;

    /// <summary>How many of the most recent are offered, then how many more of the most used.</summary>
    public const int Recent = 5, Frequent = 3;

    /// <summary>
    /// The folders to offer, in order: the <see cref="Recent"/> most recently used, newest first; then up to
    /// <see cref="Frequent"/> more of the most used (most moves; ties, the most recent). <paramref name="exclude"/> (the folder
    /// every file is already in) isn't offered.
    /// </summary>
    public static IReadOnlyList<string> Choices(IReadOnlyList<MoveDestinationUse> history, string? exclude)
    {
        var offered = history.Where(h => exclude is null || !Same(h.Path, exclude)).ToList();
        var recent = offered.OrderByDescending(h => h.LastUsedTicks).Take(Recent).ToList();
        var frequent = offered.Except(recent)
            .OrderByDescending(h => h.Uses).ThenByDescending(h => h.LastUsedTicks).Take(Frequent);
        return [.. recent.Concat(frequent).Select(h => h.Path)];
    }

    /// <summary>The history after a move into <paramref name="path"/> at <paramref name="nowTicks"/>: one more use.</summary>
    public static IReadOnlyList<MoveDestinationUse> Record(IReadOnlyList<MoveDestinationUse> history, string path, long nowTicks) =>
        Merge(history, new MoveDestinationUse(path, 1, nowTicks));

    /// <summary><paramref name="use"/> merged in (<see cref="Tidy"/>).</summary>
    public static IReadOnlyList<MoveDestinationUse> Merge(IReadOnlyList<MoveDestinationUse> history, MoveDestinationUse use) =>
        Tidy(history.Append(use));

    /// <summary>
    /// One entry per folder (case aside, no trailing separator): their uses summed, the latest use kept, in the spelling
    /// used last; then the <see cref="Capacity"/> most recently used, newest first.
    /// </summary>
    public static IReadOnlyList<MoveDestinationUse> Tidy(IEnumerable<MoveDestinationUse> uses) =>
        [.. uses.GroupBy(u => Trim(u.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g.OrderBy(u => u.LastUsedTicks).Last(); // the last of equals: the one given last
                return new MoveDestinationUse(Trim(latest.Path), (int)Math.Min(int.MaxValue, g.Sum(u => (long)u.Uses)), latest.LastUsedTicks);
            })
            .OrderByDescending(u => u.LastUsedTicks)
            .Take(Capacity)];

    /// <summary>The history without <paramref name="path"/> (a folder found gone); the same list when it isn't in it.</summary>
    public static IReadOnlyList<MoveDestinationUse> Drop(IReadOnlyList<MoveDestinationUse> history, string path) =>
        history.Any(h => Same(h.Path, path)) ? [.. history.Where(h => !Same(h.Path, path))] : history;

    private static bool Same(string a, string b) => string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);

    // Without a trailing separator, and without the \\?\ a long path may be spelt in (a library folder added so: a folder in
    // it, recorded with it, was dropped at the next launch as not the form Aperture writes; review round 26, D-1).
    private static string Trim(string path) => Path.TrimEndingDirectorySeparator(FileMoves.WithoutPrefix(path));
}
