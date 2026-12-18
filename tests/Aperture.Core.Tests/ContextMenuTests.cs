using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Aperture.App;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The right-click menus' new items, read from the window's own XAML (0.9.2 C6, M1): a folder's Online-only files
/// submenu and a tile's Move to…, each bound to the command it says.
/// </summary>
public class ContextMenuTests
{
    private static string? PathOf(DependencyObject target, DependencyProperty property) =>
        BindingOperations.GetBinding(target, property)?.Path?.Path;

    [Fact]
    public void TheFolderMenu_HasOnlineOnlyFiles_WithTheFourAnswers_TheOneInForceChecked()
    {
        Sta.Run(() =>
        {
            var window = new MainWindow();
            var tree = (TreeView)window.FindName("FolderTreeView");
            var row = (DependencyObject)tree.ItemTemplate.LoadContent();
            var menu = ((FrameworkElement)row).ContextMenu ?? throw new Xunit.Sdk.XunitException("no folder menu");

            var onlineOnly = Assert.Single(menu.Items.OfType<MenuItem>(), i => i.Header as string == "Online-only files");
            var answers = onlineOnly.Items.OfType<MenuItem>().ToList();

            Assert.Equal(["Ask each time", "Skip", "Index in the background", "Index now"], answers.Select(i => i.Header as string));
            Assert.Equal(["Ask", "Skip", "Background", "Now"], answers.Select(i => i.CommandParameter as string));
            Assert.All(answers, i => Assert.Equal("Root.SetOnlineOnlyCommand", PathOf(i, MenuItem.CommandProperty)));
            Assert.Equal(
                ["Root.OnlineOnlyAsks", "Root.OnlineOnlySkips", "Root.OnlineOnlyInBackground", "Root.OnlineOnlyNow"],
                answers.Select(i => PathOf(i, MenuItem.IsCheckedProperty)));
            window.Close();
        });
    }

    // --- 0.9.3 items 7 and 8: a folder's tooltip is its full path; every folder's menu opens its containing folder. ---

    // The folder list's row and its menu, as the template makes them, for a node of the given kind.
    private static (FrameworkElement Row, ContextMenu Menu) FolderRow(MainWindow window, App.ViewModels.FolderNodeVm node)
    {
        var tree = (TreeView)window.FindName("FolderTreeView");
        var row = (FrameworkElement)tree.ItemTemplate.LoadContent();
        row.DataContext = node;
        var menu = row.ContextMenu ?? throw new Xunit.Sdk.XunitException("no folder menu");
        menu.DataContext = node; // as the menu gets its row's when it opens
        // Bindings on elements outside a window are made at DataBind priority: let them be.
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        return (row, menu);
    }

    private static App.ViewModels.FolderNodeVm Node(bool isRoot)
    {
        var root = isRoot ? new App.ViewModels.RootVm(new Models.Root { Id = 1, Path = @"C:\Photos", Alias = "Photos" },
            (_, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => { }) : null;
        return new App.ViewModels.FolderNodeVm(1, isRoot ? "" : "Trips", isRoot ? "Photos" : "Trips", isRoot, hasChildren: false,
            root, count: 1, (_, _) => []) { FullPath = isRoot ? @"C:\Photos" : @"C:\Photos\Trips" };
    }

    private static List<string?> VisibleHeaders(ContextMenu menu) =>
        [.. menu.Items.OfType<Control>().Where(i => i.Visibility == Visibility.Visible)
            .Select(i => i is MenuItem m ? m.Header as string : "—")];

    [Fact]
    public void TheFolderRowsToolTip_IsItsFullPath()
    {
        Sta.Run(() =>
        {
            var window = new MainWindow();
            var (row, _) = FolderRow(window, Node(isRoot: false));

            Assert.Equal("ToolTipPath", PathOf(row, FrameworkElement.ToolTipProperty)); // without a \\?\ (review round 28)
            Assert.Equal(@"C:\Photos\Trips", row.ToolTip);
            window.Close();
        });
    }

    [Fact]
    public void ATopLevelFolder_HasOpenContainingFolderFirst_ThenOpenInFileExplorer_ThenItsOwnItems()
    {
        Sta.Run(() =>
        {
            var window = new MainWindow();
            var (_, menu) = FolderRow(window, Node(isRoot: true));
            var headers = VisibleHeaders(menu);

            Assert.Equal("Open containing folder", headers[0]);
            Assert.Equal("Open in File Explorer", headers[1]); // 0.9.4 item 4
            Assert.Equal(["—", "Show everything inside", "—"], headers[2..5]); // item 10
            Assert.Contains("Include subfolders", headers);
            Assert.Contains("Rename", headers);
            Assert.Contains("Remove folder", headers);
            Assert.DoesNotContain("Pause indexing", headers); // not indexing now
            var open = (MenuItem)menu.Items[0];
            Assert.Equal("Data.OpenFolderLocationCommand", PathOf(open, MenuItem.CommandProperty));
            Assert.Same(menu.DataContext, open.CommandParameter); // the folder the menu was opened on
            var inside = (MenuItem)menu.Items[1];
            Assert.Equal("Data.OpenFolderInExplorerCommand", PathOf(inside, MenuItem.CommandProperty));
            Assert.Same(menu.DataContext, inside.CommandParameter);
            Assert.Equal(Visibility.Visible, menu.Visibility);
            window.Close();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryFoldersShowEverythingInside_IsCheckable_BoundTwoWay_AndShowsTheDepthIcon(bool isRoot)
    {
        // 0.9.4 item 10 (V1, V3): the menu item checks the node's flag both ways; while it's on, the Depth icon shows, and a
        // subfolder's plain folder icon gives way to it.
        Sta.Run(() =>
        {
            var window = new MainWindow();
            var node = Node(isRoot);
            var (row, menu) = FolderRow(window, node);
            var item = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == "Show everything inside");
            var binding = BindingOperations.GetBinding(item, MenuItem.IsCheckedProperty);
            var depth = (FrameworkElement)Descendants(row).OfType<Image>().Single(i => i.Name == "DepthIcon");
            var plain = (FrameworkElement)Descendants(row).OfType<System.Windows.Shapes.Path>().Single(p => p.Name == "FolderIcon");

            Assert.True(item.IsCheckable);
            Assert.Equal("ShowsEverythingInside", binding?.Path.Path);
            Assert.Equal(BindingMode.TwoWay, binding!.Mode);
            Assert.False(item.IsChecked);
            Assert.Equal(Visibility.Collapsed, depth.Visibility);
            Assert.Equal(isRoot ? Visibility.Collapsed : Visibility.Visible, plain.Visibility);

            item.IsChecked = true; // as a click on it does
            Settle();

            Assert.True(node.ShowsEverythingInside);
            Assert.Equal(Visibility.Visible, depth.Visibility);
            Assert.Equal(Visibility.Collapsed, plain.Visibility);
            window.Close();
        });
    }

    private static void Settle() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var below in Descendants(child))
                yield return below;
        }
    }

    [Fact]
    public void ASubfolder_HasAMenuOfThatAlone()
    {
        Sta.Run(() =>
        {
            var window = new MainWindow();
            var (_, menu) = FolderRow(window, Node(isRoot: false));

            Assert.Equal(Visibility.Visible, menu.Visibility);
            Assert.Equal(["Open containing folder", "Open in File Explorer", "—", "Show everything inside"], VisibleHeaders(menu));
            window.Close();
        });
    }

    [Fact]
    public void TheTileMenu_HasMoveTo_AfterCut()
    {
        Sta.Run(() =>
        {
            var window = new MainWindow();
            var menu = ((ListBox)window.FindName("ItemsList")).ContextMenu!;
            var items = menu.Items.OfType<MenuItem>().ToList();

            var cut = items.FindIndex(i => i.Header as string == "Cut");
            var move = items.FindIndex(i => i.Header as string == "Move to…");
            Assert.Equal(cut + 1, move);
            Assert.Equal("Data.MoveToCommand", PathOf(items[move], MenuItem.CommandProperty));
            Assert.Equal("Data.CutFileCommand", PathOf(items[cut], MenuItem.CommandProperty)); // the selection's
            window.Close();
        });
    }

    [Fact]
    public void QuickViewsMenu_CopiesCutsAndDeletesTheItemShown_DeletePermanentlyOnAShiftRightClickOnly()
    {
        Sta.Run(() =>
        {
            var window = new MainWindow();
            var menu = (ContextMenu)window.FindResource("PreviewContextMenu");
            var items = menu.Items.OfType<MenuItem>().ToList();

            Assert.Equal("Data.CopyShownFileCommand", PathOf(items.Single(i => i.Header as string == "Copy"), MenuItem.CommandProperty));
            Assert.Equal("Data.CutShownFileCommand", PathOf(items.Single(i => i.Header as string == "Cut"), MenuItem.CommandProperty));
            Assert.DoesNotContain(items, i => i.Header as string == "Move to…");
            // 0.9.4 item 2: Delete, and Delete permanently… on a right-click with Shift held, for the item shown.
            var delete = items.Single(i => i.Header as string == "Delete");
            var permanently = items.Single(i => i.Header as string == "Delete permanently…");
            Assert.Equal("Data.DeleteShownFileCommand", PathOf(delete, MenuItem.CommandProperty));
            Assert.Equal("Data.DeleteShownFilePermanentlyCommand", PathOf(permanently, MenuItem.CommandProperty));
            Assert.Equal("Data.PreviewTile", PathOf(delete, MenuItem.CommandParameterProperty));
            Assert.Equal("Data.PreviewTile", PathOf(permanently, MenuItem.CommandParameterProperty));
            Assert.Equal(items.IndexOf(delete) + 1, items.IndexOf(permanently));
            Assert.Equal(Visibility.Collapsed, permanently.Visibility);
            MainWindow.PreparePreviewMenu(menu, ModifierKeys.Shift, fromKeyboard: false);
            Assert.Equal(Visibility.Visible, permanently.Visibility);
            MainWindow.PreparePreviewMenu(menu, ModifierKeys.Shift, fromKeyboard: true);  // Shift+F10, the menu key
            Assert.Equal(Visibility.Collapsed, permanently.Visibility);
            MainWindow.PreparePreviewMenu(menu, ModifierKeys.Shift, fromKeyboard: false);
            MainWindow.PreparePreviewMenu(menu, ModifierKeys.None, fromKeyboard: false);  // the next plain right-click
            Assert.Equal(Visibility.Collapsed, permanently.Visibility);
            Assert.Equal(Visibility.Visible, delete.Visibility);
            // No keys shown: Ctrl+C / Ctrl+X act on the grid's selection, not the item shown (round 1, A-N4).
            Assert.All(items.Where(i => i.Header as string is "Copy" or "Cut"), i => Assert.True(string.IsNullOrEmpty(i.InputGestureText)));
            window.Close();
        });
    }

    [Fact]
    public void QuickViewAndThePreviewPane_PrepareTheSharedMenu_AsItOpens()
    {
        Sta.Run(() =>
        {
            var window = new MainWindow();
            foreach (var name in (ReadOnlySpan<string>)["QuickLookImageArea", "PreviewImageHost"])
            {
                var host = (FrameworkElement)window.FindName(name);
                var menu = Assert.IsType<ContextMenu>(host.ContextMenu);
                var permanently = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Tag, "DeletePermanently"));
                permanently.Visibility = Visibility.Visible;
                // A right-click's opening (a pointer at 10, 10), as WPF raises it on the element: its handler prepares the menu.
                var opening = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs),
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
                    [host, true, 10.0, 10.0], null)!;
                host.RaiseEvent(opening);
                Assert.Equal(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? Visibility.Visible : Visibility.Collapsed,
                    permanently.Visibility);
            }
            window.Close();
        });
    }
}
