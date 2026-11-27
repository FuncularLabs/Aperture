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
/// <c>\\?\D:\…</c> (0.9.3 review rounds 25–27). Added since revision 30, it's kept without the prefix; one kept with it
/// (added before) is read without it by every reader that compares or hands on its path. A delete here goes to a fake
/// shell that deletes only below the test's own folder; nothing reaches the Recycle Bin.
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
