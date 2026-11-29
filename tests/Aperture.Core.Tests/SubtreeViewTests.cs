using System.Windows.Threading;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Formatting;
using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.4 item 10, Show everything inside (Paul's ask, answers C1–C4), on a real view model over a real library; and item D,
/// the tile whose picture can't be made (answer D).
/// </summary>
public class SubtreeViewTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private sealed class Fixture : IDisposable
    {
        public TempDir Data { get; } = new();
        public TempDir Disk { get; } = new();
        public LibraryService Library { get; private set; }
        public MainViewModel Vm { get; private set; }
        public string Top => Disk.Combine("Photos");

        public Fixture()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            foreach (var path in new[]
            {
                "a.jpg", @"equipment\e.jpg", @"equipment\dell\d1.jpg", @"equipment\dell\d2.jpg",
                @"Trips\2024\t1.jpg", @"Work\2024\w1.jpg", @"hidden\h.jpg", @"Trips 2\x.jpg",
            })
                TestImages.Write(Disk.Combine("Photos", path), 16, 12);
            Library = new LibraryService(Data.Path);
            var root = Library.AddRoot(Top, "Photos");
            Library.IndexRoot(root);
            Library.SetFolderShown(root.Id, "hidden", false);
            Vm = Open(Library);
        }

        private static MainViewModel Open(LibraryService library)
        {
            var vm = new MainViewModel(library, new ThumbnailService(library));
            Assert.True(Sta.PumpUntil(() => vm.LoadedItemCount is not null && !vm.IsLoadingView && vm.FolderTree.Count == 1, Wait));
            return vm;
        }

        // The library closed and opened again, as at a restart.
        public void Restart()
        {
            Vm.PrepareForClose();
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Library.Dispose();
            Library = new LibraryService(Data.Path);
            Vm = Open(Library);
        }

        public FolderNodeVm TopNode => Vm.FolderTree.Single();

        public FolderNodeVm Node(params string[] names)
        {
            var node = TopNode;
            foreach (var name in names)
            {
                node.IsExpanded = true;
                node = node.Children.Single(c => c.Name == name);
            }
            return node;
        }

        public List<TileVm> Tiles => Vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];

        public List<string> Names => [.. Tiles.Select(t => t.FileName).Order(StringComparer.Ordinal)];

        public void Show(FolderNodeVm node)
        {
            Vm.NavigateToNode(node);
            Settle();
        }

        public void Settle()
        {
            var applied = 0;
            void Count() => applied++;
            Vm.ViewApplied += Count;
            try
            {
                Assert.True(Sta.PumpUntil(() => applied > 0 && !Vm.IsLoadingView, Wait), "the grid wasn't rebuilt");
            }
            finally
            {
                Vm.ViewApplied -= Count;
            }
        }

        public void Dispose()
        {
            Vm.PrepareForClose();
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Disk.Dispose();
            Data.Dispose();
        }
    }

    [Fact]
    public void Off_TheFoldersOwnFiles_On_EveryLevelBelowToo_AndTheCountAgrees()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            var equipment = f.Node("equipment");
            f.Show(equipment);
            Assert.Equal(["e.jpg"], f.Names);

            equipment.ShowsEverythingInside = true;
            f.Settle();

            Assert.Equal(["d1.jpg", "d2.jpg", "e.jpg"], f.Names);
            Assert.Equal(equipment.Count, f.Tiles.Count);

            equipment.ShowsEverythingInside = false;
            f.Settle();
            Assert.Equal(["e.jpg"], f.Names);
        });
    }

    [Fact]
    public void AtTheTop_EveryLevel_UntickedFoldersOut_AndAFolderOfASimilarNameIsntInside()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Show(f.TopNode);
            f.TopNode.ShowsEverythingInside = true;
            f.Settle();

            Assert.Equal(["a.jpg", "d1.jpg", "d2.jpg", "e.jpg", "t1.jpg", "w1.jpg", "x.jpg"], f.Names); // not hidden\h.jpg
            Assert.Equal(f.TopNode.Count, f.Tiles.Count);

            var trips = f.Node("Trips");
            trips.ShowsEverythingInside = true;
            f.Show(trips);
            Assert.Equal(["t1.jpg"], f.Names); // "Trips 2" isn't inside "Trips"
        });
    }

    [Fact]
    public void TheSetting_IsPerFolder_StartsOff_AndIsKeptAcrossARestart_AndAFolderRemovedForgetsIt()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            Assert.False(f.TopNode.ShowsEverythingInside);
            Assert.False(f.Node("equipment").ShowsEverythingInside);

            f.Node("equipment").ShowsEverythingInside = true;
            f.Restart();

            Assert.True(f.Node("equipment").ShowsEverythingInside);
            Assert.False(f.Node("Trips").ShowsEverythingInside);
            Assert.False(f.TopNode.ShowsEverythingInside);
            f.Show(f.Node("equipment"));
            Assert.Equal(["d1.jpg", "d2.jpg", "e.jpg"], f.Names);

            var id = f.TopNode.RootId;
            f.Vm.RemoveRootCommand.Execute(f.TopNode.Root);
            Assert.DoesNotContain(f.Library.Settings.Current.SubtreeFolders ?? [], k => k.StartsWith($"{id}|", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void WhileItsOn_EachCaptionNamesItsFilesOwnFolder_ToldApart_WithItsPathOnHover_AndOffAsBefore()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Show(f.TopNode);
            Assert.All(f.Tiles, t => Assert.EndsWith("· Photos", t.Caption, StringComparison.Ordinal));
            Assert.All(f.Tiles, t => Assert.Null(t.CaptionToolTip));

            f.TopNode.ShowsEverythingInside = true;
            f.Settle();

            TileVm Tile(string name) => f.Tiles.Single(t => t.FileName == name);
            Assert.EndsWith("· Trips\\2024", Tile("t1.jpg").Caption, StringComparison.Ordinal); // "2024" twice: one up
            Assert.EndsWith("· Work\\2024", Tile("w1.jpg").Caption, StringComparison.Ordinal);
            Assert.EndsWith("· dell", Tile("d1.jpg").Caption, StringComparison.Ordinal);       // unique: its own name
            Assert.EndsWith("· equipment", Tile("e.jpg").Caption, StringComparison.Ordinal);
            Assert.EndsWith("· Photos", Tile("a.jpg").Caption, StringComparison.Ordinal);      // the top-level folder's
            Assert.Equal(f.Disk.Combine("Photos", "Trips", "2024"), Tile("t1.jpg").CaptionToolTip);
            Assert.Equal(f.Top, Tile("a.jpg").CaptionToolTip);
        });
    }

    [Fact]
    public void Search_IsUnchanged_WithItOn()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Show(f.TopNode);
            f.TopNode.ShowsEverythingInside = true;
            f.Settle();

            f.Vm.SearchInput = "t1";
            f.Vm.CommitSearch();
            f.Settle();

            var tile = Assert.Single(f.Tiles);
            Assert.EndsWith("· Photos", tile.Caption, StringComparison.Ordinal);
            Assert.Null(tile.CaptionToolTip);
        });
    }

    [Fact]
    public void TurningItOnForAnotherFolder_LeavesTheGridAlone()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.Show(f.Node("equipment"));
            var applied = 0;
            f.Vm.ViewApplied += () => applied++;

            f.Node("Trips").ShowsEverythingInside = true;
            Sta.PumpUntil(() => applied > 0, TimeSpan.FromMilliseconds(400));

            Assert.Equal(0, applied);
            Assert.Equal(["e.jpg"], f.Names);
        });
    }

    // --- The captions' labels (Paul's answer C4). ---

    [Fact]
    public void FolderCaptions_AreTheShortestEndingNoOtherFolderHas()
    {
        var labels = FolderCaptions.Of([
            (@"C:\P", "Photos"),
            (@"C:\P\Trips\2024", @"Photos\Trips\2024"),
            (@"C:\P\Work\2024", @"Photos\Work\2024"),
            (@"C:\P\a\Inbox\x", @"Photos\a\Inbox\x"),
            (@"C:\P\b\Inbox\x", @"Photos\b\Inbox\x"),
            (@"C:\P\dell", @"Photos\dell"),
            (@"C:\P\Old\Photos", @"Photos\Old\Photos"), // a folder named as the top-level one
        ]);

        Assert.Equal("Trips\\2024", labels[@"C:\P\Trips\2024"]);
        Assert.Equal("Work\\2024", labels[@"C:\P\Work\2024"]);
        Assert.Equal("a\\Inbox\\x", labels[@"C:\P\a\Inbox\x"]);
        Assert.Equal("b\\Inbox\\x", labels[@"C:\P\b\Inbox\x"]);
        Assert.Equal("dell", labels[@"C:\P\dell"]);
        Assert.Equal("Photos", labels[@"C:\P"]);            // its whole path, once the other has one more name
        Assert.Equal("Old\\Photos", labels[@"C:\P\Old\Photos"]);
    }

    [Fact]
    public void FolderCaptions_NamedAlikeAllTheWayUp_AreTheirPathsOnDisk()
    {
        var labels = FolderCaptions.Of([(@"C:\Users\p\Pictures", "Pictures"), (@"D:\Dropbox\Pictures", "Pictures"), (@"C:\one", "One")]);

        Assert.Equal(@"C:\Users\p\Pictures", labels[@"C:\Users\p\Pictures"]);
        Assert.Equal(@"D:\Dropbox\Pictures", labels[@"D:\Dropbox\Pictures"]);
        Assert.Equal("One", labels[@"C:\one"]);
        Assert.Empty(FolderCaptions.Of([]));
    }

    // --- Item D: a tile whose picture can't be made. ---

    private static void WithTile(Action<TempDir, Func<string, TileVm>> body)
    {
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var disk = new TempDir();
            var library = new LibraryService(data.Path);
            var ids = 0L;
            try
            {
                body(disk, name => new TileVm(new LibraryRow
                {
                    Item = new MediaItem
                    {
                        Id = ++ids, RelPath = name, FileName = name, Ext = Path.GetExtension(name),
                        MTimeUtc = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc), Kind = MediaKind.Image,
                    },
                    RootAlias = "Photos",
                    RootPath = disk.Path,
                }, new ThumbnailService(library), "{name}", Annotation.Empty));
            }
            finally
            {
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void ATileWhoseFileCantBeDecoded_SaysItCantBeRead_AndAGoodOneDoesnt()
    {
        WithTile((disk, tile) =>
        {
            File.WriteAllBytes(disk.Combine("bad.jpg"), [0xFF, 0xD8, 0xFF, 0x00, 0x13, 0x37, 0x42]);
            TestImages.Write(disk.Combine("good.jpg"), 16, 12);
            var bad = tile("bad.jpg");
            var good = tile("good.jpg");

            Assert.Null(bad.Thumbnail);         // starts the load
            Assert.False(bad.IsUnreadable);     // while it loads: nothing said
            Assert.Null(good.Thumbnail);

            Assert.True(Sta.PumpUntil(() => bad.IsUnreadable && good.Thumbnail is not null, Wait));
            Assert.False(good.IsUnreadable);
        });
    }

    [Fact]
    public void ATileWhoseFileCantBeOpened_SaysItCantBeRead_InsteadOfEndingTheApp()
    {
        WithTile((disk, tile) =>
        {
            TestImages.Write(disk.Combine("locked.jpg"), 16, 12);
            using var locked = new FileStream(disk.Combine("locked.jpg"), FileMode.Open, FileAccess.Read, FileShare.None);
            var t = tile("locked.jpg");

            Assert.Null(t.Thumbnail);

            Assert.True(Sta.PumpUntil(() => t.IsUnreadable, Wait), "the locked file's tile said nothing");
        });
    }
}
