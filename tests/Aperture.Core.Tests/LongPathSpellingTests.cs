using System.Windows.Threading;
using Aperture.App;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// A library folder of 260 characters or more as the shell gives one in Aperture.exe, which isn't long-path aware:
/// <c>\\?\D:\…</c> (0.9.3 review rounds 25–28). Added since revision 30, it's kept without the prefix where that reads as
/// written (revision 31), and a library made before keeps its folders and tags so as it opens; one kept with it (a name
/// that needs it) is read without it by the batch's readers: Move to, Delete, Open containing folder, the labels and the
/// tooltip (0.9.2's Cut, Copy, Open with and Copy full path hand it on as kept). A delete here goes to a fake shell that
/// deletes only below the test's own folder; nothing reaches the Recycle Bin.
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
    public void AFolderAdded_IsKeptWithoutThePrefix_AndOneAlreadyAddedInEitherSpellingIsntAddedAgain(bool prefixedFirst)
    {
        // Review round 27, D-2: Add folder's picker (and a drop) gives a long folder with \\?\, as Move to's does; Move to
        // takes it without since revision 26, so the two must agree. Kept without the prefix, and the two spellings are one
        // folder.
        using var dir = new TempDir();
        var folder = dir.Combine("Keep");
        Directory.CreateDirectory(folder);

        var added = FolderAdditions.Plan([@"\\?\" + folder], [], _ => true);
        var again = FolderAdditions.Plan([prefixedFirst ? folder : @"\\?\" + folder], [prefixedFirst ? @"\\?\" + folder : folder], _ => true);

        Assert.Equal(folder, Assert.Single(added).Path);
        Assert.Empty(again);
    }

    [Theory]
    [InlineData(@"\\?\C:\Photos\Trips", @"C:\Photos\Trips")]
    [InlineData(@"\\?\UNC\nas\photos\Trips", @"\\nas\photos\Trips")]
    [InlineData(@"\\?\UNC\nas.\photos.\Trips", @"\\nas.\photos.\Trips")] // a server's and a share's names are read as written
    [InlineData(@"\\?\C:\Photos\Trips..\a.jpg", @"C:\Photos\Trips..\a.jpg")]
    [InlineData(@"\\?\C:\Photos\Trips \a.jpg", @"C:\Photos\Trips \a.jpg")]
    [InlineData(@"\\?\C:\Photos\2019~2020\a.jpg", @"C:\Photos\2019~2020\a.jpg")]
    [InlineData(@"C:\Photos\Trips", @"C:\Photos\Trips")]
    [InlineData(@"\\?\C:\Photos\Trips.", @"\\?\C:\Photos\Trips.")] // read as Trips without it: kept as written
    [InlineData(@"\\?\C:\Photos\Trips ", @"\\?\C:\Photos\Trips ")]
    [InlineData(@"\\?\C:\Photos\Trips.\a.jpg", @"\\?\C:\Photos\Trips.\a.jpg")]
    [InlineData(@"\\?\C:\Photos\.\a.jpg", @"\\?\C:\Photos\.\a.jpg")]
    [InlineData(@"\\?\C:\Photos\..\a.jpg", @"\\?\C:\Photos\..\a.jpg")]
    [InlineData(@"\\?\C:\Photos\NUL", @"\\?\C:\Photos\NUL")] // a device's name
    [InlineData(@"\\?\C:\Photos\NUL\a.jpg", @"\\?\C:\Photos\NUL\a.jpg")]
    [InlineData(@"\\?\GLOBALROOT\Device\x", @"\\?\GLOBALROOT\Device\x")]
    public void APathIsKept_WithoutThePrefix_WhereItReadsAsWritten(string path, string kept)
    {
        // Review round 28, D-1 / R N-1 [×2]: without the prefix Windows' path calls read a last name's trailing dot or space
        // away ("Trips." is "Trips", beside which a twin may stand), an earlier name's one dot, a device's name; such a path
        // keeps it, as written. Told by its text (and Windows' text-only reading of a name at a drive's root).
        Assert.Equal(kept, FileMoves.KeptSpelling(path));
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
        // nothing said. 0.9.2 kept it as written, and so does this.
        using var data = new TempDir();
        using var disk = new TempDir();
        var folder = disk.Combine(odd);
        Directory.CreateDirectory(@"\\?\" + folder);
        TestImages.Write(@"\\?\" + Path.Combine(folder, "real.jpg"), 32, 24);
        if (besideATwin)
            TestImages.Write(disk.Combine("Trips", "twin.jpg"), 32, 24);
        var library = new LibraryService(data.Path);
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

    [Fact]
    public void ALibraryFolderAndTagsKeptWithThePrefix_AreKeptWithoutIt_OnceTheLibraryOpens()
    {
        // Review round 28, R F-1 (Minor): a library folder kept with \\?\ before 0.9.3 keeps its tags under that spelling;
        // added again now (without it), or a folder inside it added, or a file moved below it then added, read none of them.
        // As a library opens, its folders and tags kept with the prefix are kept without it where that reads as written
        // (KeptSpelling): one spelling at rest. Two keys of one file: the newer is kept. A folder whose other spelling the
        // library already has is left as it is; so is one that reads as another without the prefix.
        using var data = new TempDir();
        using var disk = new TempDir();
        var photos = disk.Combine("Photos");
        var both = disk.Combine("Both");
        var odd = disk.Combine("Trips.");
        Directory.CreateDirectory(photos);
        Directory.CreateDirectory(both);
        Directory.CreateDirectory(@"\\?\" + odd);
        try
        {
            var first = new LibraryService(data.Path);
            try
            {
                RootsKeptWithThePrefix.Add(first, photos, "Photos");
                RootsKeptWithThePrefix.Add(first, both, "Both");
                first.AddRoot(both, "Both too");
                RootsKeptWithThePrefix.Add(first, odd, "Trips.");
                first.SaveAnnotation(@"\\?\" + Path.Combine(photos, "a.jpg"), ["a"], "");
                first.SaveAnnotation(Path.Combine(photos, "b.jpg"), ["b-plain-older"], "");
                Thread.Sleep(20);
                first.SaveAnnotation(@"\\?\" + Path.Combine(photos, "b.jpg"), ["b-prefixed-newer"], "");
                first.SaveAnnotation(@"\\?\" + Path.Combine(photos, "c.jpg"), ["c-prefixed-older"], "");
                Thread.Sleep(20);
                first.SaveAnnotation(Path.Combine(photos, "c.jpg"), ["c-plain-newer"], "");
                first.SaveAnnotation(@"\\?\" + Path.Combine(odd, "d.jpg"), ["d"], "");
            }
            finally
            {
                first.ShutdownAsync().GetAwaiter().GetResult();
                first.Dispose();
            }

            var again = new LibraryService(data.Path);
            try
            {
                var roots = again.GetRoots().Select(r => r.Path).ToList();
                Assert.Contains(photos, roots);
                Assert.Contains(@"\\?\" + both, roots); // its other spelling is another of the library's folders: left
                Assert.Contains(both, roots);
                Assert.Contains(@"\\?\" + odd, roots); // "Trips." without the prefix is Trips: kept as written
                var tags = again.GetAllAnnotations();
                Assert.Equal(["a"], tags[Path.Combine(photos, "a.jpg")].Tags);
                Assert.Equal(["b-prefixed-newer"], tags[Path.Combine(photos, "b.jpg")].Tags);
                Assert.Equal(["c-plain-newer"], tags[Path.Combine(photos, "c.jpg")].Tags);
                Assert.Equal(["d"], tags[@"\\?\" + Path.Combine(odd, "d.jpg")].Tags);
                Assert.DoesNotContain(tags.Keys, k => k.StartsWith(@"\\?\", StringComparison.Ordinal) && !k.Contains("Trips."));
            }
            finally
            {
                again.ShutdownAsync().GetAwaiter().GetResult();
                again.Dispose();
            }
        }
        finally
        {
            Directory.Delete(@"\\?\" + odd, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)] // the folder removed, then added again (Add folder's picker gives it with \\?\)
    [InlineData(true)] // a folder inside it added as a folder of its own
    public void ALibraryFolderKeptWithThePrefixBefore_ShowsItsTags_OnceAddedAgainTheNewWay(bool nested)
    {
        // Review round 28, R F-1: lens R's cases (a) and (b), with the library opened again first, as one made before 0.9.3
        // is: its tags show on the new folder's tiles.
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
                    Assert.True(Sta.PumpUntil(() => vm.Roots.Count == 0 && !Tiles().Any(), TimeSpan.FromSeconds(10)), "not removed");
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
    public void AFolderAddedToTheLibrary_IsKeptWithoutThePrefix()
    {
        // Review round 27, R-1: every way a folder comes into the library (Add folder, a drop, the first run) ends here: kept
        // without the prefix, it's the one spelling of its path everywhere (.NET's path calls and the shell take a long
        // path without it).
        using var data = new TempDir();
        using var disk = new TempDir();
        var folder = disk.Combine("Pictures");
        Directory.CreateDirectory(folder);
        var library = new LibraryService(data.Path);
        try
        {
            Assert.Equal(folder, library.AddRoot(@"\\?\" + folder, "Pictures").Path);
            Assert.Equal(folder, Assert.Single(library.GetRoots()).Path);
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
        // no tile read them. A folder not indexed here is built from the library folder's own spelling, as this library's
        // are; one added is kept without the prefix.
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
                Assert.Contains("should you add that folder later", Assert.Single(questions));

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
            foreach (var name in new[] { "a.jpg", "b.jpg" })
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
