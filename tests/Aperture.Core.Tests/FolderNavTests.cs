using System.Windows.Threading;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The folder list, 0.9.3 items 6–8, on a real view model over a real library: two top-level folders named "Pictures" are
/// told apart (item 6); each folder knows its full path for its tooltip (item 7); and "Open containing folder" opens its
/// parent in File Explorer with it selected (item 8), through the view model's Explorer seam.
/// </summary>
public class FolderNavTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private sealed class Fixture : IDisposable
    {
        public TempDir Data { get; } = new();
        public TempDir Disk { get; } = new();
        public LibraryService Library { get; }
        public MainViewModel Vm { get; }
        public List<string> Shown { get; } = [];
        public List<string> Opened { get; } = [];

        public Fixture()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            TestImages.Write(Disk.Combine("A", "Pictures", "a.jpg"), 32, 24);
            TestImages.Write(Disk.Combine("A", "Pictures", "Trips", "t.jpg"), 32, 24);
            TestImages.Write(Disk.Combine("A", "Pictures", "Trips", "Paris", "p.jpg"), 32, 24);
            TestImages.Write(Disk.Combine("Dropbox", "Pictures", "d.jpg"), 32, 24);
            TestImages.Write(Disk.Combine("C", "Camera", "c.jpg"), 32, 24);
            Library = new LibraryService(Data.Path);
            foreach (var (path, alias) in new[] { (Disk.Combine("A", "Pictures"), "Pictures"), (Disk.Combine("Dropbox", "Pictures"), "Pictures"), (Disk.Combine("C", "Camera"), "Camera") })
                Library.IndexRoot(Library.AddRoot(path, alias));
            Vm = new MainViewModel(Library, new ThumbnailService(Library)) { ShowInExplorer = Shown.Add, OpenInExplorer = Opened.Add };
            Assert.True(Sta.PumpUntil(() => Vm.LoadedItemCount is not null && !Vm.IsLoadingView && Vm.FolderTree.Count == 3, Wait));
        }

        public FolderNodeVm Top(string path) => Vm.FolderTree.Single(n => n.FullPath == path);

        public void Dispose()
        {
            Vm.PrepareForClose();
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Disk.Dispose();
            Data.Dispose();
        }
    }

    [Fact]
    public void TwoPictures_AreToldApart_AndAUniqueNameIsnt()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();

            Assert.Equal("A", f.Top(f.Disk.Combine("A", "Pictures")).Disambiguator);
            Assert.Equal("Dropbox", f.Top(f.Disk.Combine("Dropbox", "Pictures")).Disambiguator);
            Assert.Equal("", f.Top(f.Disk.Combine("C", "Camera")).Disambiguator);
            Assert.Equal("Pictures", f.Top(f.Disk.Combine("Dropbox", "Pictures")).Name); // the name itself is unchanged
            Assert.All(f.Vm.FolderTree.SelectMany(n => n.Children), c => Assert.Equal("", c.Disambiguator)); // top-level only
        });
    }

    [Fact]
    public void Renaming_EditsTheAliasAlone_AndTheLabelsFollow()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var dropbox = f.Disk.Combine("Dropbox", "Pictures");

            f.Vm.Roots.Single(r => r.Path == dropbox).Alias = "Shared";

            Assert.Equal("Shared", f.Vm.Roots.Single(r => r.Path == dropbox).Alias); // no "(Dropbox)" in it
            Assert.All(f.Vm.FolderTree, n => Assert.Equal("", n.Disambiguator)); // no two alike now
            f.Vm.Roots.Single(r => r.Path == dropbox).Alias = "PICTURES"; // alike again, in another case
            Assert.Equal("Dropbox", f.Top(dropbox).Disambiguator);
            Assert.Equal("A", f.Top(f.Disk.Combine("A", "Pictures")).Disambiguator);
        });
    }

    [Fact]
    public void EachFolder_KnowsItsFullPath()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            top.IsExpanded = true;

            Assert.Equal(f.Disk.Combine("A", "Pictures", "Trips"), Assert.Single(top.Children).FullPath);
        });
    }

    [Fact]
    public void AFolderTwoLevelsDown_KnowsItsFullPath_AndOpensInItsParent()
    {
        // Review round 9, D N-1 (L1, O1): a folder's full path is its folder's path and its own path below the library's
        // folder, every level down (one level down, its name alone is the same).
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            top.IsExpanded = true;
            var trips = Assert.Single(top.Children);
            trips.IsExpanded = true;
            var paris = Assert.Single(trips.Children);
            var path = f.Disk.Combine("A", "Pictures", "Trips", "Paris");

            Assert.Equal(path, paris.FullPath);
            f.Vm.OpenFolderLocationCommand.Execute(paris);
            Assert.True(Sta.PumpUntil(() => f.Shown.Count == 1, Wait));
            Assert.Equal(path, f.Shown[0]);
        });
    }

    [Fact]
    public void OpenContainingFolder_AsTheLibraryCloses_OpensNothing()
    {
        // The author's sweep 13 (review round 11): a switch or exit begun first opens nothing.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            var looked = false;
            f.Vm.FolderIsThere = path =>
            {
                Volatile.Write(ref looked, true);
                return Directory.Exists(path);
            };
            f.Vm.PrepareForClose();

            f.Vm.OpenFolderLocationCommand.Execute(top);
            // The look, if it runs (one that returns before it is right too: review round 14, D R-3), and what follows it.
            Sta.PumpUntil(() => Volatile.Read(ref looked), TimeSpan.FromSeconds(2));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(300));

            Assert.Empty(f.Shown);
        });
    }

    [Fact]
    public void OpenContainingFolder_TheLibraryClosingDuringTheLook_OpensNothing()
    {
        // Review round 12, R N-4: the look is off the UI thread; a switch or exit begun while it runs opens nothing either.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            var ui = Dispatcher.CurrentDispatcher;
            var looked = false;
            f.Vm.FolderIsThere = path =>
            {
                ui.Invoke(f.Vm.PrepareForClose);
                Volatile.Write(ref looked, true);
                return Directory.Exists(path);
            };

            f.Vm.OpenFolderLocationCommand.Execute(top);
            Assert.True(Sta.PumpUntil(() => Volatile.Read(ref looked), Wait), "not looked at"); // the look ran (round 13, R N-2)
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(300)); // and what follows it

            Assert.Empty(f.Shown);
        });
    }

    [Fact]
    public void OpenContainingFolder_LooksOffTheUiThread()
    {
        // Review round 37, D N-1 (O2: "whether it's there is read off the UI thread"; lens D's probe): the look at a folder on
        // a share that doesn't answer can take Windows ~42 s; on the UI thread the window would hang that long. The test
        // above calls back to the UI thread from the look, so it passed either way.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            var ui = Dispatcher.CurrentDispatcher;
            var onUi = -1;
            f.Vm.FolderIsThere = path =>
            {
                Volatile.Write(ref onUi, ui.CheckAccess() ? 1 : 0);
                return Directory.Exists(path);
            };

            f.Vm.OpenFolderLocationCommand.Execute(top);

            Assert.True(Sta.PumpUntil(() => Volatile.Read(ref onUi) >= 0, Wait), "not looked at");
            Assert.Equal(0, Volatile.Read(ref onUi));
            Assert.True(Sta.PumpUntil(() => f.Shown.Count == 1, Wait), "nothing shown");
        });
    }

    [Fact]
    public void OpenContainingFolder_ShowsTheFolderInItsParent_TopLevelOrNot()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            top.IsExpanded = true;

            f.Vm.OpenFolderLocationCommand.Execute(top);
            Assert.True(Sta.PumpUntil(() => f.Shown.Count == 1, Wait));
            f.Vm.OpenFolderLocationCommand.Execute(top.Children.Single());
            Assert.True(Sta.PumpUntil(() => f.Shown.Count == 2, Wait));

            Assert.Equal([f.Disk.Combine("A", "Pictures"), f.Disk.Combine("A", "Pictures", "Trips")], f.Shown);
        });
    }

    [Fact]
    public void OpenInFileExplorer_OpensTheFolderItself_TopLevelOrNot()
    {
        // 0.9.4 item 4: the folder itself, not its parent with it selected.
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            top.IsExpanded = true;

            f.Vm.OpenFolderInExplorerCommand.Execute(top);
            Assert.True(Sta.PumpUntil(() => f.Opened.Count == 1, Wait));
            f.Vm.OpenFolderInExplorerCommand.Execute(top.Children.Single());
            Assert.True(Sta.PumpUntil(() => f.Opened.Count == 2, Wait));

            Assert.Equal([f.Disk.Combine("A", "Pictures"), f.Disk.Combine("A", "Pictures", "Trips")], f.Opened);
            Assert.Empty(f.Shown);
        });
    }

    [Fact]
    public void OpenInFileExplorer_AFolderGone_OpensNothing_AndItsLookIsOffTheUiThread()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            top.IsExpanded = true;
            var trips = top.Children.Single();
            Directory.Delete(trips.FullPath, recursive: true);
            var ui = Environment.CurrentManagedThreadId;
            var onUi = 0;
            f.Vm.FolderIsThere = path =>
            {
                if (Environment.CurrentManagedThreadId == ui)
                    Interlocked.Increment(ref onUi);
                return Directory.Exists(path);
            };

            f.Vm.OpenFolderInExplorerCommand.Execute(trips);
            f.Vm.OpenFolderInExplorerCommand.Execute(null);
            f.Vm.OpenFolderInExplorerCommand.Execute(top); // there: opened, after the two that weren't
            Assert.True(Sta.PumpUntil(() => f.Opened.Count > 0, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));

            Assert.Equal([top.FullPath], f.Opened);
            Assert.Equal(0, Volatile.Read(ref onUi));
        });
    }

    [Fact]
    public void AFolderGone_OpensNothing()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var top = f.Top(f.Disk.Combine("A", "Pictures"));
            top.IsExpanded = true;
            var trips = top.Children.Single();
            Directory.Delete(trips.FullPath, recursive: true);

            f.Vm.OpenFolderLocationCommand.Execute(trips);
            f.Vm.OpenFolderLocationCommand.Execute(null);
            f.Vm.OpenFolderLocationCommand.Execute(top); // there: shown, after the two that weren't
            Assert.True(Sta.PumpUntil(() => f.Shown.Count > 0, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));

            Assert.Equal([top.FullPath], f.Shown);
        });
    }

    [Fact]
    public void ATilesOpenContainingFolder_GoesThroughTheSameSeam()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            Assert.True(Sta.PumpUntil(() => f.Vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true, Wait));
            var tile = f.Vm.ItemsView!.Cast<object>().OfType<TileVm>().First(t => t.FileName == "c.jpg");

            f.Vm.OpenContainingFolderCommand.Execute(tile);

            Assert.Equal([tile.FullPath], f.Shown);
        });
    }

    [Fact]
    public void InALibraryFolderAddedInTheLongPathSpelling_OpenContainingFolder_GivesExplorerThePathWithoutThePrefix()
    {
        // Review round 26, D-2: a library folder added as the picker gives one of 260 characters or more (\\?\…, kept so):
        // the shell, which Explorer reads a path with, refuses a path with the prefix on it. Given without it.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var disk = new TempDir();
            TestImages.Write(disk.Combine("Pictures", "a.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            var root = RootsKeptWithThePrefix.Add(library, disk.Combine("Pictures"), "Pictures");
            library.IndexRoot(root);
            var shown = new List<string>();
            var vm = new MainViewModel(library, new ThumbnailService(library)) { ShowInExplorer = shown.Add };
            try
            {
                Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && vm.FolderTree.Count == 1
                    && vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true, Wait));
                var tile = vm.ItemsView!.Cast<object>().OfType<TileVm>().Single();
                Assert.StartsWith(@"\\?\", tile.FullPath, StringComparison.Ordinal);

                vm.OpenContainingFolderCommand.Execute(tile);
                vm.OpenFolderLocationCommand.Execute(vm.FolderTree.Single());
                Assert.True(Sta.PumpUntil(() => shown.Count == 2, Wait));

                Assert.Equal([disk.Combine("Pictures", "a.jpg"), disk.Combine("Pictures")], shown);
                Assert.Equal(disk.Combine("Pictures"), vm.FolderTree.Single().ToolTipPath); // review round 28, D-3 / R N-2
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }
}
