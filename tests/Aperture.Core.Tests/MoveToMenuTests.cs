using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Aperture.App;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The tile menu's Move to item and its Delete items, as the window makes them each time the menu opens (0.9.3 items 2
/// and 3): a leaf that picks at once with no history, a submenu of recent folders with one; Delete permanently… only on a
/// right-click with Shift held.
/// </summary>
public class MoveToMenuTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static void WithMenu(string[] remembered, Action<MainWindow, MainViewModel, TileVm, ContextMenu> body)
    {
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("a.jpg"), 16, 12);
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Path, "Photos"));
            var store = AppPrefsStore.InMemory();
            var now = DateTime.UtcNow.Ticks;
            foreach (var folder in remembered)
                store.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, folder, now++) });
            var vm = new MainViewModel(library, new ThumbnailService(library)) { Prefs = store };
            var window = new MainWindow { DataContext = vm };
            try
            {
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true, Wait));
                var tile = vm.ItemsView!.Cast<object>().OfType<TileVm>().Single();
                body(window, vm, tile, ((ListBox)window.FindName("ItemsList")).ContextMenu!);
            }
            finally
            {
                window.Close();
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    private static MenuItem Item(ContextMenu menu, string name) =>
        (MenuItem)(LogicalTreeHelper.FindLogicalNode(menu, name) ?? throw new Xunit.Sdk.XunitException($"no {name}"));

    [Fact]
    public void TwoRecentFoldersOfOneName_AreToldApart_InTheMenu()
    {
        // Review round 40, R N-2 (A2: "Move to's recent folders are told apart the same way"; lens R's probe): the submenu's
        // headers are the choices' labels, not the folders' bare names; pinned in MoveChoices, not in the menu, whose other
        // tests use folders of different names.
        WithMenu([@"C:\A\Pictures", @"D:\Dropbox\Pictures"], (window, _, tile, menu) =>
        {
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);

            Assert.Equal(["Pictures (Dropbox)", "Pictures (A)"],
                Item(menu, "MoveToItem").Items.OfType<MenuItem>().Take(2).Select(i => i.Header as string));
        });
    }

    [Fact]
    public void WithNoHistory_TheItemIsALeaf_ThatPicks()
    {
        WithMenu([], (window, vm, tile, menu) =>
        {
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);

            var move = Item(menu, "MoveToItem");
            Assert.Equal("Move to…", move.Header);
            Assert.Empty(move.Items);
            Assert.Same(vm.MoveToCommand, move.Command);
            Assert.Same(tile, move.CommandParameter);
        });
    }

    [Fact]
    public void WithHistory_ASubmenu_FoldersThenChooseAFolder()
    {
        WithMenu([@"C:\Old", @"D:\Trips"], (window, vm, tile, menu) =>
        {
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);

            var move = Item(menu, "MoveToItem");
            Assert.Equal("Move to", move.Header);
            Assert.Null(move.Command); // a submenu's header opens it
            var items = move.Items.Cast<object>().ToList();
            Assert.Equal(4, items.Count);
            var folders = items.Take(2).Cast<MenuItem>().ToList();
            Assert.Equal(["Trips", "Old"], folders.Select(i => i.Header));
            Assert.Equal([@"D:\Trips", @"C:\Old"], folders.Select(i => i.ToolTip));
            Assert.All(folders, i => Assert.Same(vm.MoveToFolderCommand, i.Command));
            Assert.Equal(new MoveToChoice(tile, @"D:\Trips"), folders[0].CommandParameter);
            Assert.IsType<Separator>(items[2]);
            var choose = (MenuItem)items[3];
            Assert.Equal("Choose a folder…", choose.Header);
            Assert.Same(vm.MoveToCommand, choose.Command);
            Assert.Same(tile, choose.CommandParameter);

            // Opened again (another tile, a move since): made afresh, not added to.
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);
            Assert.Equal(4, move.Items.Count);
        });
    }

    [Theory]
    [InlineData(true)]  // a submenu of recent folders
    [InlineData(false)] // a leaf holding the tile and the old view's command (review round 5, R nit 3)
    public void ALibrarySwitch_LetsGoOfTheTileTheMenuWasMadeFor(bool history)
    {
        // Review round 4, R F-1: the menu's Move to item held the tile (and through it the old library's view) after a
        // switch, until a tile menu was next opened in the new library.
        WithMenu(history ? [@"C:\Old"] : [], (window, vm, tile, menu) =>
        {
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);
            var move = Item(menu, "MoveToItem");
            Assert.True(history ? move.Items.Count > 0 : move.CommandParameter == tile);
            using var data = new TempDir();
            using var other = new LibraryService(data.Path);
            var next = new MainViewModel(other, new ThumbnailService(other));
            try
            {
                window.DataContext = next; // the switch

                Assert.Empty(move.Items);
                Assert.Null(move.CommandParameter);
                Assert.Null(move.Command);
            }
            finally
            {
                next.PrepareForClose();
                other.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void AFolderOnAMissingShare_IsStillListed()
    {
        // Nothing is read from disk to list them (R6): a folder on a share that isn't there is listed all the same.
        WithMenu([@"\\no-such-host.invalid\share\Pictures"], (window, _, tile, menu) =>
        {
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);

            Assert.Equal("Pictures", ((MenuItem)Item(menu, "MoveToItem").Items[0]!).Header);
        });
    }

    [Fact]
    public void AnUnderscoreInAName_IsShownAsWritten()
    {
        // A menu header's _ marks an access key: a folder named My_Photos must read My_Photos, not MyPhotos.
        WithMenu([@"C:\My_Photos"], (window, _, tile, menu) =>
        {
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);

            Assert.Equal("My__Photos", ((MenuItem)Item(menu, "MoveToItem").Items[0]!).Header);
        });
    }

    [Fact]
    public void TheTileMenu_HasDelete_AfterMoveTo_WithASeparatorBefore()
    {
        WithMenu([], (window, vm, tile, menu) =>
        {
            window.PrepareTileMenu(tile, ModifierKeys.None, fromKeyboard: false);
            var items = menu.Items.Cast<object>().ToList();
            var move = items.IndexOf(Item(menu, "MoveToItem"));
            var delete = Item(menu, "DeleteItem");

            Assert.IsType<Separator>(items[move + 1]);
            Assert.Same(delete, items[move + 2]);
            Assert.Equal("Delete", delete.Header);
            Assert.Equal("Data.DeleteCommand", System.Windows.Data.BindingOperations.GetBinding(delete, MenuItem.CommandProperty)?.Path?.Path);
        });
    }

    [Theory]
    [InlineData(-1, -1, true)]   // Shift+F10, the menu key: no pointer
    [InlineData(-1, 20, true)]
    [InlineData(20, -1, true)]   // either one (review round 2, R nit 5)
    [InlineData(10, 20, false)]  // a right-click
    [InlineData(0, 0, false)]
    public void AMenuOpenedFromTheKeyboard_IsToldByItsPointer(double left, double top, bool fromKeyboard) =>
        Assert.Equal(fromKeyboard, MainWindow.OpenedFromKeyboard(left, top)); // review round 1, R nit 4

    [Theory]
    [InlineData(ModifierKeys.None, false, false)]
    [InlineData(ModifierKeys.Shift, false, true)]   // Shift+right-click
    [InlineData(ModifierKeys.Shift, true, false)]   // Shift+F10: a menu opened from the keyboard (review m5)
    [InlineData(ModifierKeys.None, true, false)]    // the menu key
    [InlineData(ModifierKeys.Control | ModifierKeys.Shift, false, true)]
    public void DeletePermanently_ShowsOnlyOnAShiftRightClick(ModifierKeys modifiers, bool fromKeyboard, bool shown)
    {
        WithMenu([], (window, _, tile, menu) =>
        {
            window.PrepareTileMenu(tile, modifiers, fromKeyboard);

            var permanent = Item(menu, "DeletePermanentlyItem");
            Assert.Equal(shown ? Visibility.Visible : Visibility.Collapsed, permanent.Visibility);
            Assert.Equal("Delete permanently…", permanent.Header);
            Assert.Equal("Data.DeletePermanentlyCommand", System.Windows.Data.BindingOperations.GetBinding(permanent, MenuItem.CommandProperty)?.Path?.Path);
            var items = menu.Items.Cast<object>().ToList();
            Assert.Equal(items.IndexOf(Item(menu, "DeleteItem")) + 1, items.IndexOf(permanent));
        });
    }
}
