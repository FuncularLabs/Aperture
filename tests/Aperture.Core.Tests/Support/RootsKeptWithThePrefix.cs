using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Storage;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// A library folder kept in the shell's spelling of a long one (<c>\\?\D:\…</c>), as one added before 0.9.3 review
/// round 27 could be: since then a folder is added without the prefix (<see cref="LibraryService.AddRoot"/>), so a test of
/// what reads one kept with it writes it to the library's own store.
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
        Assert.StartsWith(@"\\?\", root.Path);
        return root;
    }
}
