namespace Aperture.Core.Formatting;

/// <summary>
/// What a tile's caption calls its file's folder while Show everything inside is on (0.9.4 item 10, Paul's answer C4): the
/// folder's own name when no other folder of the library has it; else as many folders above it as make it unique
/// ("Trips\2024" beside "Work\2024"). Uniqueness is within the library (Paul, 2026-11-28).
/// </summary>
public static class FolderCaptions
{
    /// <summary>
    /// A label for each folder, keyed by its path on disk. <paramref name="folders"/>: each folder's path on disk and its
    /// path as the library names it (its top-level folder's name, then the folders below: "Photos\Trips\2024"). Folders
    /// the library names alike all the way up are labelled with their path on disk.
    /// </summary>
    public static Dictionary<string, string> Of(IEnumerable<(string Disk, string Named)> folders)
    {
        var all = folders.DistinctBy(f => f.Disk, StringComparer.OrdinalIgnoreCase)
            .Select(f => (f.Disk, Parts: f.Named.Split('\\', StringSplitOptions.RemoveEmptyEntries)))
            .ToList();
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var depth = all.Count == 0 ? 0 : all.Max(f => f.Parts.Length);
        var open = all;
        for (var k = 1; k <= depth && open.Count > 0; k++)
        {
            // Every folder's last k names (its whole path, when it has fewer): one that no other folder ends in is its label.
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in all)
                counts[Tail(f.Parts, k)] = counts.GetValueOrDefault(Tail(f.Parts, k)) + 1;
            var left = new List<(string Disk, string[] Parts)>();
            foreach (var f in open)
            {
                if (counts[Tail(f.Parts, k)] == 1)
                    labels[f.Disk] = Tail(f.Parts, k);
                else
                    left.Add(f); // a shorter path can still come apart from longer ones as they grow
            }
            open = left;
        }
        foreach (var f in open)
            labels[f.Disk] = f.Disk; // named alike all the way up
        return labels;
    }

    private static string Tail(string[] parts, int k) => string.Join('\\', parts[Math.Max(0, parts.Length - k)..]);
}
