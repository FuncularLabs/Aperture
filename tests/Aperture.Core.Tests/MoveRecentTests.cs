using System.Windows.Threading;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// Move to's recent folders on the grid (0.9.3 item 2; Paul: "Keep an easy, obvious way to drop back to the plain Windows
/// folder picker. The first move, when there's no history yet, goes straight to the picker"). A real view model on a real
/// library of real files; the picker, the question and the summary are its seams, the history an in-memory store.
/// </summary>
public class MoveRecentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private sealed class Fixture : IDisposable
    {
        public TempDir Data { get; } = new();
        public TempDir Photos { get; } = new();
        public TempDir Outside { get; } = new();
        public LibraryService Library { get; }
        public AppPrefsStore Store { get; }
        public MainViewModel Vm { get; }
        public string? Chosen { get; set; }
        public int Picked { get; private set; }
        public bool Yes { get; set; } = true;
        public List<string> Questions { get; } = [];
        public List<string> Summaries { get; } = [];

        public Fixture(AppPrefsStore? store = null)
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            foreach (var name in new[] { "a.jpg", "b.jpg" })
                TestImages.Write(Photos.Combine("Photos", name), 32, 24);
            TestImages.Write(Photos.Combine("Photos", "Trips", "t.jpg"), 32, 24);
            Library = new LibraryService(Data.Path);
            Library.IndexRoot(Library.AddRoot(Photos.Combine("Photos"), "Photos"));
            Store = store ?? AppPrefsStore.InMemory();
            Vm = NewVm(Library, Store);
            Assert.True(Sta.PumpUntil(() => Vm.LoadedItemCount is not null && !Vm.IsLoadingView && Tiles.Count >= 2, Wait));
        }

        public MainViewModel NewVm(LibraryService library, AppPrefsStore store) => new(library, new ThumbnailService(library))
        {
            Prefs = store,
            PickMoveDestination = _ =>
            {
                Picked++;
                return Chosen;
            },
            ConfirmMove = question =>
            {
                Questions.Add(question);
                return Yes;
            },
            ShowMoveSummary = Summaries.Add,
        };

        public string Trips => Photos.Combine("Photos", "Trips");

        public List<TileVm> Tiles => Vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];

        public TileVm Tile(string name) => Tiles.First(t => t.FileName == name && Path.GetDirectoryName(t.FullPath) == Photos.Combine("Photos"));

        public void Remember(params string[] folders)
        {
            var now = DateTime.UtcNow.Ticks;
            foreach (var folder in folders)
                Store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, folder, now++) });
        }

        public IReadOnlyList<string> History => [.. Store.Current.MoveDestinations.Select(d => d.Path)];

        public void PickAndMove(string? folder, string tile)
        {
            Chosen = folder;
            Vm.MoveToCommand.Execute(Tile(tile));
            Assert.True(Sta.PumpUntil(() => !Vm.IsMoving, Wait), "still moving");
        }

        public void Select(params string[] names) => Vm.SetSelectedItems(names.Select(Tile).ToList());

        public void MoveToRecent(string folder, string tile)
        {
            Vm.MoveToFolderCommand.Execute(new MoveToChoice(Tile(tile), folder));
            Assert.True(Sta.PumpUntil(() => !Vm.IsMoving, Wait), "still moving");
        }

        public void Dispose()
        {
            Vm.PrepareForClose();
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Outside.Dispose();
            Photos.Dispose();
            Data.Dispose();
        }
    }

    [Fact]
    public void WithNoHistory_MoveToPicksAtOnce()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            Assert.Empty(f.Vm.MoveChoices(f.Tile("a.jpg")));

            f.PickAndMove(f.Trips, "a.jpg");

            Assert.Equal(1, f.Picked);
            Assert.True(File.Exists(Path.Combine(f.Trips, "a.jpg")));
        });
    }

    [Fact]
    public void AMoveThatMovedAFile_IsRemembered_AppWide()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();

            f.PickAndMove(f.Trips, "a.jpg");

            Assert.Equal([f.Trips], f.History);
            var choice = Assert.Single(f.Vm.MoveChoices(f.Tile("b.jpg")));
            Assert.Equal((f.Trips, "Trips"), (choice.Path, choice.Label));
            // Another library's view on the app's one store (a switch): the same history.
            using var otherData = new TempDir();
            using var other = new LibraryService(otherData.Path);
            var vm2 = f.NewVm(other, f.Store);
            try
            {
                Assert.Equal([f.Trips], vm2.Prefs.Current.MoveDestinations.Select(d => d.Path));
            }
            finally
            {
                vm2.PrepareForClose();
                other.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void AMoveThatMovedNothing_OrWasCancelled_RemembersNothing()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();

            f.PickAndMove(null, "a.jpg"); // the picker cancelled
            f.PickAndMove(f.Photos.Combine("Photos"), "a.jpg"); // already there: nothing moved
            f.Yes = false;
            f.PickAndMove(f.Outside.Path, "a.jpg"); // the question answered No

            Assert.Empty(f.History);
            Assert.Single(f.Questions);
        });
    }

    [Fact]
    public void AMoveThatMovedSomeOfItsFiles_IsRemembered()
    {
        // Review round 11, D N-1 (R2: "a move that moves at least one file"): b's name is taken there, a moves.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            TestImages.Write(Path.Combine(f.Trips, "b.jpg"), 32, 24);
            f.Select("a.jpg", "b.jpg");

            f.PickAndMove(f.Trips, "a.jpg");

            Assert.StartsWith("Moved 1 of 2 files", Assert.Single(f.Summaries), StringComparison.Ordinal);
            Assert.Equal([f.Trips], f.History);
        });
    }

    [Theory]
    [InlineData(new[] { MoveOutcome.Moved }, true)]
    [InlineData(new[] { MoveOutcome.MovedTagsBehind }, true)] // moved, its tags left under the old path: it took a file
    [InlineData(new[] { MoveOutcome.NameTaken, MoveOutcome.Moved }, true)]
    [InlineData(new[] { MoveOutcome.NameTaken, MoveOutcome.InUse }, false)]
    [InlineData(new[] { MoveOutcome.DestinationGone }, false)]
    [InlineData(new MoveOutcome[0], false)]
    public void AMoveTookAFile_WhenAnyFileWentThere(MoveOutcome[] outcomes, bool took) =>
        Assert.Equal(took, MainViewModel.TookAFile([.. outcomes.Select((o, i) => new FileMove($@"C:\a\{i}.jpg", $@"C:\b\{i}.jpg", o))]));

    [Fact]
    public void ARecentFolder_MovesThere_AskingAsAPickedOneWould()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Remember(f.Outside.Path);

            f.MoveToRecent(f.Outside.Path, "a.jpg");

            Assert.Equal(0, f.Picked);
            Assert.Contains("isn't in any of your libraries", Assert.Single(f.Questions), StringComparison.Ordinal); // 0.9.2 M2's question
            Assert.True(File.Exists(Path.Combine(f.Outside.Path, "a.jpg")));
            Assert.Equal(2, f.Store.Current.MoveDestinations.Single().Uses);
        });
    }

    [Fact]
    public void ARecentFoldersNameCheck_IsOffTheUiThread()
    {
        // Review round 18, R F-1: Windows' read of a recent folder's name reads the disk for a ~ in it (a NAS away: 42 s);
        // it runs with the look, off the UI thread: the command returns at once while it's held.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Remember(f.Trips);
            using var held = new ManualResetEventSlim();
            f.Vm.ReadAsAnother = path =>
            {
                held.Wait(TimeSpan.FromSeconds(3));
                return FileMoves.NameReadAsAnother(path);
            };

            var clock = System.Diagnostics.Stopwatch.StartNew();
            f.Vm.MoveToFolderCommand.Execute(new MoveToChoice(f.Tile("a.jpg"), f.Trips));
            var returnedAfter = clock.Elapsed;
            held.Set();
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsMoving, Wait), "still moving");

            Assert.True(returnedAfter < TimeSpan.FromSeconds(1), $"the command held the window {returnedAfter}");
            Assert.True(File.Exists(Path.Combine(f.Trips, "a.jpg")));
        });
    }

    [Fact]
    public void TheLibraryClosingDuringARecentFoldersNameCheck_SaysNothing_AndDropsIt()
    {
        // Review round 19, R N-2 / D F-2: the name's read is off the UI thread too (round 18); a switch or exit begun during
        // it says nothing after it and moves nothing; the folder, read as another, is dropped all the same (the history is
        // the app's, as a gone one's is).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var odd = f.Outside.Combine("Trips.");
            f.Remember(f.Trips, odd);
            var ui = Dispatcher.CurrentDispatcher;
            f.Vm.ReadAsAnother = path =>
            {
                ui.Invoke(f.Vm.PrepareForClose);
                return FileMoves.NameReadAsAnother(path);
            };

            f.MoveToRecent(odd, "a.jpg");

            Assert.Empty(f.Summaries);
            Assert.Equal([f.Trips], f.History);
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void ARecentFolderWindowsReadsAsAnother_IsSaidAndDropped()
    {
        // Review round 17, D F-1 (and round 18, R F-1): one the load's text rules let by (or written since) is found out at
        // its use, said, and dropped: there's a way to drop it.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var odd = f.Outside.Combine("Trips.");
            f.Remember(f.Trips, odd);

            f.MoveToRecent(odd, "a.jpg");

            Assert.Equal(MainViewModel.NothingMovedInto("Trips."), Assert.Single(f.Summaries));
            Assert.Equal([f.Trips], f.History);
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderBelowANulFolder_IsMovedInto_PickedOrRecent_AndKept(bool recent)
    {
        // 0.9.4 item 9: a move into "…\NUL\Trips" works (Windows reads a device's name only as a path's last name), so it
        // isn't refused: the check reads the path as the move does. The folder is made as WSL or a Mac would, through \\?\.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var nul = f.Outside.Combine("NUL");
            var below = Path.Combine(nul, "Trips");
            Directory.CreateDirectory(@"\\?\" + below);
            try
            {
                if (recent)
                {
                    f.Remember(below);
                    f.MoveToRecent(below, "a.jpg");
                }
                else
                {
                    f.PickAndMove(below, "a.jpg");
                }

                Assert.Empty(f.Summaries);
                Assert.True(File.Exists(@"\\?\" + Path.Combine(below, "a.jpg")));
                Assert.False(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
                Assert.Equal([below], f.History);
            }
            finally
            {
                Directory.Delete(@"\\?\" + nul, recursive: true);
            }
        });
    }

    [Fact]
    public void AFolderNamedAsADevice_IsStillRefused()
    {
        // Item 9's neighbour: "…\NUL" itself is read as the device by the move too: said, nothing moved, not remembered.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var nul = f.Outside.Combine("NUL");
            var nulIsADevice = Path.GetFullPath(nul).StartsWith(@"\\.\", StringComparison.Ordinal);

            f.PickAndMove(nul, "a.jpg");

            Assert.Equal(nulIsADevice ? MainViewModel.NothingMovedInto("NUL") : "Nothing was moved: the folder “NUL” can't be reached right now (its drive or share may be away).",
                Assert.Single(f.Summaries));
            Assert.Empty(f.History);
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderPickedInTheShellsSpellingOfALongPath_IsMovedInto_AndRememberedInItsOwn(bool shortNames)
    {
        // Review round 23, R-1: the folder picker is the shell, and in Aperture.exe (not long-path aware) it gives a folder
        // of 260 characters or more in short (8.3) names, or with \\?\: Windows' path calls read the short names as long
        // ones, and the check said "Windows doesn't read the name … as it's written"; the \\?\ form was remembered as it
        // was, and dropped at the next launch. It's taken as Windows' path calls spell it.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var given = shortNames ? ShortPath.Of(f.Trips) : @"\\?\" + f.Trips;

            f.PickAndMove(given, "a.jpg");

            Assert.True(File.Exists(Path.Combine(f.Trips, "a.jpg")), string.Join(" | ", f.Summaries));
            Assert.Equal([f.Trips], f.History);
        });
    }

    [Fact]
    public void AFolderPickedInShortAndLongNames_WhoseLongNameEndsInADot_IsSaid_NotMovedIntoItsTwin()
    {
        // Review round 24, R N-2: "Trips." (made from a Mac) beside Trips, picked in short names but its own (it has none):
        // read with a trailing dot read away, the files went into Trips, and Trips was remembered. It's said, as a pick of
        // "Trips." is below 260 characters (R4), and nothing moves.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var odd = f.Outside.Combine("Trips.");
            Directory.CreateDirectory(@"\\?\" + odd);
            Directory.CreateDirectory(f.Outside.Combine("Trips"));
            try
            {
                f.PickAndMove(ShortPath.Of(f.Outside.Path) + @"\Trips.", "a.jpg");

                Assert.Equal(MainViewModel.NothingMovedInto("Trips."), Assert.Single(f.Summaries));
                Assert.Empty(f.History);
                Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
                Assert.Empty(Directory.EnumerateFiles(f.Outside.Combine("Trips")));
            }
            finally
            {
                Directory.Delete(@"\\?\" + odd, recursive: true);
            }
        });
    }

    [Fact]
    public void OnlyAFolderPicked_IsSpeltAsWindowsPathCallsSpellIt_OnTheUiThread()
    {
        // Review round 24, R N-3: the spelling reads the disk for a short name (a ~ in the path: on a share away, up to 42 s:
        // round 18, R F-1). A folder picked is spelt where it's picked; a recent one never is, there: its name is read off
        // the UI thread with its look.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var spelt = new List<string>();
            f.Vm.SpellAsPathCalls = path =>
            {
                spelt.Add(path);
                return FileMoves.AsPathCallsSpellIt(path);
            };
            f.Remember(f.Trips);

            f.MoveToRecent(f.Trips, "a.jpg");

            Assert.Empty(spelt);
            f.PickAndMove(f.Trips, "b.jpg");
            Assert.Equal([f.Trips], spelt);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderInALibraryFolderAddedInTheLongPathSpelling_IsThisLibrarys(bool recent)
    {
        // Review round 26, D-1 (Minor): a library folder added as the picker gives one of 260 characters or more (\\?\…,
        // kept so) never matched a folder spelt without the prefix: one picked (spelt so since round 23) or recent (kept so,
        // R5) asked "isn't in any of your libraries", and on Yes moved the files out of the library's rows, their tags
        // under a spelling it never reads. Compared without the prefix; the files go in under the library's own spelling,
        // and the history keeps the folder in the form it's read back in.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("Photos", "a.jpg"), 32, 24);
            TestImages.Write(photos.Combine("Photos", "b.jpg"), 32, 24);
            TestImages.Write(photos.Combine("Photos", "Trips", "t.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            var root = RootsKeptWithThePrefix.Add(library, photos.Combine("Photos"), "Photos");
            library.IndexRoot(root);
            library.SaveAnnotation(@"\\?\" + photos.Combine("Photos", "a.jpg"), ["beach"], "a note");
            var store = AppPrefsStore.InMemory();
            var questions = new List<string>();
            var summaries = new List<string>();
            var trips = photos.Combine("Photos", "Trips");
            if (recent)
                store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, trips, DateTime.UtcNow.Ticks) });
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                Prefs = store,
                PickMoveDestination = _ => @"\\?\" + trips,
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
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && Tiles().Count >= 3, Wait));
                var a = Tiles().First(t => t.FileName == "a.jpg");

                if (recent)
                    vm.MoveToFolderCommand.Execute(new MoveToChoice(a, trips));
                else
                    vm.MoveToCommand.Execute(a);
                Assert.True(Sta.PumpUntil(() => !vm.IsMoving, Wait), "still moving");

                Assert.Empty(questions); // a folder of this library: no question
                Assert.True(File.Exists(Path.Combine(trips, "a.jpg")), string.Join(" | ", summaries));
                Assert.True(library.GetAllAnnotations().ContainsKey(@"\\?\" + Path.Combine(trips, "a.jpg")),
                    "its tags read under the library folder's spelling: " + string.Join(", ", library.GetAllAnnotations().Keys));
                // …and kept without the prefix, though the folder moved into is spelt with it (review round 31, R F-2: R4).
                Assert.Equal([Path.Combine(trips, "a.jpg")], TagRowPaths(library));
                Assert.Equal([trips], store.Current.MoveDestinations.Select(d => d.Path)); // the form the load keeps
                var t = Tiles().First(x => x.FileName == "t.jpg");
                Assert.DoesNotContain(vm.MoveChoices(t), c => string.Equals(c.Path, trips, StringComparison.OrdinalIgnoreCase)); // where t.jpg is
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    // The paths the library's tags are kept under, as the table holds them (the store's reads fold the spellings together).
    private static List<string> TagRowPaths(LibraryService library)
    {
        using var conn = library.Database.OpenMetadata();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path FROM annotations;";
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths;
    }

    [Fact]
    public void ARecentFolderGone_IsSaidAndDropped_BeforeAnyQuestion()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var gone = f.Outside.Combine("Gone");
            f.Remember(f.Trips, gone);

            f.MoveToRecent(gone, "a.jpg");

            Assert.Empty(f.Questions);
            Assert.Equal("Nothing was moved: the folder “Gone” isn't there any more.", Assert.Single(f.Summaries));
            Assert.Equal([f.Trips], f.History);
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void ARecentFolderOnAShareThatCantBeReached_IsKept_AndSaid()
    {
        // Review round 5, R nit 2: a share asleep or a VPN down isn't "no longer there": said so, and kept.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var away = @"\\no-such-host.invalid\share\Trips";
            f.Remember(f.Trips, away);

            f.MoveToRecent(away, "a.jpg");

            Assert.Empty(f.Questions);
            Assert.Equal("Nothing was moved: the folder “Trips” can't be reached right now (its drive or share may be away).", Assert.Single(f.Summaries));
            Assert.Contains(away, f.History);
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void AFolderPickedOnAShareThatCantBeReached_IsKept_AndSaid()
    {
        // The move's own "the folder's gone" (every file DestinationGone) is looked at too: out of reach is kept and said so.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var away = @"\\no-such-host.invalid\share\Trips";
            f.Remember(away);

            f.PickAndMove(away, "a.jpg"); // picked, not chosen from the recent folders: no look before the move

            Assert.Contains(away, f.History);
            Assert.Equal("Nothing was moved: the folder “Trips” can't be reached right now (its drive or share may be away).", f.Summaries[^1]);
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void ARecentFolderWhoseFolderAboveIsGoneToo_IsSaidAndDropped()
    {
        // Review round 6, R F-1: "Trips 2025" renamed, so "Trips 2025\Paris" isn't there; its drive is: gone, not away.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var paris = f.Outside.Combine("Trips 2025", "Paris");
            f.Remember(paris);

            f.MoveToRecent(paris, "a.jpg");

            Assert.Empty(f.History);
            Assert.Equal("Nothing was moved: the folder “Paris” isn't there any more.", Assert.Single(f.Summaries));
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void ARecentFolderThatsALinkToAFolderDeleted_IsSaidAndDropped_BeforeAnyQuestion()
    {
        // Review round 7, D-1: a junction whose folder was deleted is gone, as a folder deleted is: no question, said, dropped.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var target = f.Outside.Combine("elsewhere", "Trips");
            Directory.CreateDirectory(target);
            var link = f.Outside.Combine("Trips");
            Junction.Create(link, target);
            f.Remember(link);
            Directory.Delete(target);

            f.MoveToRecent(link, "a.jpg");

            Assert.Empty(f.Questions);
            Assert.Empty(f.History);
            Assert.Equal("Nothing was moved: the folder “Trips” isn't there any more.", Assert.Single(f.Summaries));
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void AFolderWhoseFolderAboveGoesDuringTheMove_IsDropped()
    {
        // Review round 6, R F-1: the move's own "the folder's gone" is told the same way.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var trips = f.Outside.Combine("Trips 2025");
            var paris = Path.Combine(trips, "Paris");
            Directory.CreateDirectory(paris);
            f.Remember(paris);
            f.Library.MovingFile = _ => Directory.Move(trips, trips + " (old)");

            f.MoveToRecent(paris, "a.jpg");

            Assert.Empty(f.History);
            Assert.Contains("isn't there any more", Assert.Single(f.Summaries), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AFolderThatGoesPartwayThroughTheMove_IsDropped()
    {
        // Review round 6 (sweep 8): a folder found gone is dropped, even one that took a file before it went, as the
        // summary says it isn't there any more (R4).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var going = f.Outside.Combine("Going");
            Directory.CreateDirectory(going);
            f.Remember(going);
            var n = 0;
            f.Library.MovingFile = _ =>
            {
                if (Interlocked.Increment(ref n) == 2)
                    Directory.Move(going, going + " (old)"); // renamed after the first file went into it
            };
            f.Select("a.jpg", "b.jpg");

            f.MoveToRecent(going, "a.jpg");

            var summary = Assert.Single(f.Summaries);
            Assert.StartsWith("Moved 1 of 2 files", summary, StringComparison.Ordinal);
            Assert.Contains("• 1 — the folder isn't there any more", summary, StringComparison.Ordinal);
            Assert.Empty(f.History);
        });
    }

    [Fact]
    public void AMoveThatFoundTheFolderOutOfReach_ForSomeFiles_SaysSo()
    {
        // Review round 6, R N-2: one file no longer on disk, the other finding the folder away: each is said for what it
        // is, not "the folder isn't there any more".
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var away = @"\\no-such-host.invalid\share\Trips";
            f.Library.MovingFile = path =>
            {
                if (path.EndsWith("a.jpg", StringComparison.OrdinalIgnoreCase))
                    File.Delete(path);
            };
            f.Select("a.jpg", "b.jpg");

            f.PickAndMove(away, "a.jpg");

            var summary = Assert.Single(f.Summaries);
            Assert.Contains("• 1 — no longer on disk", summary, StringComparison.Ordinal);
            Assert.Contains("• 1 — the folder can't be reached right now (its drive or share may be away)", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("isn't there any more", summary, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void TheFolderTheFilesAreIn_IsntOffered_EvenWithTheFileGone()
    {
        // Review round 39, D N-2 (R6: "the menu doesn't touch the disk to list the folders"; R3; lens D's probe): the menu
        // reads the selection's files as the window shows them, never on disk: a tile whose file is gone (deleted in
        // Explorer) still leaves its own folder out. Read on disk, it would offer that folder (a move into it moves nothing),
        // and a share asleep would hold every right-click.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Remember(f.Photos.Combine("Photos"), f.Trips);
            var tile = f.Tile("a.jpg");
            var gone = Path.GetFullPath(tile.FullPath);
            var mine = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "aperture-tests") + Path.DirectorySeparatorChar;
            if (!gone.StartsWith(mine, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("refused: not this test's file: " + gone);
            File.Delete(gone);

            Assert.Equal([f.Trips], f.Vm.MoveChoices(tile).Select(c => c.Path));
        });
    }

    // --- 0.9.4 item 7: "Looking for …" while the folder is looked for; which library it is, off the UI thread. ---

    [Fact]
    public void WhileARecentFolderIsLookedAt_TheStatusSaysLookingForIt()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Remember(f.Trips);
            using var answer = new ManualResetEventSlim();
            f.Vm.LookAtFolder = folder =>
            {
                answer.Wait(Wait);
                return FolderLook.Of(folder);
            };

            f.Vm.MoveToFolderCommand.Execute(new MoveToChoice(f.Tile("a.jpg"), f.Trips));
            Assert.True(Sta.PumpUntil(() => f.Vm.MoveText == "Looking for “Trips”…", Wait), $"said “{f.Vm.MoveText}”");
            answer.Set();
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsMoving, Wait), "still moving");

            Assert.Equal("", f.Vm.MoveText);
            Assert.True(File.Exists(Path.Combine(f.Trips, "a.jpg")));
        });
    }

    [Fact]
    public void WhileTheOtherLibrariesAreRead_TheStatusSaysLookingForTheFolder_AndItClearsForTheQuestion()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            using var answer = new ManualResetEventSlim();
            string? saidAtTheQuestion = null;
            f.Vm.OtherLibraries = () =>
            {
                answer.Wait(Wait);
                return [];
            };
            f.Vm.ConfirmMove = _ =>
            {
                saidAtTheQuestion = f.Vm.MoveText;
                return false;
            };
            f.Chosen = f.Outside.Path;

            f.Vm.MoveToCommand.Execute(f.Tile("a.jpg"));
            Assert.True(Sta.PumpUntil(() => f.Vm.MoveText == $"Looking for “{Path.GetFileName(f.Outside.Path)}”…", Wait),
                $"said “{f.Vm.MoveText}”");
            answer.Set();
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsMoving, Wait), "still moving");

            Assert.Equal("", saidAtTheQuestion);
            Assert.Equal("", f.Vm.MoveText);
        });
    }

    [Fact]
    public void WhichLibraryTheFolderIs_IsWorkedOutOffTheUiThread()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var ui = Environment.CurrentManagedThreadId;
            var (onUi, offUi) = (0, 0);
            f.Vm.ClassifyDestination = (folder, roots, others) =>
            {
                Interlocked.Increment(ref Environment.CurrentManagedThreadId == ui ? ref onUi : ref offUi);
                return MoveDestination.Classify(folder, roots, others);
            };
            f.Remember(f.Trips);

            f.MoveToRecent(f.Trips, "a.jpg");          // this library's
            f.PickAndMove(f.Outside.Path, "b.jpg");    // none's: read again with the other libraries

            Assert.Equal(0, Volatile.Read(ref onUi));
            Assert.Equal(3, Volatile.Read(ref offUi));
            Assert.True(File.Exists(Path.Combine(f.Trips, "a.jpg")));
            Assert.True(File.Exists(f.Outside.Combine("b.jpg")));
        });
    }

    // --- 0.9.4 item 8: one retry when a share drops mid-move. ---

    [Fact]
    public void AShareThatDropsMidMove_AndAnswersAgain_TheFilesAreTriedOnceMore()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var shared = f.Outside.Combine("Shared");
            Directory.CreateDirectory(shared);
            f.Remember(shared);
            var calls = 0;
            f.Library.MovingFile = _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    Directory.Move(shared, shared + " (away)"); // the share drops before the first file
            };
            var looks = 0;
            f.Vm.LookAtFolder = folder =>
            {
                Interlocked.Increment(ref looks);
                if (Directory.Exists(shared + " (away)"))
                    Directory.Move(shared + " (away)", shared); // and answers again by the look after the move
                return FolderLook.Of(folder);
            };
            f.Select("a.jpg", "b.jpg");

            f.MoveToRecent(shared, "a.jpg");

            Assert.Empty(f.Summaries);
            Assert.Equal(4, calls); // two files, twice
            Assert.True(File.Exists(Path.Combine(shared, "a.jpg")));
            Assert.True(File.Exists(Path.Combine(shared, "b.jpg")));
            Assert.Equal([shared], f.History);
        });
    }

    [Fact]
    public void AShareThatDropsMidMove_OnlyTheFilesThatFoundItGone_AreTriedOnceMore()
    {
        // C-094-5: the first file moves before the share drops, the second finds it gone. Once the share answers again,
        // only the second is tried once more: three tries in all, not four.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var shared = f.Outside.Combine("Shared");
            Directory.CreateDirectory(shared);
            f.Remember(shared);
            var calls = 0;
            f.Library.MovingFile = _ =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                    Directory.Move(shared, shared + " (away)"); // the share drops after the first file
            };
            f.Vm.LookAtFolder = folder =>
            {
                if (Directory.Exists(shared + " (away)"))
                    Directory.Move(shared + " (away)", shared); // and answers again by the look after the move
                return FolderLook.Of(folder);
            };
            f.Select("a.jpg", "b.jpg");

            f.MoveToRecent(shared, "a.jpg");

            Assert.Empty(f.Summaries);
            Assert.Equal(3, calls); // the file that moved is not tried again
            Assert.True(File.Exists(Path.Combine(shared, "a.jpg")));
            Assert.True(File.Exists(Path.Combine(shared, "b.jpg")));
        });
    }

    [Fact]
    public void AShareThatDropsMidMove_TheFilesStillFindingItGone_AreSaidCouldntBeReached_OnceTried()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var shared = f.Outside.Combine("Shared");
            Directory.CreateDirectory(shared);
            f.Remember(shared);
            var calls = 0;
            f.Library.MovingFile = _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    Directory.Move(shared, shared + " (away)");
                else if (calls == 3)
                    Directory.Move(shared + " (away)", shared + " (away again)"); // gone again as the retry starts
            };
            f.Vm.LookAtFolder = _ => FolderPresence.There; // it answered, by the look after the move
            f.Select("a.jpg", "b.jpg");

            f.MoveToRecent(shared, "a.jpg");

            Assert.Equal(4, calls); // tried once more, not again
            Assert.Equal("Moved 0 of 2 files to “Shared”.\n\nNot moved:\n• 2 — the folder couldn't be reached as they were moved",
                Assert.Single(f.Summaries));
            Assert.Equal([shared], f.History); // there by its look: kept
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void AFolderFoundGoneAfterTheMove_IsntTriedAgain()
    {
        // Item 8's neighbour: the look after the move finds it gone, as 0.9.3 says it: no retry.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var going = f.Outside.Combine("Going");
            Directory.CreateDirectory(going);
            f.Remember(going);
            var calls = 0;
            f.Library.MovingFile = _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    Directory.Delete(going);
            };

            f.MoveToRecent(going, "a.jpg");

            Assert.Equal(1, calls);
            Assert.Contains("isn't there any more", Assert.Single(f.Summaries), StringComparison.Ordinal);
            Assert.Empty(f.History);
        });
    }

    [Fact]
    public void AFolderGoneDuringTheMove_IsDropped()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var going = f.Outside.Combine("Going");
            Directory.CreateDirectory(going);
            f.Remember(going);
            f.Library.MovingFile = _ => Directory.Delete(going);

            f.MoveToRecent(going, "a.jpg");

            Assert.Empty(f.History);
            Assert.Contains("isn't there any more", Assert.Single(f.Summaries), StringComparison.Ordinal);
        });
    }

    [ShortNamesFact]
    public void TheMenu_ListsARecentFolderInShortNamesAsWritten_NeverReadingTheDisk()
    {
        // Review round 38, D N-2 (R6: "the menu doesn't touch the disk to list the folders"; lens D's probe): a recent folder
        // in its short names, listed as written. Read through Windows' path calls, its ~ would read the disk at every
        // right-click (a share away: 42 s, review round 18, R F-2).
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("Photos", "a.jpg"), 32, 24);
            var longOne = Path.Combine(Path.GetFullPath(photos.Path), "A long folder name 2019");
            Directory.CreateDirectory(longOne);
            var shortOne = ShortPath.Of(longOne);
            Assert.Contains('~', Path.GetFileName(shortOne));
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Combine("Photos"), "Photos"));
            var store = AppPrefsStore.InMemory();
            store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, shortOne, DateTime.UtcNow.Ticks) });
            var vm = new MainViewModel(library, new ThumbnailService(library)) { Prefs = store };
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && Tiles().Count > 0, Wait));

                var choice = Assert.Single(vm.MoveChoices(Tiles().First()));

                Assert.Equal((shortOne, Path.GetFileName(shortOne)), (choice.Path, choice.Label));
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void TheLookAfterAMoveThatFoundTheFolderGone_IsOffTheUiThread()
    {
        // Review round 37, D N-2 (R4, revisions 8–9: "any file that found it gone has it looked at, off the UI thread"; lens
        // D's probe): a folder on a share that drops partway through a move; its look after the move, on the UI thread,
        // would hang the window until Windows gives up. This pins both of a recent folder's looks, the one before any
        // question and the one after the move (review round 38, R N-1: the look before alone on the UI thread is caught
        // here only); `ARecentFoldersNameCheck_IsOffTheUiThread` pins the name check the first look shares its Task.Run with.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var going = f.Outside.Combine("Going");
            Directory.CreateDirectory(going);
            f.Remember(going);
            f.Library.MovingFile = _ => Directory.Delete(going); // an empty folder of the test's own
            var ui = Dispatcher.CurrentDispatcher;
            var looks = new List<bool>();
            f.Vm.LookAtFolder = path =>
            {
                lock (looks)
                    looks.Add(ui.CheckAccess());
                return FolderLook.Of(path);
            };

            f.MoveToRecent(going, "a.jpg");

            Assert.Empty(f.History);
            lock (looks)
            {
                Assert.Equal(2, looks.Count); // before any question, and after the move
                Assert.DoesNotContain(true, looks);
            }
        });
    }

    [Theory]
    [InlineData(FolderPresence.Gone)]
    [InlineData(FolderPresence.OutOfReach)]
    [InlineData(FolderPresence.There)]
    public void TheLibraryClosingDuringARecentFoldersLook_MovesNothing_AndSaysNothing(FolderPresence found)
    {
        // The author's sweep 13 (review round 11): a switch or exit begun while a recent folder is looked at: nothing said
        // after it, nothing moved.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Remember(f.Trips); // a folder of the library: no question would be asked
            var ui = Dispatcher.CurrentDispatcher;
            f.Vm.LookAtFolder = _ =>
            {
                ui.Invoke(f.Vm.PrepareForClose);
                return found;
            };

            f.MoveToRecent(f.Trips, "a.jpg");

            Assert.Empty(f.Summaries);
            Assert.Empty(f.Questions);
            Assert.True(File.Exists(f.Photos.Combine("Photos", "a.jpg")));
        });
    }

    [Fact]
    public void AMoveFinishingDuringASwitch_IsRemembered_ButSaysNothingAfter()
    {
        // The author's sweep 13 (review round 11): remembered (R2), but nothing said or read after it: the window is going.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            TestImages.Write(Path.Combine(f.Trips, "b.jpg"), 32, 24); // b's name taken there: a summary would be said
            var ui = Dispatcher.CurrentDispatcher;
            var n = 0;
            f.Library.MovingFile = _ =>
            {
                if (Interlocked.Increment(ref n) == 1)
                    ui.Invoke(f.Vm.PrepareForClose); // the switch begins as the first file moves
            };
            f.Select("a.jpg", "b.jpg");

            f.PickAndMove(f.Trips, "a.jpg");

            Assert.Equal([f.Trips], f.History);
            Assert.Empty(f.Summaries);
        });
    }

    [Fact]
    public void WhileMoving_MoveToAndDelete_AreUnavailable()
    {
        // X8 (review round 14, D F3): a recent folder too, not the item alone.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Remember(f.Trips);
            var tile = f.Tile("b.jpg");
            bool? available = null;
            f.Library.MovingFile = _ => available ??= f.Vm.MoveToFolderCommand.CanExecute(new MoveToChoice(tile, f.Trips))
                                                      || f.Vm.MoveToCommand.CanExecute(tile) || f.Vm.DeleteCommand.CanExecute(tile);

            f.MoveToRecent(f.Trips, "a.jpg");

            Assert.False(available);
        });
    }

    [Fact]
    public void AMoveFinishingDuringASwitch_IsRemembered()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var ui = Dispatcher.CurrentDispatcher;
            f.Library.MovingFile = _ => ui.Invoke(f.Vm.PrepareForClose); // the switch begins as the file moves

            f.PickAndMove(f.Trips, "a.jpg");

            Assert.True(File.Exists(Path.Combine(f.Trips, "a.jpg")));
            Assert.Equal([f.Trips], f.History);
        });
    }

    [Fact]
    public void TheFolderTheFilesAreIn_IsntOffered()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Remember(f.Photos.Combine("Photos"), f.Trips);

            Assert.Equal([f.Trips], f.Vm.MoveChoices(f.Tile("a.jpg")).Select(c => c.Path));
        });
    }

    [Fact]
    public void ASelectionInTwoFolders_IsOfferedBoth()
    {
        // Review round 9, D N-2 (R3): only the folder every file is already in is left out; files in two folders aren't all
        // in either.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var photos = f.Photos.Combine("Photos");
            f.Remember(photos, f.Trips);
            Assert.True(Sta.PumpUntil(() => f.Tiles.Any(t => t.FileName == "t.jpg"), Wait));
            var inTrips = f.Tiles.First(t => t.FileName == "t.jpg");
            f.Vm.SetSelectedItems(new[] { f.Tile("a.jpg"), inTrips });

            Assert.Equal([f.Trips, photos], f.Vm.MoveChoices(f.Tile("a.jpg")).Select(c => c.Path));
        });
    }

    [Fact]
    public void TwoRecentFoldersOfOneName_AreToldApart()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var a = f.Outside.Combine("A", "Pictures");
            var dropbox = f.Outside.Combine("Dropbox", "Pictures");
            f.Remember(a, dropbox, f.Trips);

            var labels = f.Vm.MoveChoices(f.Tile("a.jpg")).ToDictionary(c => c.Path, c => c.Label);

            Assert.Equal("Pictures (A)", labels[a]);
            Assert.Equal("Pictures (Dropbox)", labels[dropbox]);
            Assert.Equal("Trips", labels[f.Trips]);
        });
    }

    [Fact]
    public void AViewWithoutTheAppsStore_WritesNoFile()
    {
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var library = new LibraryService(data.Path);
            var vm = new MainViewModel(library, new ThumbnailService(library));
            try
            {
                Assert.Null(vm.Prefs.FilePath); // in memory until the app gives it the file's store
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }
}
