using System.Windows.Threading;
using Aperture.App;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Annotations;
using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Settings;
using Aperture.Core.Storage;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// A library folder of 260 characters or more as the shell gives one in Aperture.exe, which isn't long-path aware:
/// <c>\\?\D:\…</c> (0.9.3 review rounds 25–30). It's kept as the shell gives it, as 0.9.2 kept it (revision 32), so what's
/// below it is read as written; the batch's readers read it without the prefix: Move to, Delete, Open containing folder,
/// the labels and the tooltip (0.9.2's Cut, Copy, Open with and Copy full path hand it on as kept); and a file's tags are
/// one file's under either spelling of its path (<see cref="PathSpellings"/>). Nothing is rewritten as a library opens. A
/// delete here goes to a fake shell that deletes only below the test's own folder; nothing reaches the Recycle Bin.
/// </summary>
public class LongPathSpellingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private sealed class GuardedShell(string allowed) : IShellDelete
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            Calls.Add(paths);
            foreach (var p in paths)
            {
                if (!FileMoves.WithoutPrefix(p).StartsWith(allowed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || !allowed.Contains(@"\aperture-tests\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("refused: not this test's folder: " + p);
            }
            return new ShellDeleteRun([.. paths.Select(p =>
            {
                File.Delete(p);
                return new ShellItemResult(p, 0x00270008, false);
            })], Aborted: false);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderAdded_IsKeptAsTheShellGivesIt_AndOneAlreadyAddedInEitherSpellingIsntAddedAgain(bool prefixedFirst)
    {
        // Review rounds 27–29: Add folder's picker (and a drop) gives a long folder with \\?\; it's kept so, as 0.9.2 kept it
        // (round 29, R F-2: without it, a folder below named "Sub." or "Sub " is read through Windows' path calls as its twin,
        // or not at all), and the two spellings of one folder are one folder (one isn't added beside the other).
        using var dir = new TempDir();
        var folder = dir.Combine("Keep");
        Directory.CreateDirectory(folder);

        var added = FolderAdditions.Plan([@"\\?\" + folder], [], _ => true);
        var again = FolderAdditions.Plan([prefixedFirst ? folder : @"\\?\" + folder], [prefixedFirst ? @"\\?\" + folder : folder], _ => true);

        Assert.Equal(@"\\?\" + folder, Assert.Single(added).Path);
        Assert.Empty(again);
    }

    [Theory]
    [InlineData("Sub.", true)]
    [InlineData("Sub.", false)]
    [InlineData("Sub ", true)]
    [InlineData("Sub ", false)]
    public void ALongFolder_ASubfolderWhoseNameEndsInADotOrASpace_StaysIndexed(string odd, bool besideATwin)
    {
        // Review round 29, R F-2 (Minor; 0.9.2 had it right): a library folder kept without the prefix has everything below
        // it read through Windows' path calls: "Sub." read as its twin "Sub" (or not at all), its files never indexed, or in
        // a library made before, their rows gone at the next run. Kept as the shell gives it, it's read as written.
        using var data = new TempDir();
        using var disk = new TempDir();
        var photos = disk.Combine("Photos");
        var sub = Path.Combine(photos, odd);
        Directory.CreateDirectory(@"\\?\" + sub);
        TestImages.Write(@"\\?\" + Path.Combine(sub, "a.jpg"), 32, 24);
        if (besideATwin)
            TestImages.Write(Path.Combine(photos, "Sub", "twin.jpg"), 32, 24);
        using var library = new LibraryService(data.Path);
        try
        {
            var root = library.AddRoot(Assert.Single(FolderAdditions.Plan([@"\\?\" + photos], [], _ => true)).Path, "Photos");
            library.IndexRoot(root);
            library.IndexRoot(root); // and its next run

            Assert.Contains(library.GetUnion(), r => r.Item.RelPath == Path.Combine(odd, "a.jpg"));
        }
        finally
        {
            library.ShutdownAsync().GetAwaiter().GetResult();
            Directory.Delete(@"\\?\" + sub, recursive: true);
        }
    }

    [Theory]
    [InlineData("Trips ")]
    [InlineData("Trips..")]
    [InlineData("Trips . ")]
    [InlineData("Trips.")]
    [InlineData("Trips")]
    public void ATagOnATile_InAFolderKeptWithThePrefix_StaysOnItsTile_AcrossOpens_AndATagAgainReplacesIt(string name)
    {
        // Review round 29, D-1 / R F-1 (Minor [×2]): revision 31 rewrote each tag's path by its own spelling as the library
        // opened, at every open: under a folder kept with the prefix ("Trips "), the tag left its tile, and a tag given again
        // was the newer row, so the older tags and note went for good at the next open. Tags are read and written without the
        // prefix (one file, either spelling), and nothing is rewritten as a library opens.
        using var data = new TempDir();
        using var disk = new TempDir();
        var folder = disk.Combine(name);
        Directory.CreateDirectory(@"\\?\" + folder);
        var tile = @"\\?\" + Path.Combine(folder, "a.jpg"); // the tile's path: its folder's spelling and the file's name
        try
        {
            for (var open = 0; open < 3; open++)
            {
                var library = new LibraryService(data.Path);
                try
                {
                    if (open == 0)
                        library.SaveAnnotation(tile, ["beach", "family"], "a note");
                    if (open == 2)
                        library.SaveAnnotation(tile, ["beach"], "a note");
                    var expected = open < 2 ? new[] { "beach", "family" } : ["beach"];
                    Assert.Equal(expected, library.GetAnnotation(tile).Tags);
                    Assert.Equal(expected, library.GetAllAnnotations()[tile].Tags);
                    Assert.Equal("a note", library.GetAnnotation(tile).Note);
                }
                finally
                {
                    library.ShutdownAsync().GetAwaiter().GetResult();
                    library.Dispose();
                }
            }
        }
        finally
        {
            Directory.Delete(@"\\?\" + folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("Trips.", true)]
    [InlineData("Trips.", false)]
    [InlineData("Trips ", true)]
    [InlineData("Trips ", false)]
    public void AFolderPickedWithThePrefix_WhoseNameWindowsReadsAsAnother_IsAddedAsWritten_AndIndexesItsOwnFiles(string odd, bool besideATwin)
    {
        // Review round 28, D-1 / R N-1 [×2] (fix-introduced): revision 30 took the prefix off every folder added; "Trips."
        // without it is read as "Trips": beside a twin, the twin's files were indexed as its; alone, nothing was added and
        // nothing said. 0.9.2 kept it as written, and so does this (revision 32: every folder as the shell gives it).
        using var data = new TempDir();
        using var disk = new TempDir();
        var folder = disk.Combine(odd);
        Directory.CreateDirectory(@"\\?\" + folder);
        TestImages.Write(@"\\?\" + Path.Combine(folder, "real.jpg"), 32, 24);
        if (besideATwin)
            TestImages.Write(disk.Combine("Trips", "twin.jpg"), 32, 24);
        using var library = new LibraryService(data.Path);
        try
        {
            var plan = Assert.Single(FolderAdditions.Plan([@"\\?\" + folder], [], _ => true));
            Assert.Equal(@"\\?\" + folder, plan.Path);
            Assert.Equal(odd, plan.Alias);
            var root = library.AddRoot(plan.Path, plan.Alias);
            Assert.Equal(@"\\?\" + folder, root.Path);
            library.IndexRoot(root);

            Assert.Equal(["real.jpg"], library.GetUnion().Where(r => r.Item.RootId == root.Id).Select(r => r.Item.FileName));
        }
        finally
        {
            library.ShutdownAsync().GetAwaiter().GetResult();
            Directory.Delete(@"\\?\" + folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\Photos\a.jpg", @"C:\Photos\a.jpg", @"\\?\C:\Photos\a.jpg")]
    [InlineData(@"\\?\C:\Photos\a.jpg", @"C:\Photos\a.jpg", @"\\?\C:\Photos\a.jpg")]
    [InlineData(@"\\nas\photos\a.jpg", @"\\nas\photos\a.jpg", @"\\?\UNC\nas\photos\a.jpg")]
    [InlineData(@"\\?\UNC\nas\photos\a.jpg", @"\\nas\photos\a.jpg", @"\\?\UNC\nas\photos\a.jpg")]
    [InlineData(@"\\?\GLOBALROOT\Device\x", @"\\?\GLOBALROOT\Device\x", null)]
    [InlineData(@"\\.\C:\x", @"\\.\C:\x", null)]
    [InlineData("a.jpg", "a.jpg", null)]
    public void APathsSpellings_AreItselfAndWithThePrefix(string path, string key, string? prefixed)
    {
        // Review round 29: a drive's or a share's path is kept under its key (no prefix) or with \\?\ (\\?\UNC\); any other
        // path is its own one spelling.
        Assert.Equal(prefixed is null ? [key] : new[] { key, prefixed }, PathSpellings.Of(path));
        Assert.Equal(key, PathSpellings.Key(path));
    }

    [Fact]
    public void TwoSpellingsOfAPath_AreOne_ButTwoNamesNever()
    {
        var c = PathSpellings.Comparer;

        Assert.True(c.Equals(@"\\?\C:\Photos\a.jpg", @"c:\photos\A.JPG"));
        Assert.Equal(c.GetHashCode(@"\\?\C:\Photos\a.jpg"), c.GetHashCode(@"c:\photos\A.JPG"));
        Assert.True(c.Equals(@"\\?\UNC\nas\photos\a.jpg", @"\\nas\photos\a.jpg"));
        Assert.False(c.Equals(@"\\?\C:\Photos\Trips.\a.jpg", @"C:\Photos\Trips\a.jpg")); // text only: Windows' reading isn't asked
        Assert.False(c.Equals(@"C:\Photos\a.jpg", @"C:\Photos\b.jpg"));
    }

    [Fact]
    public void ATagKeptUnderEitherSpelling_IsReadUnderEither_TheNewerOfTwoWins_AndASaveReplacesBoth()
    {
        // Review rounds 27–29: a file's tags may be kept under its path with \\?\ (a library folder kept so: 0.9.2's Add folder,
        // or the shell's spelling of a long one) or without it (Move to's folder, a recent one). They're one file's: read under
        // either spelling (Get, and GetAll's keys, whose lookups ignore the prefix), the newer of two rows shown, and a save
        // under either spelling the one row kept, without it (the other gone). Rows written so before (a library made
        // before) are read the same, never rewritten as it opens.
        using var scope = new ApertureScope();
        var store = new AnnotationStore(scope.Database);
        var a = scope.Library.Combine("a.jpg");
        var b = scope.Library.Combine("b.jpg");
        var c = scope.Library.Combine("c.jpg");
        LegacyRow(scope, @"\\?\" + a, ["a"], ticks: 10);
        LegacyRow(scope, b, ["b-plain-older"], ticks: 10);
        LegacyRow(scope, @"\\?\" + b, ["b-prefixed-newer"], ticks: 20);
        LegacyRow(scope, @"\\?\" + c, ["c-prefixed-older"], ticks: 10);
        LegacyRow(scope, c, ["c-plain-newer"], ticks: 20);

        Assert.Equal(["a"], store.Get(a).Tags);
        Assert.Equal(["a"], store.Get(@"\\?\" + a).Tags);
        Assert.Equal(["b-prefixed-newer"], store.Get(b).Tags);
        Assert.Equal(["c-plain-newer"], store.Get(@"\\?\" + c).Tags);
        var all = store.GetAll();
        Assert.Equal(3, all.Count);
        Assert.Equal(["a"], all[a].Tags);
        Assert.Equal(["b-prefixed-newer"], all[@"\\?\" + b].Tags);
        Assert.Equal(["c-plain-newer"], all[c].Tags);

        store.Save(@"\\?\" + b, ["b-again"], "");
        store.Save(c, [], ""); // nothing left: both rows go

        Assert.Equal([b], RowPaths(scope).Where(p => p.EndsWith("b.jpg", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(["b-again"], store.Get(b).Tags);
        Assert.DoesNotContain(RowPaths(scope), p => p.EndsWith("c.jpg", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([@"\\?\" + a], RowPaths(scope).Where(p => p.EndsWith("a.jpg", StringComparison.OrdinalIgnoreCase))); // untouched
    }

    // A tag row as a library made before keeps it, by its own path and time (written to the table, as the store doesn't).
    private static void LegacyRow(ApertureScope scope, string path, string[] tags, long ticks)
    {
        using var conn = scope.Database.OpenMetadata();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO annotations (path, tags, note, updated_ticks) VALUES (@path, @tags, '', @ticks);";
        cmd.Parameters.AddWithValue("@path", path);
        cmd.Parameters.AddWithValue("@tags", System.Text.Json.JsonSerializer.Serialize(tags));
        cmd.Parameters.AddWithValue("@ticks", ticks);
        cmd.ExecuteNonQuery();
    }

    private static List<string> RowPaths(ApertureScope scope)
    {
        using var conn = scope.Database.OpenMetadata();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path FROM annotations;";
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths;
    }

    [Fact]
    public void ATagKeptUnderThePrefixedSpelling_MovesWithItsFile_AndIsExportedByItsLibraryFolder()
    {
        // Review rounds 27–30: a move takes a file's tags under either spelling of its path (the newer, if both), to the new
        // path, and they replace what was kept there under either spelling (a deleted file's tags, X7, newer or not); an
        // export finds a tag's library folder whichever spelling either is kept in, and gives the path below it.
        using var scope = new ApertureScope();
        var store = new AnnotationStore(scope.Database);
        var from = scope.Library.Combine("Photos", "a.jpg");
        var to = scope.Library.Combine("Trips", "a.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(from)!);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        TestImages.Write(from, 32, 24);
        // The newer row made first (review round 31, D F-1): newer by its time, not the row made last. A file shown under
        // both spellings (a library made by 0.9.2) whose first tile's tags were given again later.
        LegacyRow(scope, from, ["newer"], ticks: 20);
        LegacyRow(scope, @"\\?\" + from, ["older"], ticks: 10);
        LegacyRow(scope, @"\\?\" + to, ["stale"], ticks: 30); // a file deleted there before, its tags kept with the prefix
        var moves = new FileMoves(scope.Database);

        Assert.Equal(MoveOutcome.Moved, moves.Move(from, Path.GetDirectoryName(to)!).Outcome);

        Assert.Equal(["newer"], store.Get(to).Tags);
        Assert.DoesNotContain(RowPaths(scope), p => p.Contains(@"\Photos\", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([to], RowPaths(scope).Where(p => p.EndsWith(@"\Trips\a.jpg", StringComparison.OrdinalIgnoreCase)));

        // Exported by its library folder, whichever spelling either is kept in: a folder kept with the prefix and a tag
        // without it (a.jpg), and a folder kept without it and a tag with it (Sub\b.jpg, a library made before); each with
        // its path below that folder.
        scope.Roots.Add(new Root { Path = @"\\?\" + scope.Library.Combine("Trips"), Alias = "Trips", AddedUtc = DateTime.UtcNow });
        scope.Roots.Add(new Root { Path = scope.Library.Combine("Plain"), Alias = "Plain", AddedUtc = DateTime.UtcNow });
        LegacyRow(scope, @"\\?\" + scope.Library.Combine("Plain", "Sub", "b.jpg"), ["b"], ticks: 30);
        using var export = new TempDir();
        Assert.Equal(2, new AnnotationTransfer(store, scope.Roots).Export(export.Combine("tags.json")));
        var entries = System.Text.Json.JsonSerializer.Deserialize<AnnotationDocument>(File.ReadAllText(export.Combine("tags.json")),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Entries;
        Assert.Equal("a.jpg", Assert.Single(entries, e => e.RootAlias == "Trips").RelPath);
        Assert.Equal(@"Sub\b.jpg", Assert.Single(entries, e => e.RootAlias == "Plain").RelPath);
    }

    [Fact]
    public void AFileWithoutTags_MovedOntoTagsKeptUnderTheDestinationsPrefixedSpelling_ClearsThem()
    {
        // Review round 30, D N-1 / R N-1 [×2]: a file deleted from a folder kept with the prefix leaves its tags there (X7);
        // another file of that name, untagged, moved in (a folder not indexed here: no item row to move) has none. Both
        // halves of the move see the old row under the destination's \\?\ spelling: the look for anything to move (HasTags),
        // and the clearing of what was there.
        using var scope = new ApertureScope();
        var store = new AnnotationStore(scope.Database);
        var from = scope.Library.Combine("Photos", "a.jpg");
        var to = scope.Library.Combine("Trips", "a.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        TestImages.Write(from, 32, 24);
        LegacyRow(scope, @"\\?\" + to, ["stale"], ticks: 10);

        Assert.Equal(MoveOutcome.Moved, new FileMoves(scope.Database).Move(from, Path.GetDirectoryName(to)!).Outcome);

        Assert.Empty(store.Get(to).Tags);
        Assert.DoesNotContain(RowPaths(scope), p => p.EndsWith(@"\Trips\a.jpg", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)] // the folder removed, then added again (Add folder's picker gives it with \\?\)
    [InlineData(true)] // a folder inside it added as a folder of its own
    public void ALibraryFolderKeptWithThePrefixBefore_ShowsItsTags_OnceAddedAgain(bool nested)
    {
        // Review round 28, R F-1: lens R's cases (a) and (b), with the library opened again first, as one made before 0.9.3
        // is: its tags show on the new folder's tiles. Both folders are kept as the shell gives them (revision 32); this
        // pins that no rewrite at open, nor a re-add, parts a tile from its tags.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var disk = new TempDir();
            TestImages.Write(disk.Combine("Photos", "Trips", "a.jpg"), 32, 24);
            TestImages.Write(disk.Combine("Photos", "b.jpg"), 32, 24);
            var tagged = nested ? "a.jpg" : "b.jpg";
            var before = new LibraryService(data.Path);
            try
            {
                before.IndexRoot(RootsKeptWithThePrefix.Add(before, disk.Combine("Photos"), "Photos"));
                before.SaveAnnotation(@"\\?\" + (nested ? disk.Combine("Photos", "Trips", "a.jpg") : disk.Combine("Photos", "b.jpg")), ["beach"], "a note");
            }
            finally
            {
                before.ShutdownAsync().GetAwaiter().GetResult();
                before.Dispose();
            }
            var library = new LibraryService(data.Path);
            var vm = new MainViewModel(library, new ThumbnailService(library)) { AskIncludeSubfolders = _ => true };
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && Tiles().Any(x => x.FileName == "a.jpg"), Wait));
                var pick = nested ? disk.Combine("Photos", "Trips") : disk.Combine("Photos");
                if (!nested)
                {
                    vm.RemoveRootCommand.Execute(vm.Roots.Single());
                    Assert.True(Sta.PumpUntil(() => vm.Roots.Count == 0 && Tiles().Count == 0, TimeSpan.FromSeconds(10)), "not removed");
                }
                vm.AddFolders([@"\\?\" + pick]);
                Assert.True(Sta.PumpUntil(() => vm.Roots.Count == (nested ? 2 : 1), TimeSpan.FromSeconds(10)), "not added");
                var added = vm.Roots.Last();
                if (nested)
                    vm.NavigateToNode(vm.FolderTree.Single(n => n.RootId == added.Id));
                TileVm? Tagged() => Tiles().FirstOrDefault(t => t.FileName == tagged && t.Item.RootId == added.Id);
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && Tagged() is not null, Wait), "no tile of " + tagged);

                Assert.True(Sta.PumpUntil(() => Tagged()!.HasTags, TimeSpan.FromSeconds(3)),
                    "tile " + Tagged()!.FullPath + "; tags under: " + string.Join(" | ", library.GetAllAnnotations().Keys));
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void AFolderAddedToTheLibrary_IsKeptAsGiven()
    {
        // Review round 29, R F-2: every way a folder comes into the library (Add folder, a drop, the first run) ends here: kept
        // as given, the shell's \\?\ and all (as 0.9.2 kept it), so what's below it is read as written; what compares its
        // path, and its files' tags, read it without the prefix.
        using var data = new TempDir();
        using var disk = new TempDir();
        var folder = disk.Combine("Pictures");
        Directory.CreateDirectory(folder);
        using var library = new LibraryService(data.Path);
        try
        {
            Assert.Equal(@"\\?\" + folder, library.AddRoot(@"\\?\" + folder, "Pictures").Path);
            Assert.Equal(@"\\?\" + folder, Assert.Single(library.GetRoots()).Path);
        }
        finally
        {
            library.ShutdownAsync().GetAwaiter().GetResult();
        }
    }

    [Theory]
    [InlineData(false)] // a folder under a library folder kept with the prefix that doesn't include its subfolders: included later
    [InlineData(true)] // a folder in no library: added later, as the picker gives a long one
    public void TagsMovedOutOfTheView_ShowWhenTheFolderComesIn(bool addedLater)
    {
        // Review round 27, R-1 (Minor; 0.9.2 had it right): the moved files' tags are kept under the folder Move to moves them
        // into; that was spelt without the prefix, and the folder, when it came in (included, or added), was read with it:
        // no tile read them. The moved files' tags are kept without the prefix, and read under either spelling of their
        // paths (revision 32), so the folder's tiles show them however it comes in: as given, the shell's \\?\ and all.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var disk = new TempDir();
            TestImages.Write(disk.Combine("Photos", "a.jpg"), 32, 24);
            TestImages.Write(disk.Combine("Photos", "Sub", "s.jpg"), 32, 24);
            TestImages.Write(disk.Combine("Elsewhere", "Long", "e.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            var root = RootsKeptWithThePrefix.Add(library, disk.Combine("Photos"), "Photos", recursive: addedLater);
            library.IndexRoot(root);
            library.SaveAnnotation(@"\\?\" + disk.Combine("Photos", "a.jpg"), ["beach"], "a note");
            var target = addedLater ? disk.Combine("Elsewhere", "Long") : disk.Combine("Photos", "Sub");
            var questions = new List<string>();
            var summaries = new List<string>();
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                Prefs = AppPrefsStore.InMemory(),
                PickMoveDestination = _ => @"\\?\" + target,
                ConfirmMove = q =>
                {
                    questions.Add(q);
                    return true;
                },
                ShowMoveSummary = summaries.Add,
            };
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && Tiles().Any(x => x.FileName == "a.jpg"), Wait));
                vm.MoveToCommand.Execute(Tiles().First(x => x.FileName == "a.jpg"));
                Assert.True(Sta.PumpUntil(() => !vm.IsMoving, Wait));
                Assert.True(File.Exists(Path.Combine(target, "a.jpg")), string.Join(" | ", summaries));
                Assert.Single(questions);
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }

            var again = new LibraryService(data.Path);
            try
            {
                string rowPath;
                if (addedLater)
                {
                    var added = again.AddRoot(@"\\?\" + target, "Long");
                    again.IndexRoot(added);
                    rowPath = Path.Combine(added.Path, "a.jpg");
                }
                else
                {
                    again.SetRecursive(root.Id, true);
                    var r = again.GetRoots().Single(x => x.Id == root.Id);
                    again.IndexRoot(r);
                    rowPath = Path.Combine(r.Path, "Sub", "a.jpg");
                }
                Assert.True(again.GetAllAnnotations().ContainsKey(rowPath),
                    $"the row reads {rowPath}; the tags are under: {string.Join(", ", again.GetAllAnnotations().Keys)}");
            }
            finally
            {
                again.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void TagsMovedIntoAFolderInNoLibrary_ShowOnceThatFolderIsAddedAsThePickerGivesIt()
    {
        // Review round 27, D-2 (Minor; 0.9.2 had it right): moved into a folder in no library, picked as the shell gives a
        // long one, a file's tags were kept under the path without the prefix ("kept, should you add that folder later");
        // the folder, added as Add folder's picker gives it, was kept with the prefix, and the tile read none of them.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            using var outside = new TempDir();
            TestImages.Write(photos.Combine("Photos", "a.jpg"), 32, 24);
            TestImages.Write(photos.Combine("Photos", "b.jpg"), 32, 24);
            var keep = outside.Combine("Keep");
            Directory.CreateDirectory(keep);
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Combine("Photos"), "Photos"));
            library.SaveAnnotation(photos.Combine("Photos", "a.jpg"), ["beach"], "a note");
            var questions = new List<string>();
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                PickMoveDestination = _ => @"\\?\" + keep,
                ConfirmMove = q =>
                {
                    questions.Add(q);
                    return true;
                },
                ShowMoveSummary = _ => { },
                AskIncludeSubfolders = _ => true,
            };
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && Tiles().Count >= 2, Wait));
                vm.MoveToCommand.Execute(Tiles().First(t => t.FileName == "a.jpg"));
                Assert.True(Sta.PumpUntil(() => !vm.IsMoving, Wait), "still moving");
                Assert.True(File.Exists(Path.Combine(keep, "a.jpg")));
                Assert.Contains("should you add that folder later", Assert.Single(questions), StringComparison.Ordinal);

                vm.AddFolders([@"\\?\" + keep]);
                var moved = Path.Combine(keep, "a.jpg");
                TileVm? Moved() => Tiles().FirstOrDefault(t => string.Equals(FileMoves.WithoutPrefix(t.FullPath), moved, StringComparison.OrdinalIgnoreCase));
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && Moved() is not null, Wait), "no tile of the moved a.jpg");
                Assert.True(Sta.PumpUntil(() => Moved()!.HasTags, TimeSpan.FromSeconds(2)),
                    "tile " + Moved()!.FullPath + "; tags kept under: " + string.Join(" | ", library.GetAllAnnotations().Keys));
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void ThePickersStart_InALibraryFolderKeptWithThePrefix_IsWithoutIt()
    {
        // Review round 27, D-1 (Minor): the picker (WPF's OpenFolderDialog, the shell) throws in its preparation for a start
        // folder with \\?\ on it: inside Move to, before any window, and nothing was said.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var disk = new TempDir();
            TestImages.Write(disk.Combine("Pictures", "a.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            library.IndexRoot(RootsKeptWithThePrefix.Add(library, disk.Combine("Pictures"), "Pictures"));
            var starts = new List<string?>();
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                PickMoveDestination = start =>
                {
                    starts.Add(start);
                    return null;
                },
            };
            try
            {
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && vm.FolderTree.Count == 1
                    && vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true, Wait));
                vm.NavigateToNode(vm.FolderTree.Single());
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true, Wait));
                var tile = vm.ItemsView!.Cast<object>().OfType<TileVm>().Single();

                vm.MoveToCommand.Execute(tile);
                Assert.True(Sta.PumpUntil(() => starts.Count == 1, Wait));

                Assert.Equal(disk.Combine("Pictures"), starts.Single());
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void TwoFilesInOneFolder_ShownThroughBothSpellings_ArentOfferedThatFolder()
    {
        // Review round 27, D-3 (R3: the folder every file is already in isn't offered): t.jpg from the inner library folder
        // (kept with \\?\) and u.jpg from the outer one, both in Trips: told apart by their folders with the prefix on, Trips
        // was offered, and moved nothing.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("Photos", "a.jpg"), 32, 24);
            TestImages.Write(photos.Combine("Photos", "Trips", "t.jpg"), 32, 24);
            TestImages.Write(photos.Combine("Photos", "Trips", "u.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Combine("Photos"), "Photos"));
            var trips = photos.Combine("Photos", "Trips");
            library.IndexRoot(RootsKeptWithThePrefix.Add(library, trips, "Trips"));
            var store = AppPrefsStore.InMemory();
            store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, trips, DateTime.UtcNow.Ticks) });
            store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, photos.Combine("Photos"), DateTime.UtcNow.Ticks - 1) });
            var vm = new MainViewModel(library, new ThumbnailService(library)) { Prefs = store };
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && Tiles().Count >= 5, Wait));
                var t = Tiles().First(x => x.FileName == "t.jpg" && x.FullPath.StartsWith(@"\\?\", StringComparison.Ordinal));
                var u = Tiles().First(x => x.FileName == "u.jpg" && !x.FullPath.StartsWith(@"\\?\", StringComparison.Ordinal));
                vm.SetSelectedItems(new List<TileVm> { t, u });

                var offered = vm.MoveChoices(t).Select(c => c.Path).ToList();

                Assert.DoesNotContain(offered, p => string.Equals(p, trips, StringComparison.OrdinalIgnoreCase));
                Assert.Contains(offered, p => string.Equals(p, photos.Combine("Photos"), StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void TwoFilesInOneFolder_ShownThroughTwoCaseSpellings_ArentOfferedThatFolder()
    {
        // Review round 40, D F-1 (R3 with R5: "paths that differ only in case are one folder"; lens D's probe; the test above
        // is its sibling for the \\?\ spelling): u.jpg from the outer library folder, t.jpg from an inner one added in another
        // case, both in Trips. Told apart by their folders in case, Trips would be offered, and move nothing.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("Photos", "a.jpg"), 32, 24);
            TestImages.Write(photos.Combine("Photos", "Trips", "t.jpg"), 32, 24);
            TestImages.Write(photos.Combine("Photos", "Trips", "u.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Combine("Photos"), "Photos"));
            var trips = photos.Combine("Photos", "Trips");
            var upper = trips.ToUpperInvariant();
            library.IndexRoot(library.AddRoot(upper, "Trips"));
            var store = AppPrefsStore.InMemory();
            store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, trips, DateTime.UtcNow.Ticks) });
            store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, photos.Combine("Photos"), DateTime.UtcNow.Ticks - 1) });
            var vm = new MainViewModel(library, new ThumbnailService(library)) { Prefs = store };
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && Tiles().Count >= 5, Wait));
                var t = Tiles().First(x => x.FileName == "t.jpg" && x.FullPath.StartsWith(upper, StringComparison.Ordinal));
                var u = Tiles().First(x => x.FileName == "u.jpg" && x.FullPath.StartsWith(trips, StringComparison.Ordinal));
                vm.SetSelectedItems(new List<TileVm> { t, u });

                Assert.Equal([photos.Combine("Photos")], vm.MoveChoices(t).Select(c => c.Path));
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePrefixedTileDeleted_BothTilesLeaveAtOnce_BothRowsGo_BothFoldersAreReadAgain(bool bothSelected)
    {
        // Review round 27, D-4: round 26's theory right-clicked the plain tile alone; with the prefixed one, each of Delete's
        // conversions (the tiles dropped at once, the folders read again, the rows asked for) is what's tested: the
        // library's read after the delete is held, so the tiles go from the outcomes.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            foreach (var name in (ReadOnlySpan<string>)["a.jpg", "b.jpg"])
                TestImages.Write(photos.Combine("Photos", name), 32, 24);
            TestImages.Write(photos.Combine("Photos", "Trips", "t.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            var outer = library.AddRoot(photos.Combine("Photos"), "Photos");
            library.IndexRoot(outer);
            var inner = RootsKeptWithThePrefix.Add(library, photos.Combine("Photos", "Trips"), "Trips");
            library.IndexRoot(inner);
            var indexed = new List<long>();
            library.IndexStarting = root => indexed.Add(root.Id);
            var shell = new GuardedShell(photos.Path);
            var questions = new List<DeleteQuestion>();
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                Prefs = AppPrefsStore.InMemory(),
                Deleter = shell,
                ConfirmDelete = q =>
                {
                    questions.Add(q);
                    return new DeleteAnswer(Go: true, NeverAsk: false);
                },
                ShowDeleteSummary = _ => { },
            };
            using var gate = new ManualResetEventSlim();
            var holding = 0;
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView
                    && Tiles().Count(t => t.FileName == "t.jpg") == 2, Wait));
                var both = Tiles().Where(t => t.FileName == "t.jpg").ToList();
                var prefixed = both.Single(t => t.FullPath.StartsWith(@"\\?\", StringComparison.Ordinal));
                if (bothSelected)
                    vm.SetSelectedItems(new List<TileVm> { prefixed, both.Single(t => t != prefixed) });
                library.ReadingContents = () =>
                {
                    if (Volatile.Read(ref holding) == 1)
                        gate.Wait(TimeSpan.FromSeconds(30));
                };
                Volatile.Write(ref holding, 1);

                vm.DeleteCommand.Execute(prefixed);
                Assert.True(Sta.PumpUntil(() => !vm.IsDeleting, Wait), "still deleting");

                Assert.Equal("t.jpg", Assert.Single(questions).OnlyName);
                Assert.Single(Assert.Single(shell.Calls));
                Assert.True(Sta.PumpUntil(() => !Tiles().Any(t => t.FileName == "t.jpg"), TimeSpan.FromSeconds(5)),
                    "a t.jpg tile waits for the library's read: " + string.Join(", ", Tiles().Where(t => t.FileName == "t.jpg").Select(t => t.FullPath)));
                Volatile.Write(ref holding, 0);
                gate.Set();
                Assert.True(Sta.PumpUntil(() => indexed.Contains(outer.Id) && indexed.Contains(inner.Id), Wait),
                    "folders read again: " + string.Join(",", indexed));
                Assert.True(Sta.PumpUntil(() => !DbRows.Has(library, "t.jpg"), Wait), "a row of t.jpg left");
            }
            finally
            {
                Volatile.Write(ref holding, 0);
                gate.Set();
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void AFolderOfAnotherLibraryKeptWithThePrefix_IsThatLibrarys()
    {
        // Review round 27, D-5: another library's folders are compared without the prefix too (revision 29): one kept with
        // it, a folder inside it is that library's, and the question names it.
        using var outside = new TempDir();
        var family = outside.Combine("Family");
        Directory.CreateDirectory(Path.Combine(family, "Trips"));
        var others = new List<OtherLibrary> { new("Family", [new LibraryFolder(@"\\?\" + family, true)]) };

        var at = MoveDestination.Classify(Path.Combine(family, "Trips"), [], others);

        Assert.Equal(MoveDestinationKind.OtherLibrary, at.Kind);
        Assert.Equal("Family", at.LibraryName);
    }
}
