using System.Windows.Threading;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Storage;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.4 item 5, Paul's answer A (A2): Most-used tags, the tag box's suggestions and the tag manager count only files the
/// library shows now. Tags kept for a file that's gone stay kept, so the file back brings them back.
/// </summary>
public class TagCountTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Fact]
    public void TheStoresCounts_WithTheFilesHeld_CountOnlyThem_EachOnceUnderEitherSpelling()
    {
        using var scope = new ApertureScope();
        var store = new AnnotationStore(scope.Database);
        store.Save(@"C:\Photos\a.jpg", ["beach", "sun"], "");
        store.Save(@"C:\Photos\b.jpg", ["beach", "gone"], "");

        var all = store.GetTagCounts();
        var held = store.GetTagCounts([@"C:\Photos\a.jpg", @"\\?\C:\PHOTOS\A.JPG", @"C:\Photos\c.jpg"]);
        var usage = store.GetTagUsage([@"C:\Photos\a.jpg"]);

        Assert.Equal(2, all["beach"]);
        Assert.Equal(1, all["gone"]);
        Assert.Equal(new Dictionary<string, int> { ["beach"] = 1, ["sun"] = 1 }, held);
        Assert.Equal(["beach", "sun"], usage.Select(u => u.Name).Order(StringComparer.Ordinal));
        Assert.All(usage, u => Assert.Equal(1, u.Count));
    }

    private sealed class Fixture : IDisposable
    {
        public TempDir Data { get; } = new();
        public TempDir Photos { get; } = new();
        public TempDir Away { get; } = new();
        public LibraryService Library { get; }
        public Models.Root Root { get; }
        public MainViewModel Vm { get; }
        public List<AnnotationDialogVm> Dialogs { get; } = [];
        public List<TagManagerVm> Managers { get; } = [];

        public Fixture()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            TestImages.Write(Photos.Combine("a.jpg"), 16, 12);
            TestImages.Write(Photos.Combine("b.jpg"), 16, 12);
            Library = new LibraryService(Data.Path);
            Root = Library.AddRoot(Photos.Path, "Photos");
            Library.IndexRoot(Root);
            Library.SaveAnnotation(Photos.Combine("a.jpg"), ["beach"], "");
            Library.SaveAnnotation(Photos.Combine("b.jpg"), ["beach", "gone"], "");
            Vm = new MainViewModel(Library, new ThumbnailService(Library))
            {
                ShowAnnotationDialog = d =>
                {
                    Dialogs.Add(d);
                    return false;
                },
                ShowTagManager = Managers.Add,
            };
            Assert.True(Sta.PumpUntil(() => Vm.LoadedItemCount == 2 && !Vm.IsLoadingView, Wait));
        }

        public List<TileVm> Tiles => Vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];

        // b.jpg moved out of the library in Explorer (or recycled), or back; the folder indexed again, the grid read again.
        public void MoveB(bool away)
        {
            var (from, to) = away ? (Photos.Combine("b.jpg"), Away.Combine("b.jpg")) : (Away.Combine("b.jpg"), Photos.Combine("b.jpg"));
            File.Move(from, to);
            Library.IndexRoot(Root);
            Vm.RefreshView();
            Assert.True(Sta.PumpUntil(() => Vm.LoadedItemCount == (away ? 1 : 2) && !Vm.IsLoadingView && Tiles.Count == (away ? 1 : 2), Wait));
        }

        public List<string> Picks()
        {
            Vm.OpenQuickPicks();
            return [.. Vm.QuickPickTags];
        }

        public void Dispose()
        {
            Vm.PrepareForClose();
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Away.Dispose();
            Photos.Dispose();
            Data.Dispose();
        }
    }

    [Fact]
    public void ATagOnlyOnAFileGone_IsntPicked_Suggested_OrListed_AndTheFileBackBringsItBack()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            Assert.Contains("gone", f.Picks());

            f.MoveB(away: true);

            Assert.Equal(["beach"], f.Picks());
            f.Vm.EditAnnotationCommand.Execute(f.Tiles.Single());
            Assert.DoesNotContain("gone", Assert.Single(f.Dialogs).Suggestions);
            f.Vm.ManageTagsCommand.Execute(null);
            var listed = Assert.Single(f.Managers).Tags;
            Assert.Equal(["beach"], listed.Select(t => t.Name));
            Assert.Equal(1, listed.Single().Count);           // a.jpg's; b.jpg's is kept, not counted
            Assert.Equal(["beach", "gone"], f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Tags); // kept, hidden

            f.MoveB(away: false);

            Assert.Contains("gone", f.Picks());
            Assert.Equal(["beach", "gone"], f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Tags);
        });
    }

    [Fact]
    public void TheTagManager_RenamingOrDeleting_CountsOnlyTheFilesHeld_AfterwardsToo()
    {
        Sta.Run(() =>
        {
            using var f = new Fixture();
            f.MoveB(away: true);
            var manager = new TagManagerVm(f.Library, [f.Photos.Combine("a.jpg")]);

            var beach = manager.Tags.Single();
            beach.Name = "shore";
            manager.RenameCommand.Execute(beach);

            Assert.Equal(["shore"], manager.Tags.Select(t => t.Name)); // "gone" is still only on b.jpg: not listed
            Assert.True(manager.Changed);

            manager.DeleteCommand.Execute(manager.Tags.Single());

            Assert.True(manager.IsEmpty);
            Assert.Equal(["gone"], f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Tags); // b's own kept, hidden
        });
    }
}
