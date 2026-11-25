using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Aperture.App;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The toolbar (0.9.3 item 4; Paul: "the search box covers other top-bar controls. Let the top bar content wrap onto more
/// lines when space is tight so no control is ever hidden. Alternative/complement: collapse the search box horizontally
/// to a roughly 3:2 pill-shaped magnifying-glass button until it's clicked"). The real window, shown off screen at the
/// widths given; focus is driven through the window's own entry points (an off-screen window isn't activated).
/// </summary>
public class ToolbarLayoutTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private sealed class View
    {
        public required MainWindow Window { get; init; }
        public required MainViewModel Vm { get; init; }
        public FrameworkElement Bar => (FrameworkElement)Window.FindName("Toolbar");
        public Panel Actions => (Panel)Window.FindName("ToolbarActions");
        public FrameworkElement Search => (FrameworkElement)Window.FindName("SearchBorder");
        public ButtonBase Pill => (ButtonBase)Window.FindName("SearchPill");
        public FrameworkElement Menu => (FrameworkElement)Window.FindName("SettingsToggle");

        public void Resize(double width)
        {
            Window.Width = width;
            Settle();
        }

        public Rect BoundsOf(FrameworkElement element) =>
            element.TransformToAncestor(Bar).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

        // Each control the bar shows: every group of actions, the search (box or pill) and the menu button.
        public List<(string Name, Rect Bounds)> Controls() =>
        [
            .. Actions.Children.OfType<FrameworkElement>().Where(c => c.IsVisible).Select((c, i) => ($"action {i}", BoundsOf(c))),
            .. new[] { Search, (FrameworkElement)Pill, Menu }.Where(c => c.IsVisible).Select(c => (c.Name, BoundsOf(c))),
        ];
    }

    private static void Settle() => Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(250));

    private static void WithWindow(double width, Action<View> body, string[]? tags = null)
    {
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("a.jpg"), 16, 12);
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Path, "Photos"));
            if (tags is not null)
                library.SaveAnnotation(photos.Combine("a.jpg"), tags, "");
            var vm = new MainViewModel(library, new ThumbnailService(library));
            var window = new MainWindow
            {
                Width = width, Height = 700, DataContext = vm,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                ShowActivated = false, ShowInTaskbar = false,
            };
            try
            {
                window.Show();
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView, Wait));
                Settle();
                body(new View { Window = window, Vm = vm });
            }
            finally
            {
                window.Close();
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    private static void AssertNothingCutOffOrCovered(View v, double width)
    {
        var bar = new Rect(0, 0, v.Bar.ActualWidth, v.Bar.ActualHeight);
        var controls = v.Controls();
        foreach (var (name, bounds) in controls)
        {
            Assert.True(bounds.Width > 0, $"{name} has no width at {width}");
            Assert.True(bar.Contains(bounds), $"{name} {bounds} is outside the bar {bar} at {width}");
        }
        for (var i = 0; i < controls.Count; i++)
            for (var j = i + 1; j < controls.Count; j++)
            {
                var overlap = Rect.Intersect(controls[i].Bounds, controls[j].Bounds);
                Assert.True(overlap.IsEmpty || overlap.Width < 0.5 || overlap.Height < 0.5,
                    $"{controls[i].Name} {controls[i].Bounds} and {controls[j].Name} {controls[j].Bounds} overlap at {width}");
            }
        // Each action group is whole: none is narrower than it asks to be (a clipped StackPanel was the bug).
        foreach (var group in v.Actions.Children.OfType<FrameworkElement>().Where(c => c.IsVisible))
            Assert.True(group.ActualWidth + 0.5 >= group.DesiredSize.Width - group.Margin.Left - group.Margin.Right,
                $"a group is cut at {width}: {group.ActualWidth} of {group.DesiredSize.Width}");
    }

    [Fact]
    public void AtEveryWidth_NoControlIsCutOffOrCovered()
    {
        WithWindow(1280, v =>
        {
            Assert.True(v.Window.MinWidth > 0, "the window has no minimum width");
            foreach (var width in new[] { 1280.0, 1000, 800, 700, v.Window.MinWidth })
            {
                v.Resize(width);
                AssertNothingCutOffOrCovered(v, width);
            }
        });
    }

    // How many lines the actions take: groups whose rows overlap are on one line.
    private static int Lines(View v)
    {
        var rows = v.Actions.Children.OfType<FrameworkElement>().Where(c => c.IsVisible).Select(c => v.BoundsOf(c)).ToList();
        var lines = new List<Rect>();
        foreach (var row in rows.OrderBy(r => r.Top))
        {
            if (lines.Count > 0 && row.Top < lines[^1].Bottom - 1)
                lines[^1] = Rect.Union(lines[^1], row);
            else
                lines.Add(row);
        }
        return lines.Count;
    }

    [Fact]
    public void AWideWindow_KeepsOneLine_AndTheFullSearchBox()
    {
        WithWindow(1400, v =>
        {
            Assert.Equal(1, Lines(v));
            Assert.True(v.Search.IsVisible);
            Assert.False(v.Pill.IsVisible);
            Assert.Equal(320, v.Search.ActualWidth);
        });
    }

    [Fact]
    public void WhenTight_TheSearchIsAPill_3to2_AndTheActionsWrap()
    {
        WithWindow(800, v =>
        {
            Assert.False(v.Search.IsVisible);
            Assert.True(v.Pill.IsVisible);
            var ratio = v.Pill.ActualWidth / v.Pill.ActualHeight;
            Assert.InRange(ratio, 1.3, 1.7);
            v.Resize(v.Window.MinWidth);
            Assert.True(Lines(v) > 1, "the actions didn't wrap at the minimum width");
        });
    }

    [Fact]
    public void ThePill_ExpandsOnClick_AndCollapsesWhenLeftEmpty()
    {
        WithWindow(800, v =>
        {
            v.Pill.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Settle();
            Assert.True(v.Search.IsVisible);
            Assert.False(v.Pill.IsVisible);
            AssertNothingCutOffOrCovered(v, 800); // the actions make room (they wrap)

            // Focus leaves the box (where focus reached it: a window not activated may not have given it any), and the
            // blur's own entry point runs either way.
            ((UIElement)v.Window.FindName("ItemsList")).Focus();
            v.Window.SearchBlurred();
            Settle();
            Assert.False(v.Search.IsVisible);
            Assert.True(v.Pill.IsVisible);
        });
    }

    [Theory]
    [InlineData(Key.F, ModifierKeys.Control)]
    [InlineData(Key.Oem2, ModifierKeys.None)] // "/"
    public void SlashAndCtrlF_ExpandBeforeFocusing(Key key, ModifierKeys modifiers)
    {
        WithWindow(800, v =>
        {
            Assert.False(v.Search.IsVisible);

            Assert.True(v.Window.SearchKey(key, modifiers));
            Settle();

            Assert.True(v.Search.IsVisible);
        });
    }

    [Fact]
    public void WithText_TheSearchStaysOpen_AndClearingItUnfocusedCollapsesIt()
    {
        WithWindow(800, v =>
        {
            v.Vm.SearchInput = "beach";
            Settle();
            Assert.True(v.Search.IsVisible); // text, unfocused: still a box
            AssertNothingCutOffOrCovered(v, 800);

            v.Vm.ClearSearchCommand.Execute(null); // the ✕
            Settle();

            Assert.False(v.Search.IsVisible);
            Assert.True(v.Pill.IsVisible);
        });
    }

    [Fact]
    public void AtTheMinimumWidth_TextDoesntPushTheActionsOut()
    {
        WithWindow(1000, v =>
        {
            v.Resize(v.Window.MinWidth);
            v.Vm.SearchInput = "beach";
            Settle();

            Assert.True(v.Search.IsVisible);
            Assert.True(v.Search.ActualWidth < 320, $"the box kept its full width ({v.Search.ActualWidth}) at the minimum");
            Assert.True(v.Search.ActualWidth >= 120);
            AssertNothingCutOffOrCovered(v, v.Window.MinWidth);
        });
    }

    [Fact]
    public void ALongSyncStatus_StillFits()
    {
        WithWindow(1000, v =>
        {
            v.Vm.SyncStatus = "Indexing A Folder With A Very Long Name Indeed, Longer Than Any Sensible One: 12,345 of 67,890 files";
            Settle();

            AssertNothingCutOffOrCovered(v, 1000);
            v.Resize(v.Window.MinWidth);
            AssertNothingCutOffOrCovered(v, v.Window.MinWidth);
        });
    }

    [Fact]
    public void TheQuickPicks_OpenUnderTheExpandedBox()
    {
        // T3: the tag quick-picks are placed below the search box; expanded from the pill, the box is laid out at its
        // width before the picks open (an off-screen window's popup is kept on the screen, so its place is read this way).
        WithWindow(800, v =>
        {
            var popup = (Popup)v.Window.FindName("QuickPicksPopup");
            Assert.Same(v.Search, popup.PlacementTarget);
            Assert.Equal(PlacementMode.Bottom, popup.Placement);
            double? widthWhenOpened = null;
            v.Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.QuickPicksOpen) && v.Vm.QuickPicksOpen)
                    widthWhenOpened = v.Search.ActualWidth;
            };

            v.Window.SearchKey(Key.F, ModifierKeys.Control);
            v.Vm.OpenQuickPicks(); // what the box's focus does
            Settle();

            Assert.True(v.Vm.QuickPicksOpen);
            Assert.True(widthWhenOpened >= 120, $"the picks opened against a box {widthWhenOpened} wide");
        }, tags: ["beach"]);
    }
}
