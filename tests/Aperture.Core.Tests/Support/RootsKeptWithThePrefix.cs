using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Storage;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// A library folder kept in the shell's spelling of a long one (<c>\\?\D:\…</c>), as Add folder keeps one the picker gives
/// so in Aperture.exe (0.9.2's, and 0.9.3's again since review round 29), written to the library's own store whatever
/// <see cref="LibraryService.AddRoot"/> does: a test of what reads one kept with it says so, and doesn't lean on AddRoot.
/// </summary>
public static class RootsKeptWithThePrefix
{
    /// <summary>Adds <paramref name="path"/> (a folder without the prefix) to the library kept as <c>\\?\</c> + it.</summary>
    public static Root Add(LibraryService library, string path, string alias, bool recursive = true)
    {
        var root = new RootStore(library.Database).Add(new Root
        {
            Path = @"\\?\" + path,
            Alias = alias,
            Recursive = recursive,
            AddedUtc = DateTime.UtcNow,
        });
        Assert.StartsWith(@"\\?\", root.Path, StringComparison.Ordinal);
        return root;
    }
}
