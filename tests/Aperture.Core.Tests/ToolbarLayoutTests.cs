using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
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
/// widths given. Focus is driven through the window's own entry points and its focus seam: an off-screen window can be
/// activated, and another window taking activation (a second test run, the user's own) blurs the box under a test
/// (review round 4, D-1), so no test leans on the real focus staying where it was put.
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
            var window = OnScreen.OffScreen(new MainWindow { Width = width, Height = 700, DataContext = vm });
            try
            {
                window.Show();
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView, Wait));
                KeepThePicksShut(window);
                // No real focus (review round 46, D F-1: these tests' window, activated, held the keyboard from whatever the
                // user was typing in for up to 51 s; Keyboard.ClearFocus activated it). The tests that read it set their own.
                window.FocusSearchBox = () => { };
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

    // The tag picks' popup shows as QuickPicksOpen says (asserted here, for every test); then it's kept shut, as WPF keeps a
    // popup on the screen whatever its window's place (review round 46, R F-1: it flashed up, topmost, on this PC's left
    // monitor). What the tests read of the picks is the flag, the panel's width and the popup's offset; none needs it open.
    private static void KeepThePicksShut(MainWindow window)
    {
        var popup = (Popup)window.FindName("QuickPicksPopup");
        var binding = BindingOperations.GetBinding(popup, Popup.IsOpenProperty);
        Assert.Equal(nameof(MainViewModel.QuickPicksOpen), binding?.Path.Path);
        Assert.Equal(BindingMode.OneWay, binding!.Mode);
        Assert.True(binding.Source is null && binding.ElementName is null && binding.RelativeSource is null); // the view model's
        BindingOperations.ClearBinding(popup, Popup.IsOpenProperty);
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
        // Each label goes with its control as one piece, so a line never ends on a lone label (item 4's design; review
        // round 41, R N-1: "Sort" or "Show" put in a group of its own passed every test, split from its control at 560–628
        // and 680–804).
        // "Show" with both its boxes (review round 42, D F-1: Videos in a group of its own passed, apart at 752–804).
        var all = Descendants(v.Actions).OfType<FrameworkElement>().ToList();
        var pictures = all.OfType<CheckBox>().Single(c => c.Content as string == "Pictures");
        var pieces = new (string Name, FrameworkElement Before, FrameworkElement After)[]
        {
            ("Sort", all.OfType<TextBlock>().Single(t => t.Text == "Sort"), all.OfType<ComboBox>().Single()),
            ("Show", all.OfType<TextBlock>().Single(t => t.Text == "Show"), pictures),
            ("Pictures", pictures, all.OfType<CheckBox>().Single(c => c.Content as string == "Videos")),
        };
        foreach (var (name, before, after) in pieces)
        {
            var (b, a) = (v.BoundsOf(before), v.BoundsOf(after));
            Assert.True(Math.Abs((b.Top + b.Bottom) / 2 - (a.Top + a.Bottom) / 2) < 8 && b.Right <= a.Left + 0.5,
                $"\"{name}\" {b} isn't just before what goes with it {a} on its line at {width}");
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var deeper in Descendants(child))
                yield return deeper;
        }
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

    [WideScreenFact(1300)]
    public void TheBoxIsNeverNarrowerThan200OnOneLine_AndThePillComesWhen200DoesntFit()
    {
        // Review round 43, D F-1 (T2: the box takes the room beside the actions "down to 200", and when not even 200 fits the
        // bar is tight: the pill; lens D's probe): pinned from above only, any threshold from 74 to 253 passed (the one
        // beside it, 120, passed the whole suite). Swept 5 at a time: never a box under 200 on one line; and once the pill
        // comes, a pixel at a time back up to where the box returns: there it's 200, give or take a pixel's rounding (review
        // round 44, R: 5 at a time let 201–204 pass, and assumed each step moved the box by exactly 5, as only 96 dpi does).
        WithWindow(1300, v =>
        {
            for (var w = 1300.0; w >= 1000; w -= 5)
            {
                v.Resize(w);
                if (!v.Search.IsVisible)
                {
                    for (var up = w + 1; up <= w + 5; up++)
                    {
                        v.Resize(up);
                        if (v.Search.IsVisible)
                        {
                            Assert.True(v.Search.ActualWidth is >= 200 and < 202, $"the box returns {v.Search.ActualWidth} wide at {up}");
                            return;
                        }
                    }
                    Assert.Fail($"the pill at {w}, and no box within 5 wider");
                }
                Assert.True(v.Search.ActualWidth >= 200, $"a box {v.Search.ActualWidth} wide on one line at {w}");
            }
            Assert.Fail("never a pill");
        });
    }

    [WideScreenFact(1400)]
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
            var focused = true;
            v.Window.SearchFocused = () => focused; // the click's focus, held whatever else takes activation meanwhile
            var focusedOn = new List<bool>();
            v.Window.FocusSearchBox = () => focusedOn.Add(v.Search.IsVisible); // the cursor put in the box (review round 5, R nit 4)
            Press.Button((Button)v.Pill); // as UI Automation presses it: shown, its own OnClick (review round 44, R N-2)
            Settle();
            Assert.Equal([true], focusedOn); // once, the box already shown
            Assert.True(v.Search.IsVisible);
            Assert.False(v.Pill.IsVisible);
            AssertNothingCutOffOrCovered(v, 800); // the actions make room (they wrap)

            // Focus leaves the box (no real focus: see WithWindow), and the blur's own entry point runs.
            focused = false;
            v.Window.SearchBlurred();
            Settle();
            Assert.False(v.Search.IsVisible);
            Assert.True(v.Pill.IsVisible);
        });
    }

    [Theory]
    [InlineData(Key.F, ModifierKeys.Control)]
    [InlineData(Key.F, ModifierKeys.Control | ModifierKeys.Shift)] // as before 0.9.3: Ctrl with anything (round 1, R nit 3)
    [InlineData(Key.Oem2, ModifierKeys.None)] // "/"
    public void SlashAndCtrlF_ExpandBeforeFocusing(Key key, ModifierKeys modifiers)
    {
        WithWindow(800, v =>
        {
            Assert.False(v.Search.IsVisible);
            var focusedOn = new List<bool>();
            v.Window.FocusSearchBox = () => focusedOn.Add(v.Search.IsVisible); // the cursor put in the box (review round 5, R nit 4)

            Assert.True(v.Window.SearchKey(key, modifiers));
            v.Window.SearchFocused = () => true; // the key's focus, held (see the class's note)
            Settle();

            Assert.Equal([true], focusedOn); // expanded before it was focused: a collapsed box can't take focus
            Assert.True(v.Search.IsVisible);
        });
    }

    [Theory]
    [InlineData(Key.F, ModifierKeys.Control)]
    [InlineData(Key.Oem2, ModifierKeys.None)] // "/"
    public void TheWindowsOwnKeyHandler_ExpandsTheSearch_BeforeFocusingIt(Key key, ModifierKeys modifiers)
    {
        // Review round 42, R N-1 (T2: "Clicking the pill, Ctrl+F or / expands it and puts the cursor in it"; lens R's probe):
        // the test above calls SearchKey itself; this one presses the key into the window's own handler, as the keyboard
        // sends it. Put back to 0.9.2's direct focus (the box collapsed on a tight bar), it would focus nothing.
        WithWindow(800, v =>
        {
            Assert.False(v.Search.IsVisible);
            var focusedOn = new List<bool>();
            v.Window.FocusSearchBox = () => focusedOn.Add(v.Search.IsVisible);
            v.Window.ModifiersNow = () => modifiers;
            var press = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(v.Window)!, 0, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };

            v.Window.RaiseEvent(press);
            v.Window.SearchFocused = () => true;
            Settle();

            Assert.True(press.Handled);
            Assert.Equal([true], focusedOn);
            Assert.True(v.Search.IsVisible);
        });
    }

    [Fact]
    public void TheBoxsOwnBlur_LeftEmptyOnATightBar_MakesItAPill()
    {
        // Review round 42, R N-1 (T2: "a pill exactly when it's empty, unfocused and tight… checked on every change of text,
        // focus and size"; lens R's probe): the tests above call SearchBlurred themselves; this one sends the box's own
        // LostKeyboardFocus. Without the handler's call, a pill clicked open and left empty stayed a box for the session.
        WithWindow(800, v =>
        {
            var focused = true;
            v.Window.SearchFocused = () => focused;
            v.Window.FocusSearchBox = () => { };
            Press.Button((Button)v.Pill); // as UI Automation presses it: shown, its own OnClick (review round 44, R N-2)
            Settle();
            Assert.True(v.Search.IsVisible);

            focused = false;
            var box = (UIElement)v.Window.FindName("SearchBox");
            box.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, (IInputElement)box, null)
            {
                RoutedEvent = Keyboard.LostKeyboardFocusEvent,
            });
            Settle();

            Assert.False(v.Search.IsVisible);
            Assert.True(v.Pill.IsVisible);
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

    [Theory]
    [InlineData(false, false, false, false, false)] // room for the box: never a pill
    [InlineData(true, false, false, false, true)]   // tight, empty, not wanted, not focused: the pill
    [InlineData(true, true, false, false, false)]   // text in it
    [InlineData(true, false, true, false, false)]   // opened (the pill, Ctrl+F, /) and not left
    [InlineData(true, false, false, true, false)]   // focused (a click in the box on a wide window, then it narrowed)
    public void ThePillRule(bool tight, bool hasText, bool wanted, bool focused, bool pill) =>
        Assert.Equal(pill, MainWindow.ShowsSearchPill(tight, hasText, wanted, focused)); // review round 1, D-2a

    [WideScreenFact(1400)]
    public void AFocusedEmptyBox_StaysABox_WhenTheBarTurnsTight()
    {
        WithWindow(1400, v =>
        {
            Assert.True(v.Search.IsVisible);
            v.Window.SearchFocused = () => true; // the user clicked in the box (no Ctrl+F, no pill)

            v.Resize(800);

            Assert.True(v.Search.IsVisible, "the box went to a pill under the caret");
            v.Window.SearchFocused = () => false;
            v.Window.SearchBlurred();
            Settle();
            Assert.True(v.Pill.IsVisible);
        });
    }

    [WideScreenFact(1280)]
    public void TheDefaultWidth_KeepsABox_OnOneLine()
    {
        // Review round 1 (R, a note for Paul): at the window's default width the full box didn't fit beside the actions,
        // so a new window showed the pill. A narrower box (down to 200) comes first.
        WithWindow(1280, v =>
        {
            Assert.True(v.Search.IsVisible);
            Assert.False(v.Pill.IsVisible);
            Assert.InRange(v.Search.ActualWidth, 200, 320);
            Assert.Equal(1, Lines(v));
            AssertNothingCutOffOrCovered(v, 1280);
        });
    }

    [WideScreenTheory(1600)]
    [InlineData(1600, 280, 280)] // room to spare: its most
    [InlineData(1400, 161, 279)] // what's left beside the full box
    public void ALongStatus_TakesWhatsLeft_UpToItsMost(double width, double least, double most) =>
        LongStatusWidth(width, least, most);

    [Fact]
    public void ALongStatusOnATightBar_TakesExactlyItsAllowance() =>
        LongStatusWidth(1000, 160, 160); // fits CI's narrow screen, which skips the wide rows

    private static void LongStatusWidth(double width, double least, double most)
    {
        // T2 (review round 4, R F-2 / D nit 3c): the status takes what's left on the line beside the box, up to 280; on a
        // tight bar, its allowance.
        WithWindow(width, v =>
        {
            v.Vm.SyncStatus = "Indexing Camera Uploads: 1,234 of 12,345 files, and a good deal more besides";
            Settle();

            var status = (FrameworkElement)v.Window.FindName("SyncStatusPill");
            Assert.InRange(status.ActualWidth, least, most);
            AssertNothingCutOffOrCovered(v, width);
        });
    }

    [Fact]
    public void ALongSyncStatus_IsCutWithAnEllipsis_AndItsTooltipHasItWhole()
    {
        // Review round 39, R N-2 (T2: the status "is cut with an ellipsis (its tooltip has it whole)"): at its cap, a long
        // status is cut with a sign that it was, and can be read whole. Its sibling, the tile's name line, is pinned so too.
        WithWindow(1280, v =>
        {
            const string long_ = "Indexing Camera Uploads: 1,234 of 12,345 files, and a good deal more besides that";
            v.Vm.SyncStatus = long_;
            Settle();

            var text = Assert.IsType<TextBlock>(((Border)v.Window.FindName("SyncStatusPill")).Child);
            Assert.Equal(TextTrimming.CharacterEllipsis, text.TextTrimming);
            Assert.Equal(long_, text.ToolTip);
        });
    }

    [WideScreenFact(1600)]
    public void ALongSyncStatusOnAWideWindow_KeepsTheFullBox()
    {
        // Review round 1, D-2b: the status's cap keeps a long folder name from pushing a wide window's search into a pill.
        WithWindow(1600, v =>
        {
            v.Vm.SyncStatus = "Indexing A Folder With A Very Long Name Indeed, Longer Than Any Sensible One: 12,345 of 67,890 files";
            Settle();

            Assert.True(v.Search.IsVisible);
            Assert.Equal(320, v.Search.ActualWidth);
            // It takes what's left beside the box, up to its most (review round 4, D nit 3c): more than its allowance here.
            var status = (FrameworkElement)v.Window.FindName("SyncStatusPill");
            Assert.InRange(status.ActualWidth, 161, 280);
        });
    }

    [Theory]
    [InlineData(1280, "")]
    [InlineData(1280, "beach")]
    [InlineData(1100, "")]
    [InlineData(1100, "beach")]
    [InlineData(1600, "")]
    [InlineData(1000, "")]      // tight, where a short status and a long one left the last line different (review round 3, D-1)
    [InlineData(1040, "")]
    [InlineData(640, "beach")]
    public void TheBarsShape_DoesntFollowTheStatus(double width, string search)
    {
        // Review round 2, R-2: while a folder indexed, the status's text ("Indexing Camera Uploads: 1,234 of 12,345 files")
        // turned the search into a pill and back, and the bar from one line to two: the grid jumped. The status takes what's
        // left, cut with an ellipsis; the pill, the box's width and the bar's height stay as they are.
        WithWindow(width, v =>
        {
            v.Vm.SearchInput = search;
            var shapes = new List<(bool Pill, double Box, double Height)>();
            foreach (var status in new[]
            {
                "12,345 items  ·  up to date", "Indexing…", "Counting files in Camera Uploads… 1,234 so far",
                "Indexing Camera Uploads: 1,234 of 12,345 files", "", "Indexing " + new string('x', 80) + "…",
            })
            {
                v.Vm.SyncStatus = status;
                Settle();
                AssertNothingCutOffOrCovered(v, width);
                shapes.Add((v.Pill.IsVisible, Math.Round(v.Search.ActualWidth), Math.Round(v.Bar.ActualHeight)));
            }

            Assert.Single(shapes.Distinct());
        });
    }

    [Theory]
    [InlineData(1280)] // the box narrower than its full width
    [InlineData(800)]  // a window that opens tight: the box a pill until Ctrl+F (review round 3, R F4)
    public void TheQuickPicks_AreAsWideAsTheBox(double width)
    {
        // Review round 2, R-2 (related): a narrower box (200–319) had a 320-wide panel under it, past its edge.
        WithWindow(width, v =>
        {
            var panel = (FrameworkElement)v.Window.FindName("QuickPickPanel");
            v.Window.SearchKey(Key.F, ModifierKeys.Control);
            v.Window.SearchFocused = () => true; // the key's focus, held (review round 4, D-1: another window's activation)
            v.Vm.OpenQuickPicks();
            Settle();

            Assert.True(v.Search.IsVisible);
            Assert.Equal(Math.Max(200, v.Search.ActualWidth), panel.Width);
            v.Resize(width - 100);
            Assert.True(v.Search.IsVisible);
            Assert.Equal(Math.Max(200, v.Search.ActualWidth), panel.Width);
        }, tags: ["beach"]);
    }

    [Fact]
    public void TheQuickPicks_FollowTheBox_WhenTheBarLaysOutAgain()
    {
        // Review round 8, D-1 (T3): with the picks open, a bar laid out again (the window resized, the box narrower) places
        // them again under the box (a popup doesn't follow its target by itself); with them closed, it leaves them be.
        WithWindow(1280, v =>
        {
            var popup = (Popup)v.Window.FindName("QuickPicksPopup");
            var placed = 0;
            var offset = DependencyPropertyDescriptor.FromProperty(Popup.HorizontalOffsetProperty, typeof(Popup));
            EventHandler counted = (_, _) => placed++;
            offset.AddValueChanged(popup, counted);
            try
            {
                v.Window.FocusSearchBox = () => { }; // no real focus to lose (review round 9, D F-1: the class's note)
                v.Window.SearchKey(Key.F, ModifierKeys.Control);
                v.Window.SearchFocused = () => true; // held (see the class's note)
                v.Vm.OpenQuickPicks();
                Settle();
                Assert.True(v.Vm.QuickPicksOpen);
                // The real focus isn't in the box (see WithWindow; clearing it activated the window, review round 46): the
                // picks stay open all the same, as they do when another window takes activation meanwhile.

                placed = 0;
                v.Resize(1000);
                Assert.True(v.Vm.QuickPicksOpen, "the picks closed as the window was resized");
                Assert.True(placed > 0, "the picks weren't placed again under the box");
                Assert.Equal(0d, popup.HorizontalOffset); // placed again where they were, not nudged along (review round 9, R F-2)

                v.Vm.CloseQuickPicks();
                Settle();
                placed = 0;
                v.Resize(1280);
                Assert.Equal(0, placed);
                Assert.Equal(0d, popup.HorizontalOffset);
            }
            finally
            {
                offset.RemoveValueChanged(popup, counted);
            }
        }, tags: ["beach"]);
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
            v.Window.SearchFocused = () => true; // held (see the class's note)
            v.Vm.OpenQuickPicks(); // what the box's focus does
            Settle();
            Assert.False(popup.IsOpen); // kept shut (see KeepThePicksShut)

            // Read as they opened (a blur from another window's activation may close them since: review round 4, D-1).
            Assert.True(widthWhenOpened >= 120, $"the picks opened against a box {widthWhenOpened} wide");
        }, tags: ["beach"]);
    }
}
