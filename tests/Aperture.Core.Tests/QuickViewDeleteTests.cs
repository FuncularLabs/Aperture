using System.Windows.Input;
using System.Windows.Threading;
using Aperture.App;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.4 items 1–3: Del and Shift+Del in the grid and in quick view; Delete in quick view and the Preview pane acts on the
/// item shown; after a delete quick view shows the next item, the one before at the end, or closes. A real library and
/// view model; the keys through the real window, off screen. The deleter is a fake that deletes the test's own files.
/// </summary>
public class QuickViewDeleteTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const int InUseHr = unchecked((int)0x80270027);

    private sealed class FakeShell : IShellDelete
    {
        public List<(List<string> Paths, bool Recycle, string? ShownThen)> Calls { get; } = [];
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string?>? Shown { get; set; }

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            Calls.Add(([.. paths], recycle, Shown?.Invoke()));
            return new ShellDeleteRun([.. paths.Select(p =>
            {
                if (Busy.Contains(p))
                    return new ShellItemResult(p, InUseHr, false);
                File.Delete(p);
                return new ShellItemResult(p, 0x00270008, false);
            })], Aborted: Busy.Count > 0);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TempDir Data { get; } = new();
        public TempDir Photos { get; } = new();
        public LibraryService Library { get; }
        public Models.Root Root { get; }
        public FakeShell Shell { get; } = new();
        public MainViewModel Vm { get; }
        public bool Go { get; set; } = true;
        public List<DeleteQuestion> Questions { get; } = [];

        // Newest first in the order given.
        public Fixture(params string[] names)
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var when = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            foreach (var name in names)
            {
                if (name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                    File.WriteAllBytes(Photos.Combine(name), [0, 0, 0, 24, 0x66, 0x74, 0x79, 0x70]);
                else
                    TestImages.Write(Photos.Combine(name), 32, 24);
                File.SetLastWriteTimeUtc(Photos.Combine(name), when);
                when = when.AddHours(-1);
            }
            Library = new LibraryService(Data.Path);
            Root = Library.AddRoot(Photos.Path, "Photos");
            Library.IndexRoot(Root);
            Vm = new MainViewModel(Library, new ThumbnailService(Library))
            {
                Deleter = Shell,
                ConfirmDelete = q =>
                {
                    Questions.Add(q);
                    return new DeleteAnswer(Go, NeverAsk: false);
                },
                ShowDeleteSummary = _ => { },
                DecodeQuickLookVideo = (_, _, _) => null,
            };
            Shell.Shown = () => Vm.QuickLookPath;
            Assert.True(Sta.PumpUntil(() => !Vm.IsLoadingView && Tiles.Count == names.Length, Wait));
        }

        public List<TileVm> Tiles => Vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];

        public TileVm Tile(string name) => Tiles.First(t => t.FileName == name);

        public void OpenQuickViewOn(string name)
        {
            Vm.SelectedItem = Tile(name);
            Vm.OpenQuickLookCommand.Execute(null);
            Assert.True(Vm.QuickLookOpen);
            Assert.Equal(name, Vm.PreviewTile?.FileName);
        }

        // Until the delete has finished and the grid's rebuild from it has landed (or nothing was deleted).
        public void Settle(int tilesLeft) =>
            Assert.True(Sta.PumpUntil(() => !Vm.IsDeleting && !Vm.IsLoadingView && Tiles.Count == tilesLeft, Wait),
                $"{Tiles.Count} tiles, deleting {Vm.IsDeleting}");

        public void Dispose()
        {
            Vm.PrepareForClose();
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Photos.Dispose();
            Data.Dispose();
        }
    }

    [Theory]
    [InlineData("p0.jpg", "p1.jpg")] // the next
    [InlineData("p1.jpg", "p2.jpg")]
    [InlineData("p2.jpg", "p1.jpg")] // the last: the one before
    public void AfterADelete_QuickViewShowsTheNext_OrTheOneBeforeAtTheEnd(string shown, string next)
    {
        Sta.Run(() =>
        {
            using var f = new Fixture("p0.jpg", "p1.jpg", "p2.jpg");
            f.OpenQuickViewOn(shown);

            f.Vm.DeleteShownFileCommand.Execute(f.Vm.PreviewTile);
            f.Settle(tilesLeft: 2);

            Assert.False(File.Exists(f.Photos.Combine(shown)));
            Assert.True(f.Vm.QuickLookOpen);
            Assert.True(Sta.PumpUntil(() => f.Vm.PreviewTile?.FileName == next, Wait), $"shows {f.Vm.PreviewTile?.FileName}");
            Assert.Equal(f.Photos.Combine(next), f.Vm.QuickLookPath);
            Assert.EndsWith("/ 2", f.Vm.QuickLookCaption, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AfterTheLastItemIsDeleted_QuickViewCloses()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture("p0.jpg");
            f.OpenQuickViewOn("p0.jpg");

            f.Vm.DeleteShownFilePermanentlyCommand.Execute(f.Vm.PreviewTile);
            f.Settle(tilesLeft: 0);

            Assert.True(Sta.PumpUntil(() => !f.Vm.QuickLookOpen, Wait), "quick view stayed open on nothing");
            Assert.Null(f.Vm.QuickLookPath);
            Assert.True(f.Questions.Single().Permanent);
        });
    }

    [Fact]
    public void QuickViewsDelete_DeletesOnlyTheItemShown_NotTheSelection()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture("p0.jpg", "p1.jpg", "p2.jpg");
            f.Vm.SetSelectedItems(new List<TileVm> { f.Tile("p0.jpg"), f.Tile("p1.jpg") });
            f.OpenQuickViewOn("p0.jpg");

            f.Vm.DeleteShownFileCommand.Execute(f.Vm.PreviewTile);
            f.Settle(tilesLeft: 2);

            Assert.Equal(new[] { f.Photos.Combine("p0.jpg") }, f.Shell.Calls.Single().Paths);
            Assert.True(f.Shell.Calls.Single().Recycle);
            Assert.True(File.Exists(f.Photos.Combine("p1.jpg")));
        });
    }

    [Fact]
    public void ADeleteCancelled_OrThatLeavesTheFile_KeepsItShown()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture("p0.jpg", "p1.jpg");
            f.OpenQuickViewOn("p0.jpg");

            f.Go = false;
            f.Vm.DeleteShownFileCommand.Execute(f.Vm.PreviewTile);
            f.Settle(tilesLeft: 2);
            Assert.Empty(f.Shell.Calls);
            Assert.Equal("p0.jpg", f.Vm.PreviewTile?.FileName);

            f.Go = true;
            f.Shell.Busy.Add(f.Photos.Combine("p0.jpg"));
            f.Vm.DeleteShownFileCommand.Execute(f.Vm.PreviewTile);
            f.Settle(tilesLeft: 2);
            Assert.Single(f.Shell.Calls);
            Assert.True(f.Vm.QuickLookOpen);
            Assert.Equal("p0.jpg", f.Vm.PreviewTile?.FileName);
            Assert.Equal(f.Photos.Combine("p0.jpg"), f.Vm.QuickLookPath);
        });
    }

    [Fact]
    public void AVideoShown_LetsGoOfItsFileBeforeTheDelete_AndIsShownAgainIfItStays()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture("v0.mp4", "v1.mp4");
            f.OpenQuickViewOn("v0.mp4");
            Assert.True(f.Vm.QuickLookIsVideo);
            var visit = f.Vm.QuickLookVisit;

            f.Shell.Busy.Add(f.Photos.Combine("v0.mp4"));
            f.Vm.DeleteShownFileCommand.Execute(f.Vm.PreviewTile);
            f.Settle(tilesLeft: 2);

            Assert.Null(f.Shell.Calls.Single().ShownThen); // the visit had ended: the player let go of the file
            Assert.Equal(f.Photos.Combine("v0.mp4"), f.Vm.QuickLookPath); // it stayed: shown again
            Assert.True(f.Vm.QuickLookVisit > visit + 1);

            f.Shell.Busy.Clear();
            f.Vm.DeleteShownFileCommand.Execute(f.Vm.PreviewTile);
            f.Settle(tilesLeft: 1);
            Assert.Null(f.Shell.Calls[1].ShownThen);
            Assert.True(Sta.PumpUntil(() => f.Vm.QuickLookPath == f.Photos.Combine("v1.mp4"), Wait));
        });
    }

    [Fact]
    public void ARebuild_KeepsTheItemShown_WhereverItIsNow()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture("p0.jpg", "p1.jpg");
            f.OpenQuickViewOn("p1.jpg");
            Assert.EndsWith("2 / 2", f.Vm.QuickLookCaption, StringComparison.Ordinal);

            TestImages.Write(f.Photos.Combine("new.jpg"), 32, 24); // newest: first in the grid, moving p1 to third
            f.Library.IndexRoot(f.Root);
            f.Vm.RefreshView();
            f.Settle(tilesLeft: 3);

            Assert.True(f.Vm.QuickLookOpen);
            Assert.Equal("p1.jpg", f.Vm.PreviewTile?.FileName);
            Assert.True(Sta.PumpUntil(() => f.Vm.QuickLookCaption.EndsWith("3 / 3", StringComparison.Ordinal), Wait), f.Vm.QuickLookCaption);
            f.Vm.QuickLookPrevCommand.Execute(null); // from where it now is
            Assert.Equal("p0.jpg", f.Vm.PreviewTile?.FileName);
        });
    }

    // --- The keys, through the real window (off screen). ---

    private static void WithWindow(Action<Fixture, MainWindow> body)
    {
        Sta.Run(() =>
        {
            using var f = new Fixture("p0.jpg", "p1.jpg", "p2.jpg");
            var window = OnScreen.OffScreen(new MainWindow
            {
                Width = 1000, Height = 700, DataContext = f.Vm,
                OpenViewed = _ => Assert.Fail("quick view opened the item in its default app"),
            });
            try
            {
                window.Show();
                Assert.True(Sta.PumpUntil(() => !f.Vm.IsLoadingView && f.Tiles.Count == 3, Wait));
                body(f, window);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Del_RecyclesTheSelection_ShiftDel_DeletesItForGood_OtherModifiersNothing()
    {
        WithWindow((f, window) =>
        {
            f.Vm.SelectedItem = f.Tile("p0.jpg"); // the grid's own selection follows it: one tile
            f.Vm.SetSelectedItems(new List<TileVm> { f.Tile("p0.jpg"), f.Tile("p1.jpg") }); // then two, as a Ctrl+click makes it

            Assert.False(window.GridDeleteKey(Key.Delete, ModifierKeys.Control));
            Assert.False(window.GridDeleteKey(Key.Delete, ModifierKeys.Alt));
            Assert.False(window.GridDeleteKey(Key.Back, ModifierKeys.None));
            Assert.Empty(f.Questions);

            Assert.True(window.GridDeleteKey(Key.Delete, ModifierKeys.None));
            f.Settle(tilesLeft: 1);
            var recycle = f.Shell.Calls.Single();
            Assert.True(recycle.Recycle);
            Assert.Equal(new[] { f.Photos.Combine("p0.jpg"), f.Photos.Combine("p1.jpg") }, recycle.Paths.Order(StringComparer.OrdinalIgnoreCase));
            Assert.False(f.Questions.Single().Permanent);

            f.Vm.SelectedItem = f.Tile("p2.jpg");
            Assert.True(window.GridDeleteKey(Key.Delete, ModifierKeys.Shift));
            f.Settle(tilesLeft: 0);
            Assert.False(f.Shell.Calls[1].Recycle);
            Assert.True(f.Questions[1].Permanent);
        });
    }

    // A key as Windows sends it to the window: the window's handlers run (tunnelling to the target), repeat as Windows marks
    // a key held down.
    private static void Press(System.Windows.UIElement target, Key key, bool repeat)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, System.Windows.PresentationSource.FromVisual(target)!, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        typeof(KeyEventArgs).GetMethod("SetRepeat", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(args, [repeat]);
        target.RaiseEvent(args);
    }

    [Theory]
    [InlineData(ModifierKeys.None)]
    [InlineData(ModifierKeys.Shift)]
    public void AHeldDel_DeletesOnce_InQuickViewAndInTheGrid(ModifierKeys modifiers)
    {
        // Round 1, K-1: Windows repeats a held key; each repeat deleted the next item quick view moved on to.
        WithWindow((f, window) =>
        {
            window.ModifiersNow = () => modifiers;
            f.OpenQuickViewOn("p0.jpg");

            Press(window, Key.Delete, repeat: false);
            Press(window, Key.Delete, repeat: true);
            Press(window, Key.Delete, repeat: true);
            f.Settle(tilesLeft: 2);
            Assert.True(Sta.PumpUntil(() => f.Vm.PreviewTile?.FileName == "p1.jpg", Wait));
            Press(window, Key.Delete, repeat: true); // still held, on the next item

            Assert.Single(f.Questions);
            Assert.Equal(new[] { f.Photos.Combine("p0.jpg") }, f.Shell.Calls.Single().Paths);
            Assert.Equal(modifiers == ModifierKeys.None, f.Shell.Calls.Single().Recycle);

            f.Vm.CloseQuickLookCommand.Execute(null);
            f.Vm.SelectedItem = f.Tile("p2.jpg");
            var grid = (System.Windows.Controls.ListBox)window.FindName("ItemsList");
            Press(grid, Key.Delete, repeat: true); // held since before: not a press of the grid's
            Assert.Single(f.Questions);
            Press(grid, Key.Delete, repeat: false);
            f.Settle(tilesLeft: 1);
            Assert.Equal(2, f.Questions.Count);
            Assert.Equal(new[] { f.Photos.Combine("p2.jpg") }, f.Shell.Calls[1].Paths);
        });
    }

    [Fact]
    public void APermanentDelete_LeavesNoTagsForAFileThatComesBackUnderItsName()
    {
        // Round 1, R1-2 (A1): the window's own copy of the tags kept the deleted file's, and a new file at its path showed them.
        Sta.Run(() =>
        {
            using var f = new Fixture("p0.jpg", "p1.jpg");
            f.Library.SaveAnnotation(f.Photos.Combine("p0.jpg"), ["beach"], "a note");
            f.Vm.RefreshView();
            Assert.True(Sta.PumpUntil(() => !f.Vm.IsLoadingView && f.Tiles.Any(t => t.FileName == "p0.jpg" && t.HasTags), Wait));

            f.Vm.SelectedItem = f.Tile("p0.jpg");
            f.Vm.DeletePermanentlyCommand.Execute(f.Tile("p0.jpg"));
            f.Settle(tilesLeft: 1);
            TestImages.Write(f.Photos.Combine("p0.jpg"), 32, 24); // a new file of that name (a re-export)
            f.Library.IndexRoot(f.Root);
            f.Vm.DeletedRowsSettledForTests([f.Root.Id]); // its folder read again, as after a run

            Assert.True(Sta.PumpUntil(() => f.Tiles.Any(t => t.FileName == "p0.jpg"), Wait), "the new file isn't shown");
            Assert.Empty(f.Tile("p0.jpg").Annotation.Tags);
            Assert.Equal("", f.Tile("p0.jpg").Annotation.Note);
        });
    }

    [Fact]
    public void InQuickView_DelAndShiftDel_DeleteOnlyTheItemShown()
    {
        WithWindow((f, window) =>
        {
            f.Vm.SetSelectedItems(new List<TileVm> { f.Tile("p0.jpg"), f.Tile("p1.jpg") });
            f.OpenQuickViewOn("p0.jpg");

            Assert.False(window.QuickLookKey(Key.Delete, ModifierKeys.Control));
            Assert.True(window.QuickLookKey(Key.Delete, ModifierKeys.None));
            f.Settle(tilesLeft: 2);
            Assert.Equal(new[] { f.Photos.Combine("p0.jpg") }, f.Shell.Calls.Single().Paths);
            Assert.True(f.Shell.Calls.Single().Recycle);

            Assert.True(Sta.PumpUntil(() => f.Vm.PreviewTile?.FileName == "p1.jpg", Wait));
            Assert.True(window.QuickLookKey(Key.Delete, ModifierKeys.Shift));
            f.Settle(tilesLeft: 1);
            Assert.Equal(new[] { f.Photos.Combine("p1.jpg") }, f.Shell.Calls[1].Paths);
            Assert.False(f.Shell.Calls[1].Recycle);
            Assert.True(f.Questions[1].Permanent);
        });
    }
}
