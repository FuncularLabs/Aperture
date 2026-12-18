using System.Windows.Threading;
using Aperture.App;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Indexing;
using Aperture.Core.Library;
using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// Delete on the grid (0.9.3 item 3; Paul: "By default it sends items to the Recycle Bin and shows a confirmation/warning
/// with a "Never ask again" checkbox. … Permanent delete always shows a confirmation/warning that can't be turned off").
/// A real view model on a real library of real files; the question, the summary and the deleter are its seams (the
/// deleter here deletes for real, permanently, whatever it's asked: never the Recycle Bin).
/// </summary>
public class DeleteFilesTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const int InUseHr = unchecked((int)0x80270027);

    private sealed class FakeShell : IShellDelete
    {
        public List<(IReadOnlyList<string> Paths, bool Recycle)> Calls { get; } = [];
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Kept { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ManualResetEventSlim? Hold { get; set; }

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            Calls.Add((paths, recycle));
            Hold?.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            return new ShellDeleteRun([.. paths.Select(p =>
            {
                if (Busy.Contains(p))
                    return new ShellItemResult(p, InUseHr, false);
                if (Kept.Contains(p))
                    return new ShellItemResult(p, 0x00270005, false); // skipped: a No at Windows' warning
                File.Delete(p);
                return new ShellItemResult(p, 0x00270008, false);
            })], Aborted: Busy.Count + Kept.Count > 0);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TempDir Data { get; } = new();
        public TempDir Photos { get; } = new();
        public LibraryService Library { get; }
        public AppPrefsStore Store { get; } = AppPrefsStore.InMemory();
        public FakeShell Shell { get; } = new();
        public MainViewModel Vm { get; }
        public List<DeleteQuestion> Questions { get; } = [];
        public DeleteAnswer Answer { get; set; } = new(Go: true, NeverAsk: false);
        public List<string> Summaries { get; } = [];
        public List<long> Indexed { get; } = [];

        public Fixture(bool nested = false, bool nestedSpelledOtherwise = false, bool nestedInTheLongPathSpelling = false)
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            foreach (var name in new[] { "a.jpg", "b.jpg", "c.jpg" })
                TestImages.Write(Photos.Combine("Photos", name), 32, 24);
            TestImages.Write(Photos.Combine("Photos", "Trips", "t.jpg"), 32, 24);
            Library = new LibraryService(Data.Path);
            Library.IndexRoot(Library.AddRoot(Photos.Combine("Photos"), "Photos"));
            if (nested)
            {
                var trips = Photos.Combine("Photos", "Trips");
                Library.IndexRoot(nestedInTheLongPathSpelling
                    ? RootsKeptWithThePrefix.Add(Library, trips, "Trips")
                    : Library.AddRoot(nestedSpelledOtherwise ? trips.ToUpperInvariant() : trips, "Trips"));
            }
            Library.IndexStarting = root => Indexed.Add(root.Id);
            Vm = new MainViewModel(Library, new ThumbnailService(Library))
            {
                Prefs = Store,
                Deleter = Shell,
                ConfirmDelete = question =>
                {
                    Questions.Add(question);
                    return Answer;
                },
                ShowDeleteSummary = Summaries.Add,
            };
            Assert.True(Sta.PumpUntil(() => Vm.LoadedItemCount is not null && !Vm.IsLoadingView && Tiles.Count >= 4, Wait));
        }

        public List<TileVm> Tiles => Vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];

        public TileVm Tile(string name) => Tiles.First(t => t.FileName == name);

        public string PathOf(string name) => name == "t.jpg" ? Photos.Combine("Photos", "Trips", name) : Photos.Combine("Photos", name);

        public void Select(params string[] names) => Vm.SetSelectedItems(names.Select(Tile).ToList());

        // F5, and the grid rebuilt from that read. The rebuild is debounced and computed off the UI thread, so a fixed wait
        // read the grid as it was before the delete when a busy library held the pool's few threads (0.9.3's release job;
        // here with DOTNET_PROCESSOR_COUNT=2).
        public void ReadAgain()
        {
            var applied = 0;
            void Count() => applied++;
            Vm.ViewApplied += Count;
            try
            {
                Vm.RefreshView();
                Assert.True(Sta.PumpUntil(() => applied > 0 && !Vm.IsLoadingView, Wait), "the grid wasn't rebuilt from the read");
            }
            finally
            {
                Vm.ViewApplied -= Count;
            }
        }

        public void Delete(string tile, bool permanent = false)
        {
            (permanent ? Vm.DeletePermanentlyCommand : Vm.DeleteCommand).Execute(Tile(tile));
            Assert.True(Sta.PumpUntil(() => !Vm.IsDeleting, Wait), "still deleting");
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(150));
        }

        public void Dispose()
        {
            Vm.PrepareForClose();
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Photos.Dispose();
            Data.Dispose();
        }
    }

    [Fact]
    public void Delete_Asks_ThenRecycles_TheSelection()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Select("a.jpg", "b.jpg");

            f.Delete("a.jpg");

            var question = Assert.Single(f.Questions);
            Assert.False(question.Permanent);
            Assert.Equal("Move 2 files to the Recycle Bin?", question.Text);
            var call = Assert.Single(f.Shell.Calls);
            Assert.True(call.Recycle);
            Assert.Equal([f.PathOf("a.jpg"), f.PathOf("b.jpg")], call.Paths.Order());
            Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName is "a.jpg" or "b.jpg"), Wait));
            Assert.Contains(f.Tiles, t => t.FileName == "c.jpg");
            Assert.Empty(f.Summaries);
        });
    }

    [Fact]
    public void OneFile_IsNamedInTheQuestion()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();

            f.Delete("a.jpg");
            f.Delete("b.jpg", permanent: true);

            Assert.Equal("Move “a.jpg” to the Recycle Bin?", f.Questions[0].Text);
            Assert.Equal("Permanently delete “b.jpg”? This can't be undone.", f.Questions[1].Text);
        });
    }

    [Fact]
    public void ACancelledQuestion_DeletesNothing_AndKeepsNoTick()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Answer = new DeleteAnswer(Go: false, NeverAsk: true);

            f.Delete("a.jpg");

            Assert.Empty(f.Shell.Calls);
            Assert.True(File.Exists(f.PathOf("a.jpg")));
            Assert.True(f.Store.Current.AskBeforeDeleting); // Cancel never saves the tick
            Assert.True(f.Vm.AskBeforeDeleting);
        });
    }

    [Fact]
    public void NeverAskAgain_IsKept_WhenConfirmed_AndTheSettingBringsTheQuestionBack()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var raised = new List<string?>();
            f.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
            f.Answer = new DeleteAnswer(Go: true, NeverAsk: true);

            f.Delete("a.jpg");
            Assert.False(f.Store.Current.AskBeforeDeleting);
            Assert.False(f.Vm.AskBeforeDeleting);
            Assert.Contains(nameof(MainViewModel.AskBeforeDeleting), raised); // the ☰ menu's box follows

            f.Delete("b.jpg");
            Assert.Single(f.Questions); // not asked the second time
            Assert.False(File.Exists(f.PathOf("b.jpg")));

            f.Vm.AskBeforeDeleting = true; // the ☰ menu's "Ask before deleting"
            Assert.True(f.Store.Current.AskBeforeDeleting);
            f.Delete("c.jpg");
            Assert.Equal(2, f.Questions.Count);
        });
    }

    [Fact]
    public void APermanentDelete_AlwaysAsks_EvenWithTheQuestionOff_AndIgnoresTheTick()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Vm.AskBeforeDeleting = false;
            f.Answer = new DeleteAnswer(Go: true, NeverAsk: true);

            f.Delete("a.jpg", permanent: true);

            var question = Assert.Single(f.Questions);
            Assert.True(question.Permanent);
            Assert.False(Assert.Single(f.Shell.Calls).Recycle);
            f.Vm.AskBeforeDeleting = true;
            f.Delete("b.jpg", permanent: true);
            Assert.True(f.Store.Current.AskBeforeDeleting); // a permanent delete's answer never turns the question off
        });
    }

    [Fact]
    public void ADeleteOfSeveral_TheStatusBarSaysHowMany()
    {
        // Review round 41, D N-1 (X8: "While it runs, the status bar says 'Deleting 3 files…'"; lens D's probe): only the
        // one-file form was pinned ("Deleting “a.jpg”…"); a delete of several says how many, not the first one's name.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            using var hold = new ManualResetEventSlim();
            f.Shell.Hold = hold;
            f.Select("a.jpg", "b.jpg");
            try
            {
                f.Vm.DeleteCommand.Execute(f.Tile("a.jpg"));
                Assert.True(Sta.PumpUntil(() => f.Vm.IsDeleting, Wait));

                Assert.Equal("Deleting 2 files…", f.Vm.MoveText);
            }
            finally
            {
                hold.Set();
            }
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsDeleting, Wait), "still deleting");
        });
    }

    [Fact]
    public void AFileAlreadyGone_IsAskedAbout_AndLeavesTheGrid()
    {
        // Review round 39, D N-3 (X5: "a file already gone counts as deleted"; round 1's F6: checked by the delete, not the
        // window; lens D's probe): a file deleted outside Aperture, its tile still shown, is asked about and leaves the grid,
        // nothing said. Read on disk first, it would be dropped from the action: no question, nothing done, its tile kept.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var gone = Path.GetFullPath(f.PathOf("a.jpg"));
            var mine = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "aperture-tests") + Path.DirectorySeparatorChar;
            if (!gone.StartsWith(mine, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("refused: not this test's file: " + gone);
            File.Delete(gone);

            f.Delete("a.jpg");

            Assert.Single(f.Questions);
            Assert.True(Sta.PumpUntil(() => f.Tiles.All(t => t.FileName != "a.jpg"), Wait), "the gone file's tile stayed");
            Assert.Empty(f.Summaries);
        });
    }

    [Fact]
    public void TheDeleted_LeaveTheGridAtOnce_TheRestStay_WithASummary()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Shell.Busy.Add(f.PathOf("b.jpg"));
            f.Shell.Kept.Add(f.PathOf("c.jpg"));
            f.Select("a.jpg", "b.jpg", "c.jpg");

            f.Delete("a.jpg");

            Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName == "a.jpg"), Wait));
            Assert.Contains(f.Tiles, t => t.FileName == "b.jpg");
            Assert.Contains(f.Tiles, t => t.FileName == "c.jpg");
            Assert.Equal(
                "Deleted 1 of 3 files.\n\nNot deleted:\n• 1 — in use by another program\n• 1 — kept: you chose to keep it at Windows' warning",
                Assert.Single(f.Summaries));
        });
    }

    [Fact]
    public void ALibraryThatCantRemoveTheRowsOtherwiseThanBusy_TheDeletedLeave_AndTheRestAreSaid()
    {
        // Review round 31, R F-1 (X5): a removal of the deleted files' rows failing otherwise than busy (here a trigger that
        // refuses it, SQLite's error 19) threw out of the library's delete after Windows had deleted the files: nothing was
        // said, and the deleted file's tile stayed. The folder's run after it fails the same way (and says nothing: 0.9.2's).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5); // no retry within the test
            using (var conn = f.Library.Database.OpenMetadata())
            using (var refuse = conn.CreateCommand())
            {
                refuse.CommandText = "CREATE TRIGGER refuse BEFORE DELETE ON items BEGIN SELECT RAISE(ABORT, 'refused'); END;";
                refuse.ExecuteNonQuery();
            }
            f.Shell.Busy.Add(f.PathOf("b.jpg"));
            f.Select("a.jpg", "b.jpg");

            f.Delete("a.jpg", permanent: true);

            Assert.False(File.Exists(f.PathOf("a.jpg")));
            Assert.Equal("Deleted 1 of 2 files.\n\nNot deleted:\n• 1 — in use by another program", Assert.Single(f.Summaries));
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsLoadingView && !f.Tiles.Any(t => t.FileName == "a.jpg"), Wait), "the deleted file's tile stayed");
            f.ReadAgain();
            Assert.DoesNotContain(f.Tiles, t => t.FileName == "a.jpg");
            Assert.Contains(f.Tiles, t => t.FileName == "b.jpg");
        });
    }

    [Fact]
    public void ABusyLibrary_TheDeletedTileStaysOut_AfterAReRead_AndTheRowGoesOnceItsFree()
    {
        // Review round 1, R-2: dropped from memory only, the tile came back with the next read of the rows (F5, a run's
        // end), while the indexer held the library. The library keeps the row out of every read until a try that holds it
        // removes the row, which it does once it's free (or finds the file back or out of reach: DeleteFilesAsync's summary).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
            f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
            var held = f.Library.Database.OpenMetadata();
            using (var begin = held.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                begin.ExecuteNonQuery();
            }
            try
            {
                f.Delete("a.jpg");
                f.ReadAgain(); // F5: the rows read again, the row still there

                Assert.True(DbRows.Has(f.Library, "a.jpg"));                           // the library still has it…
                Assert.DoesNotContain(f.Tiles, t => t.FileName == "a.jpg");            // …the grid doesn't show it
            }
            finally
            {
                using var rollback = held.CreateCommand();
                rollback.CommandText = "ROLLBACK;";
                rollback.ExecuteNonQuery();
                held.Dispose();
            }

            Assert.True(Sta.PumpUntil(() => !DbRows.Has(f.Library, "a.jpg"), Wait), "the row wasn't removed once free");
            f.ReadAgain();
            Assert.DoesNotContain(f.Tiles, t => t.FileName == "a.jpg");
            Assert.Contains(f.Tiles, t => t.FileName == "b.jpg");
        });
    }

    [Fact]
    public void AFileRestored_AfterABusyDelete_ShowsAgain()
    {
        // A file deleted while the library was busy, its row removed once the library was free (nothing kept out after
        // that: DeleteFilesAsync's summary), then restored from the Recycle Bin and indexed again, shows.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
            f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
            var held = f.Library.Database.OpenMetadata();
            using (var begin = held.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                begin.ExecuteNonQuery();
            }
            try
            {
                f.Delete("a.jpg");
            }
            finally
            {
                using var rollback = held.CreateCommand();
                rollback.CommandText = "ROLLBACK;";
                rollback.ExecuteNonQuery();
                held.Dispose();
            }
            Assert.True(Sta.PumpUntil(() => !DbRows.Has(f.Library, "a.jpg"), Wait));
            f.Vm.RefreshView(); // the view reads the rows again: a.jpg's has gone

            TestImages.Write(f.PathOf("a.jpg"), 32, 24); // restored
            f.Library.IndexRoot(f.Tile("b.jpg").Row.Item.RootId is var id ? f.Library.GetRoots().Single(r => r.Id == id) : null!);
            f.Vm.RefreshView();

            Assert.True(Sta.PumpUntil(() => f.Tiles.Any(t => t.FileName == "a.jpg"), Wait), "the restored file stays hidden");
        });
    }

    // Another writer holds the library (an index run's write) until disposed.
    private static IDisposable HoldTheLibrary(LibraryService library)
    {
        var held = library.Database.OpenMetadata();
        using var begin = held.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        begin.ExecuteNonQuery();
        return new Release(held);
    }

    private sealed class Release(Microsoft.Data.Sqlite.SqliteConnection held) : IDisposable
    {
        public void Dispose()
        {
            using (var rollback = held.CreateCommand())
            {
                rollback.CommandText = "ROLLBACK;";
                rollback.ExecuteNonQuery();
            }
            held.Dispose();
        }
    }

    [Fact]
    public void AFileRestored_WhileTheLibraryIsBusy_ShowsAgain_WithoutARefresh()
    {
        // Review round 2, D-1 (a): restored before the library was free, its row was the file's own again and stayed, but
        // the view kept it out for the rest of the session (only a read without the row let it go).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
            f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
            using (HoldTheLibrary(f.Library))
            {
                f.Delete("a.jpg");
                Assert.True(Sta.PumpUntil(() => f.Tiles.All(t => t.FileName != "a.jpg"), Wait)); // the grid's rebuild lands
                TestImages.Write(f.PathOf("a.jpg"), 32, 24); // restored from the Recycle Bin
            }

            Assert.True(Sta.PumpUntil(() => f.Tiles.Any(t => t.FileName == "a.jpg"), Wait), "the restored file stays hidden");
            f.ReadAgain();
            Assert.Contains(f.Tiles, t => t.FileName == "a.jpg");
        });
    }

    [Fact]
    public void AFileRestoredAndIndexed_BeforeAnyReadWithoutIt_ShowsAgain()
    {
        // Review round 2, D-1 (b): the row went (the retry), then the file came back and its folder was indexed, with no
        // read of the library in between: the next read has the new row, and shows it. The folder's count drops meanwhile.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
            f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
            var root = f.Vm.Roots.Single();
            var before = root.Count;
            using (HoldTheLibrary(f.Library))
                f.Delete("a.jpg");
            Assert.True(Sta.PumpUntil(() => !DbRows.Has(f.Library, "a.jpg"), Wait));
            Assert.True(Sta.PumpUntil(() => root.Count == before - 1, Wait), "the folder still counts the deleted file");

            TestImages.Write(f.PathOf("a.jpg"), 32, 24);
            f.Library.IndexRoot(root.Model);
            f.Vm.RefreshView();

            Assert.True(Sta.PumpUntil(() => f.Tiles.Any(t => t.FileName == "a.jpg"), Wait), "the restored file stays hidden");
        });
    }

    [Fact]
    public void ABusyDelete_OfAFoldersOnlyFile_TakesTheFolderOutOfTheTree()
    {
        // Review round 2, D nit 4: the tree is built from the rows shown, a busy delete's kept out.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
            f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5);
            var top = f.Vm.FolderTree.Single();
            top.IsExpanded = true;
            Assert.Contains(top.Children, c => c.Name == "Trips");
            using (HoldTheLibrary(f.Library))
            {
                f.Delete("t.jpg");
                f.ReadAgain();

                Assert.True(DbRows.Has(f.Library, "t.jpg"));
                Assert.True(Sta.PumpUntil(() =>
                {
                    var again = f.Vm.FolderTree.Single();
                    again.IsExpanded = true;
                    return again.Children.All(c => c.Name != "Trips");
                }, Wait), "the tree still has the folder");
            }
        });
    }

    [Fact]
    public void ABusyDelete_TheFoldersCount_LeavesTheFileOut()
    {
        // Review round 3, D nit 2: the library's reads left a busy delete's file out, but not its folder's count.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
            f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5);
            var root = f.Vm.Roots.Single();
            var before = root.Count;
            using (HoldTheLibrary(f.Library))
            {
                f.Delete("a.jpg");

                Assert.True(DbRows.Has(f.Library, "a.jpg"));
                Assert.Equal(before - 1, f.Library.CountForRoot(root.Id));
                Assert.True(Sta.PumpUntil(() => root.Count == before - 1, Wait), $"the folder counts {root.Count}");
            }
        });
    }

    [Fact]
    public void WhenTheLibrarySaysTheRowsHaveSettled_TheFoldersCountAndTreeAreReadAgain()
    {
        // Review round 3, D nit 3: the delete itself asks for the folders' rows, tree and count, and the fixture's folder is
        // re-indexed after it (it isn't watched): those read them anyway. Once the rows settle later, the library's word is
        // what reads them again: pinned here on its own (review round 4, R F-8).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var root = f.Vm.Roots.Single();
            var before = root.Count;
            var top = f.Vm.FolderTree.Single();
            top.IsExpanded = true;
            Assert.Contains(top.Children, c => c.Name == "Trips");
            using (var conn = f.Library.Database.OpenMetadata())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM items WHERE file_name = 't.jpg';"; // as the retry does, unseen by the view
                cmd.ExecuteNonQuery();
            }

            f.Vm.DeletedRowsSettledForTests([root.Id]);

            Assert.True(Sta.PumpUntil(() => root.Count == before - 1, Wait), $"the folder counts {root.Count}");
            Assert.True(Sta.PumpUntil(() =>
            {
                var again = f.Vm.FolderTree.Single();
                again.IsExpanded = true;
                return again.Children.All(c => c.Name != "Trips");
            }, Wait), "the tree still has the folder");
            Assert.True(Sta.PumpUntil(() => f.Tiles.All(t => t.FileName != "t.jpg"), Wait), "the grid still has the file");
        });
    }

    [Fact]
    public void WhenTheRowsSettle_TheGridReadsTagsAgain_AndKeepsAnotherFiles()
    {
        // A deferred clear finishes after the delete returned. The grid reads tags again with the folders, so a path
        // whose tags have gone drops them, and another file's tags stay.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.SaveAnnotation(f.PathOf("a.jpg"), ["beach"], "a note");
            f.Library.SaveAnnotation(f.PathOf("b.jpg"), ["keep"], "stays");
            f.ReadAgain();
            Assert.Equal(["beach"], f.Tile("a.jpg").Annotation.Tags);
            Assert.Equal(["keep"], f.Tile("b.jpg").Annotation.Tags);
            using (var conn = f.Library.Database.OpenMetadata())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM annotations WHERE path = @p;";
                cmd.Parameters.AddWithValue("@p", f.PathOf("a.jpg"));
                cmd.ExecuteNonQuery();
            }

            f.Vm.DeletedRowsSettledForTests([f.Tile("a.jpg").Item.RootId]);

            Assert.True(Sta.PumpUntil(() => !f.Tile("a.jpg").HasTags && f.Tile("a.jpg").Annotation.Note == "", Wait),
                "the grid kept the old tags");
            Assert.Equal(["keep"], f.Tile("b.jpg").Annotation.Tags);
            Assert.Equal("stays", f.Tile("b.jpg").Annotation.Note);
        });
    }

    [Fact]
    public void WhenTheLibrarySaysTheRowsHaveSettled_OnAPoolThread_TheyreReadAgainOnTheUiThread()
    {
        // Review round 38, D N-1 (X5; lens D's probe): the library says so on a pool thread (a later try, the view idle); the
        // window reads the folders' rows and counts again on the UI thread, whose objects they are. The test above calls the
        // handler on the UI thread, so it passed with the hop gone too (lens D's OWN-6: the window then ends on the
        // InvalidOperationException).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var ui = Dispatcher.CurrentDispatcher;
            var root = f.Vm.Roots.Single();
            var before = root.Count;
            var offUi = 0;
            root.PropertyChanged += (_, _) =>
            {
                if (!ui.CheckAccess())
                    Interlocked.Increment(ref offUi);
            };
            f.Vm.FolderTree.CollectionChanged += (_, _) =>
            {
                if (!ui.CheckAccess())
                    Interlocked.Increment(ref offUi);
            };
            using (var conn = f.Library.Database.OpenMetadata())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM items WHERE file_name = 't.jpg';"; // as the retry does, unseen by the view
                cmd.ExecuteNonQuery();
            }

            Task.Run(() => f.Vm.DeletedRowsSettledForTests([root.Id])).Wait(); // as the library raises it

            // Said at once when anything changes off the UI thread (review round 39, R O-1: with the hop gone, the host ended
            // on the window's own throw before a slower assertion, naming no test).
            Assert.True(Sta.PumpUntil(() => root.Count == before - 1 || Volatile.Read(ref offUi) > 0, Wait), $"the folder counts {root.Count}");
            Assert.Equal(0, Volatile.Read(ref offUi));
            Sta.PumpUntil(() => Volatile.Read(ref offUi) > 0, TimeSpan.FromMilliseconds(300)); // and what follows it
            Assert.Equal(0, Volatile.Read(ref offUi));
            Assert.Equal(before - 1, root.Count);
        });
    }

    [Fact]
    public void TheDeleted_LeaveTheGrid_BeforeTheLibraryIsReadAgain()
    {
        // Review round 3, D nit 5: since every delete reads the library again, that read would drop the tiles too; but a slow
        // read (or one that fails) mustn't leave them showing. The read after the delete is held: they're gone already.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            using var gate = new ManualResetEventSlim();
            var holding = 0;
            f.Library.ReadingContents = () =>
            {
                if (Volatile.Read(ref holding) == 1)
                    gate.Wait(TimeSpan.FromSeconds(30));
            };
            try
            {
                Volatile.Write(ref holding, 1);
                f.Vm.DeleteCommand.Execute(f.Tile("a.jpg"));
                Assert.True(Sta.PumpUntil(() => !f.Vm.IsDeleting, Wait));
                Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName == "a.jpg"), TimeSpan.FromSeconds(5)),
                    "the deleted tile waits for the library's read");
            }
            finally
            {
                Volatile.Write(ref holding, 0);
                gate.Set();
            }
        });
    }

    [Fact]
    public void ABusyLibrary_StillDropsTheTiles()
    {
        // X5: the library too busy to drop the rows (another writer holds it), the files are gone all the same: the grid
        // drops them from the outcomes, not from a re-read that would bring them back.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
            using var held = f.Library.Database.OpenMetadata();
            using (var begin = held.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                begin.ExecuteNonQuery();
            }
            try
            {
                f.Delete("a.jpg");

                Assert.False(File.Exists(f.PathOf("a.jpg")));
                Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName == "a.jpg"), Wait));
                f.ReadAgain();
                Assert.DoesNotContain(f.Tiles, t => t.FileName == "a.jpg");
                Assert.Empty(f.Summaries);
            }
            finally
            {
                using var rollback = held.CreateCommand();
                rollback.CommandText = "ROLLBACK;";
                rollback.ExecuteNonQuery();
            }
        });
    }

    /// <summary>Passes reports on, and lets a test act on each first (to hold the run there).</summary>
    private sealed class WatchedProgress(IProgress<Models.IndexProgress>? inner, Action<Models.IndexProgress> first) : IProgress<Models.IndexProgress>
    {
        public void Report(Models.IndexProgress value)
        {
            first(value);
            inner?.Report(value);
        }
    }

    [Fact]
    public void ADeleteDuringARun_LeavesNoRow()
    {
        // X5 (test-plan review m6 b): a file deleted while its folder is being indexed doesn't come back as a row once the
        // runs settle. The folder isn't watched yet (the run under way watches it when done), so the delete starts its
        // next run, which reads the folder as it is after the delete.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.DeleteBusyTimeout = TimeSpan.FromSeconds(1);
            using var gate = new ManualResetEventSlim();
            using var held = new ManualResetEventSlim();
            var first = 1;
            f.Library.WrapIndexProgress = (_, inner) => new WatchedProgress(inner, p =>
            {
                if (p.Phase == Models.IndexPhase.Pruning && Interlocked.Exchange(ref first, 0) == 1)
                {
                    held.Set(); // the run has read the folder (a.jpg in it) and is about to prune
                    gate.Wait(TimeSpan.FromSeconds(30));
                }
            });
            File.SetLastWriteTimeUtc(f.PathOf("a.jpg"), DateTime.UtcNow.AddMinutes(-1)); // changed: the run reads it again
            f.Vm.StartupReconcileDelay = TimeSpan.Zero;
            f.Vm.StartBackgroundRefresh();
            Assert.True(Sta.PumpUntil(() => held.IsSet, Wait), "the run didn't reach its prune");
            var root = f.Tile("a.jpg").Item.RootId;
            f.Indexed.Clear();

            f.Delete("a.jpg");
            Assert.Contains(root, f.Indexed); // its next run started, after the delete
            gate.Set();
            Assert.True(Sta.PumpUntil(() => !f.Vm.Roots.Any(r => r.IsIndexing), Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(300));

            Assert.False(DbRows.Has(f.Library, "a.jpg"));
            Assert.DoesNotContain(f.Tiles, t => t.FileName == "a.jpg");
        });
    }

    [Fact]
    public void TagsAndNotes_Stay()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Library.SaveAnnotation(f.PathOf("a.jpg"), ["beach"], "a note");

            f.Delete("a.jpg");

            Assert.False(File.Exists(f.PathOf("a.jpg")));
            Assert.Equal(["beach"], f.Library.GetAnnotation(f.PathOf("a.jpg")).Tags); // restored from the bin, it has them
        });
    }

    [Fact]
    public void AFileShownTwice_IsDeletedOnce_AndBothRowsGo()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture(nested: true); // Trips is a folder of the library itself, inside Photos
            Assert.True(Sta.PumpUntil(() => f.Tiles.Count(t => t.FileName == "t.jpg") == 2, Wait));
            f.Vm.SetSelectedItems(f.Tiles.Where(t => t.FileName == "t.jpg").ToList());

            f.Delete("t.jpg");

            Assert.Equal("Move “t.jpg” to the Recycle Bin?", Assert.Single(f.Questions).Text);
            Assert.Equal([f.PathOf("t.jpg")], Assert.Single(f.Shell.Calls).Paths);
            Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName == "t.jpg"), Wait));
            Assert.False(DbRows.Has(f.Library, "t.jpg"));
        });
    }

    [Fact]
    public void AFileShownUnderTwoSpellingsOfItsPath_IsDeletedOnce_AndBothRowsGo()
    {
        // Review round 10, D N-2 (X5: "two spellings of its path"): the inner folder added under another spelling (a
        // case-only rename on disk since, say); the file is asked about and deleted once, and both its rows go.
        Sta.Run(() =>
        {
            using var f = new Fixture(nested: true, nestedSpelledOtherwise: true);
            Assert.True(Sta.PumpUntil(() => f.Tiles.Count(t => t.FileName == "t.jpg") == 2, Wait));
            var both = f.Tiles.Where(t => t.FileName == "t.jpg").ToList();
            Assert.NotEqual(both[0].FullPath, both[1].FullPath); // two spellings of one file
            f.Vm.SetSelectedItems(both);

            f.Delete("t.jpg");

            Assert.Single(f.Questions);
            Assert.Single(Assert.Single(f.Shell.Calls).Paths);
            Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName == "t.jpg"), Wait));
            Assert.False(DbRows.Has(f.Library, "t.jpg"));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileShownUnderTheLongPathSpellingToo_IsAskedAboutAndDeletedOnce_AndBothRowsGo(bool bothSelected)
    {
        // Review round 26, R N-1 (X5: "two spellings of its path"): the inner folder added as the picker gives one of 260
        // characters or more (\\?\…, kept so): its file and the outer folder's are one, the prefix aside. Both selected, it
        // was asked about as two files and given to Windows twice; one right-clicked, the other spelling's row and tile
        // stayed (in a paused folder, a tile with no file, until its next run).
        Sta.Run(() =>
        {
            using var f = new Fixture(nested: true, nestedInTheLongPathSpelling: true);
            Assert.True(Sta.PumpUntil(() => f.Tiles.Count(t => t.FileName == "t.jpg") == 2, Wait));
            var both = f.Tiles.Where(t => t.FileName == "t.jpg").ToList();
            Assert.Contains(both, t => t.FullPath.StartsWith(@"\\?\", StringComparison.Ordinal));
            if (bothSelected)
                f.Vm.SetSelectedItems(both);

            f.Delete("t.jpg");

            Assert.Equal("t.jpg", Assert.Single(f.Questions).OnlyName);
            Assert.Single(Assert.Single(f.Shell.Calls).Paths);
            Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName == "t.jpg"), Wait));
            Assert.False(DbRows.Has(f.Library, "t.jpg"));
        });
    }

    [Fact]
    public void ADeletedFilesFolderPaused_IsLeftPaused()
    {
        // Review round 10, D N-1 (X5: "neither watched nor paused"): a folder paused at its online-only question stays
        // paused after a delete in it, no run started (Move's sibling: MoveFilesTests.AMovedFolderPaused_IsLeftPaused).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var offline = f.Photos.Combine("Photos", "c1.jpg");
            TestImages.Write(offline, 32, 24);
            File.SetAttributes(offline, FileAttributes.Offline);
            var root = f.Vm.Roots.Single();
            f.Vm.ShowOnlineOnlyDialog = _ =>
            {
                f.Vm.PauseRootIndexCommand.Execute(root); // paused at its question
                return new OnlineOnlyAnswer(OnlineOnlyChoice.Skip, Remember: false);
            };
            f.Vm.ResumeRootIndexCommand.Execute(root); // a run, which asks about c1.jpg and is paused there
            Assert.True(Sta.PumpUntil(() => root.IsPaused && !f.Vm.IsIndexing, Wait), "not paused");
            f.Indexed.Clear();

            f.Delete("a.jpg");
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(500)); // time for a run to start, were one asked for

            Assert.False(File.Exists(f.PathOf("a.jpg")));
            Assert.DoesNotContain(root.Id, f.Indexed);
            Assert.True(root.IsPaused);
        });
    }

    [Fact]
    public void AfterADelete_AWatchedFolder_FollowsByItsWatcher()
    {
        // Review round 11, R N-1 (X5: "neither watched nor paused"; Move's sibling:
        // MoveFilesTests.AfterAMove_AWatchedFolder_FollowsByItsWatcher): no run is started by the delete itself. The
        // watcher's own run, which starts the same way, waits past the test (review round 12, R N-1: asserted inside its
        // half-second, the test leaned on the delete being quicker).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var root = f.Vm.Roots.Single();
            f.Library.WatchDebounceMs = 60_000;
            f.Library.Watch(root.Model);
            f.Indexed.Clear();

            f.Delete("a.jpg");
            Sta.PumpUntil(() => false, TimeSpan.FromSeconds(1)); // longer than the watcher's usual wait, and the delete's tail

            Assert.False(File.Exists(f.PathOf("a.jpg")));
            Assert.DoesNotContain(root.Id, f.Indexed);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileShownTwice_BothItsFolders_AreReadAgain_AndBothTilesGoAtOnce(bool spelledOtherwise)
    {
        // Review round 11, R N-2 (X5): every folder that showed the file is counted and indexed again, not only the one
        // whose tile was acted on; and both tiles leave the grid at once, the library's read after the delete held.
        Sta.Run(() =>
        {
            using var f = new Fixture(nested: true, nestedSpelledOtherwise: spelledOtherwise);
            Assert.True(Sta.PumpUntil(() => f.Tiles.Count(t => t.FileName == "t.jpg") == 2, Wait));
            var both = f.Tiles.Where(t => t.FileName == "t.jpg").ToList();
            var folders = both.Select(t => t.Item.RootId).Distinct().ToList();
            Assert.Equal(2, folders.Count);
            f.Vm.SetSelectedItems(both);
            f.Indexed.Clear();
            using var gate = new ManualResetEventSlim();
            var holding = 1;
            f.Library.ReadingContents = () =>
            {
                if (Volatile.Read(ref holding) == 1)
                    gate.Wait(TimeSpan.FromSeconds(30));
            };
            try
            {
                f.Vm.DeleteCommand.Execute(both[0]);
                Assert.True(Sta.PumpUntil(() => !f.Vm.IsDeleting, Wait));
                Assert.True(Sta.PumpUntil(() => !f.Tiles.Any(t => t.FileName == "t.jpg"), TimeSpan.FromSeconds(5)),
                    "a tile of the file waits for the library's read");
            }
            finally
            {
                Volatile.Write(ref holding, 0);
                gate.Set();
            }

            Assert.True(Sta.PumpUntil(() => folders.All(id => f.Indexed.Contains(id)), Wait),
                "a folder that showed the file wasn't indexed again");
        });
    }

    [Fact]
    public void AfterADelete_AnUnwatchedFolderIsReindexed()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var root = f.Tile("a.jpg").Item.RootId;
            f.Indexed.Clear();

            f.Delete("a.jpg");

            Assert.True(Sta.PumpUntil(() => f.Indexed.Contains(root), Wait)); // as after a move: its next run is now
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsIndexing, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));
            Assert.False(f.Library.IsWatching(root)); // re-indexed, not watched: as it was (the author's sweep 13, S18)
        });
    }

    // The author's sweep 13 over Delete (round 11): the command's own guards. A command's Execute doesn't ask CanExecute
    // (a menu item can be invoked as the state changes), so each is checked again inside.

    [Fact]
    public void ASecondDelete_WhileOneIsUnderWay_IsntStarted()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            using var hold = new ManualResetEventSlim();
            f.Shell.Hold = hold;
            try
            {
                f.Vm.DeleteCommand.Execute(f.Tile("a.jpg"));
                Assert.True(Sta.PumpUntil(() => f.Shell.Calls.Count == 1, Wait));
                f.Vm.DeleteCommand.Execute(f.Tile("b.jpg"));
                f.Vm.DeletePermanentlyCommand.Execute(f.Tile("b.jpg"));
            }
            finally
            {
                hold.Set();
            }
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsDeleting, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));

            Assert.Single(f.Questions);
            Assert.Single(f.Shell.Calls);
            Assert.True(File.Exists(f.PathOf("b.jpg")));
        });
    }

    [Fact]
    public void MoveTo_WhileADeleteIsUnderWay_IsntStarted()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var picked = 0;
            f.Vm.PickMoveDestination = _ =>
            {
                picked++;
                return null;
            };
            using var hold = new ManualResetEventSlim();
            f.Shell.Hold = hold;
            try
            {
                f.Vm.DeleteCommand.Execute(f.Tile("a.jpg"));
                Assert.True(Sta.PumpUntil(() => f.Shell.Calls.Count == 1, Wait));
                f.Vm.MoveToCommand.Execute(f.Tile("b.jpg"));
                Assert.False(f.Vm.IsMoving);
                // Unavailable as well, both ways in (X8; review round 14, D F3): the item, and a recent folder.
                Assert.False(f.Vm.MoveToCommand.CanExecute(f.Tile("b.jpg")));
                Assert.False(f.Vm.MoveToFolderCommand.CanExecute(new MoveToChoice(f.Tile("b.jpg"), @"C:\Trips")));
            }
            finally
            {
                hold.Set();
            }
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsDeleting, Wait));

            Assert.Equal(0, picked);
        });
    }

    [Fact]
    public void ADelete_AsTheLibraryCloses_IsntStarted()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var a = f.Tile("a.jpg");
            f.Vm.PrepareForClose(); // a switch or exit has begun

            f.Vm.DeleteCommand.Execute(a);
            f.Vm.DeletePermanentlyCommand.Execute(a);
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));

            Assert.Empty(f.Questions);
            Assert.Empty(f.Shell.Calls);
            Assert.True(File.Exists(f.PathOf("a.jpg")));
        });
    }

    [Fact]
    public void TheLibraryClosingDuringTheQuestion_DeletesNothing()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Vm.ConfirmDelete = _ =>
            {
                f.Vm.PrepareForClose(); // a switch or exit begins while the question is up
                return new DeleteAnswer(Go: true, NeverAsk: false);
            };

            f.Vm.DeleteCommand.Execute(f.Tile("a.jpg"));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));

            Assert.Empty(f.Shell.Calls);
            Assert.True(File.Exists(f.PathOf("a.jpg")));
        });
    }

    [Fact]
    public void TheLibraryClosingDuringTheDelete_SaysNothingAfter_AndStartsNoRun()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            using var hold = new ManualResetEventSlim();
            f.Shell.Hold = hold;
            f.Shell.Busy.Add(f.PathOf("b.jpg")); // a summary would be shown: one in use
            f.Select("a.jpg", "b.jpg");
            f.Indexed.Clear();
            try
            {
                f.Vm.DeleteCommand.Execute(f.Tile("a.jpg"));
                Assert.True(Sta.PumpUntil(() => f.Shell.Calls.Count == 1, Wait));
                f.Vm.PrepareForClose(); // a switch or exit begins as Windows deletes
            }
            finally
            {
                hold.Set();
            }
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsDeleting, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(300));

            Assert.Empty(f.Summaries);
            Assert.Empty(f.Indexed);
        });
    }

    [Fact]
    public void WhileDeleting_DeleteAndMoveAreUnavailable()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            using var hold = new ManualResetEventSlim();
            f.Shell.Hold = hold;
            var a = f.Tile("a.jpg");
            var b = f.Tile("b.jpg");

            f.Vm.DeleteCommand.Execute(a);
            Assert.True(Sta.PumpUntil(() => f.Vm.IsDeleting, Wait));

            Assert.False(f.Vm.DeleteCommand.CanExecute(b));
            Assert.False(f.Vm.DeletePermanentlyCommand.CanExecute(b));
            Assert.False(f.Vm.MoveToCommand.CanExecute(b));
            Assert.Equal("Deleting “a.jpg”…", f.Vm.MoveText);
            hold.Set();
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsDeleting, Wait));
            Assert.True(f.Vm.DeleteCommand.CanExecute(b));
            Assert.Equal("", f.Vm.MoveText);
        });
    }

    [Fact]
    public void WhileMoving_DeleteIsUnavailable()
    {
        // X8's other half (review round 4, D nit 3d): Delete during a move.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            using var hold = new ManualResetEventSlim();
            f.Library.MovingFile = _ => hold.Wait(TimeSpan.FromSeconds(30));
            f.Vm.PickMoveDestination = _ => f.Photos.Combine("Photos", "Trips");
            f.Vm.ShowMoveSummary = _ => { };
            var b = f.Tile("b.jpg");

            f.Vm.MoveToCommand.Execute(f.Tile("a.jpg"));
            Assert.True(Sta.PumpUntil(() => f.Vm.IsMoving, Wait));

            Assert.False(f.Vm.DeleteCommand.CanExecute(b));
            Assert.False(f.Vm.DeletePermanentlyCommand.CanExecute(b));
            f.Vm.DeleteCommand.Execute(b); // as a key would, past the menu: nothing
            Assert.Empty(f.Questions);
            hold.Set();
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsMoving, Wait));
            Assert.True(f.Vm.DeleteCommand.CanExecute(b));
            Assert.Empty(f.Shell.Calls);
        });
    }

    [Fact]
    public void AViewWithoutTheAppsDeleter_DeletesNothing()
    {
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            var a = photos.Combine("a.jpg");
            TestImages.Write(a, 16, 12);
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Path, "Photos"));
            var summaries = new List<string>();
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                ConfirmDelete = _ => new DeleteAnswer(true, false),
                ShowDeleteSummary = summaries.Add,
            };
            try
            {
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true, Wait));
                Assert.Same(FileDeleter.Refusing, vm.Deleter); // until the app gives it Windows' (X10)

                vm.DeleteCommand.Execute(vm.ItemsView!.Cast<object>().OfType<TileVm>().Single());
                Assert.True(Sta.PumpUntil(() => summaries.Count > 0, Wait));

                Assert.True(File.Exists(a));
                Assert.Contains("couldn't be deleted", summaries[0], StringComparison.Ordinal);
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void AFileThatCantBeReached_StaysInTheGrid_AndIsSaid()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var trips = f.Photos.Combine("Photos", "Trips");
            f.Library.ReadAttributes = path => path.StartsWith(trips, StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("The network path was not found.") // its drive away
                : File.GetAttributes(path);

            f.Delete("t.jpg");

            Assert.Equal("Deleted 0 of 1 file.\n\nNot deleted:\n• 1 — couldn't be reached: its drive or share may be away", Assert.Single(f.Summaries));
            Assert.Contains(f.Tiles, x => x.FileName == "t.jpg");
            Assert.True(DbRows.Has(f.Library, "t.jpg"));
            Assert.Empty(f.Shell.Calls);
        });
    }

    [Theory]
    [InlineData(DeleteOutcome.Unreachable, "couldn't be reached: its drive or share may be away")]
    [InlineData(DeleteOutcome.InUse, "in use by another program")]
    [InlineData(DeleteOutcome.AccessDenied, "Windows didn't allow it")]
    [InlineData(DeleteOutcome.Kept, "kept: you chose to keep it at Windows' warning")]
    [InlineData(DeleteOutcome.TooLong, "its path is too long")]
    [InlineData(DeleteOutcome.Stopped, "not reached: Aperture stopped the delete")]
    [InlineData(DeleteOutcome.NameReadAsAnother, "Windows reads its path as another file's, so it wasn't touched")]
    [InlineData(DeleteOutcome.NotDeleted, "couldn't be deleted")]
    public void EachReason_IsSaid(DeleteOutcome outcome, string reason)
    {
        var summary = MainViewModel.DeleteSummary([new FileDelete(@"C:\a.jpg", DeleteOutcome.Deleted), new FileDelete(@"C:\b.jpg", outcome)]);

        Assert.Equal($"Deleted 1 of 2 files.\n\nNot deleted:\n• 1 — {reason}", summary);
        Assert.Null(MainViewModel.DeleteSummary([new FileDelete(@"C:\a.jpg", DeleteOutcome.Deleted)]));
    }

    [Fact]
    public void TheSummary_CountsTheFilesOfEachReason()
    {
        // Review round 42, D F-2 (X5: "a summary says how many and why, per file"): every summary asserted had at most one
        // file a reason; a count of one for each (lens D's OWN-4) passed. Two in use and one kept, of four: "• 2", not "• 1".
        var summary = MainViewModel.DeleteSummary([
            new FileDelete(@"C:\a.jpg", DeleteOutcome.Deleted),
            new FileDelete(@"C:\b.jpg", DeleteOutcome.InUse),
            new FileDelete(@"C:\c.jpg", DeleteOutcome.InUse),
            new FileDelete(@"C:\d.jpg", DeleteOutcome.Kept),
        ]);

        Assert.Equal("Deleted 1 of 4 files.\n\nNot deleted:\n• 2 — in use by another program\n"
                     + "• 1 — kept: you chose to keep it at Windows' warning", summary);
    }
}
