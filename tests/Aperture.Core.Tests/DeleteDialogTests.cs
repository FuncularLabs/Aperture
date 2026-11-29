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
/// Delete's question (0.9.3 item 3, X2–X3): to the Recycle Bin, with a "Never ask again" box and Delete the default; for
/// good, no box, and Cancel the default (Enter doesn't delete for good). Built; and shown modally off screen, its own
/// buttons, Esc and close box pressed (review round 43, R N-1), as OnlineOnlyDialogTests does its sibling's.
/// </summary>
public class DeleteDialogTests
{
    private static T Named<T>(Window window, string name) => (T)window.FindName(name);

    [Theory]
    [InlineData(false, 1, "You can restore it from the Recycle Bin (Windows asks first if it can't put it there). Its tags and notes stay in Aperture, and come back with it.")]
    [InlineData(false, 3, "You can restore them from the Recycle Bin (Windows asks first about any it can't put there). Their tags and notes stay in Aperture, and come back with them.")]
    [InlineData(true, 1, "It won't go to the Recycle Bin. Its tags and notes stay in Aperture.")]
    [InlineData(true, 3, "They won't go to the Recycle Bin. Their tags and notes stay in Aperture.")]
    public void TheDetail_SaysWhereTheyGo_AndThatWindowsAsksFirst(bool permanent, int count, string detail)
    {
        // Review round 19, D F-3 (X2, X4): a file Windows can't recycle (on a network drive) is deleted for good after its own
        // warning; the line didn't say so, and nothing pinned it.
        Assert.Equal(detail, new DeleteQuestion(permanent, count, count == 1 ? "a.jpg" : null).Detail);
    }

    [Fact]
    public void ARecycle_HasTheCheckbox_DeleteIsTheDefault()
    {
        Sta.Run(() =>
        {
            var question = new DeleteQuestion(Permanent: false, Count: 3, OnlyName: null);
            var dialog = new DeleteDialog(question);

            Assert.Equal("Move 3 files to the Recycle Bin?", Named<TextBlock>(dialog, "QuestionText").Text);
            Assert.Equal(question.Detail, Named<TextBlock>(dialog, "DetailText").Text); // shown (review round 20, R N-3)
            Assert.Equal(Visibility.Visible, Named<CheckBox>(dialog, "NeverAskCheck").Visibility);
            Assert.Equal(Visibility.Visible, Named<TextBlock>(dialog, "NeverAskNote").Visibility); // with the box (round 38, D N-4)
            Assert.Equal("Never ask again", Named<CheckBox>(dialog, "NeverAskCheck").Content);
            Assert.False(Named<CheckBox>(dialog, "NeverAskCheck").IsChecked);
            Assert.True(Named<Button>(dialog, "DeleteButton").IsDefault);
            Assert.False(Named<Button>(dialog, "CancelButton").IsDefault);
            Assert.True(Named<Button>(dialog, "CancelButton").IsCancel); // Esc
            Assert.Equal("Delete", dialog.Title);
            Assert.Equal(new DeleteAnswer(false, false), dialog.Answer); // closed without choosing: nothing deleted
        });
    }

    [Fact]
    public void APermanentDelete_HasNoCheckbox_CancelIsTheDefault()
    {
        Sta.Run(() =>
        {
            var question = new DeleteQuestion(Permanent: true, Count: 1, OnlyName: "beach.jpg");
            var dialog = new DeleteDialog(question);

            Assert.Equal("Permanently delete “beach.jpg”? This can't be undone.", Named<TextBlock>(dialog, "QuestionText").Text);
            // X3's own wording for several (review round 43, D F-2: only the one-file form was asserted; the recycle
            // question's is pinned both ways).
            Assert.Equal("Permanently delete 3 files? This can't be undone.", new DeleteQuestion(Permanent: true, Count: 3, OnlyName: null).Text);
            Assert.Equal(question.Detail, Named<TextBlock>(dialog, "DetailText").Text);
            Assert.Equal(Visibility.Collapsed, Named<CheckBox>(dialog, "NeverAskCheck").Visibility);
            Assert.Equal(Visibility.Collapsed, Named<TextBlock>(dialog, "NeverAskNote").Visibility); // X3: nothing to turn back on
            Assert.False(Named<Button>(dialog, "DeleteButton").IsDefault);
            Assert.True(Named<Button>(dialog, "CancelButton").IsDefault);
            Assert.Equal("Delete permanently", Named<Button>(dialog, "DeleteButton").Content);
            Assert.Equal("Delete permanently", dialog.Title);
        });
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)] // a permanent delete's answer never carries the tick
    public void Delete_AnswersGo_WithTheTick(bool permanent, bool ticked, bool neverAsk)
    {
        Sta.Run(() =>
        {
            var dialog = new DeleteDialog(new DeleteQuestion(permanent, 2, null));
            Named<CheckBox>(dialog, "NeverAskCheck").IsChecked = ticked;

            dialog.Choose(go: true);

            Assert.Equal(new DeleteAnswer(true, neverAsk), dialog.Answer);
        });
    }

    [Fact]
    public void Cancel_AnswersNo_AndForgetsTheTick()
    {
        Sta.Run(() =>
        {
            var dialog = new DeleteDialog(new DeleteQuestion(false, 2, null));
            Named<CheckBox>(dialog, "NeverAskCheck").IsChecked = true;

            dialog.Choose(go: false);

            Assert.Equal(new DeleteAnswer(false, false), dialog.Answer);
        });
    }

    // The dialog shown modally off screen, act run once it's drawn; closed after 10 s if act left it open (a failure).
    private static DeleteDialog ShowModally(DeleteQuestion question, Action<DeleteDialog> act, out bool? result)
    {
        DeleteDialog? shown = null;
        bool? dialogResult = null;
        var leftOpen = false;
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var dialog = OnScreen.OffScreen(new DeleteDialog(question));
            dialog.ContentRendered += (_, _) => dialog.Dispatcher.BeginInvoke(() => act(dialog), DispatcherPriority.Background);
            var fallback = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Normal, (_, _) =>
            {
                leftOpen = true;
                dialog.Close();
            }, dialog.Dispatcher);
            dialogResult = dialog.ShowDialog();
            fallback.Stop();
            shown = dialog;
        });
        Assert.False(leftOpen, "the dialog was still open 10 s on");
        result = dialogResult;
        return shown!;
    }

    // Pressed as UI Automation presses it (review round 44, R N-2): a Delete nobody can press (disabled, hidden) fails, and
    // Cancel's own IsCancel close runs.
    private static void Click(DeleteDialog dialog, string name) => Press.Button(Named<Button>(dialog, name));

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void TheDeleteButton_AnswersGo_AndCloses(bool permanent, bool ticked, bool neverAsk)
    {
        // Review round 43, R N-1 (X2, X3; lens R's probe): the button pressed, not Choose called.
        var dialog = ShowModally(new DeleteQuestion(permanent, 2, null), d =>
        {
            Named<CheckBox>(d, "NeverAskCheck").IsChecked = ticked;
            Click(d, "DeleteButton");
        }, out var result);

        Assert.Equal(new DeleteAnswer(true, neverAsk), dialog.Answer);
        Assert.True(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCancelButton_AnswersNo_AndForgetsTheTick(bool permanent)
    {
        // X2: Cancel never saves the tick; X3: it's a permanent delete's default, so it must never delete.
        var dialog = ShowModally(new DeleteQuestion(permanent, 2, null), d =>
        {
            Named<CheckBox>(d, "NeverAskCheck").IsChecked = true;
            Click(d, "CancelButton");
        }, out var result);

        Assert.Equal(new DeleteAnswer(false, false), dialog.Answer);
        Assert.NotEqual(true, result);
    }

    [Fact]
    public void Esc_AnswersNo()
    {
        var dialog = ShowModally(new DeleteQuestion(false, 2, null), d =>
        {
            Named<CheckBox>(d, "NeverAskCheck").IsChecked = true;
            AccessKeyManager.ProcessKey(PresentationSource.FromVisual(d), "\x001B", false); // Esc: the Cancel button's (IsCancel)
        }, out _);

        Assert.Equal(new DeleteAnswer(false, false), dialog.Answer);
    }

    [Fact]
    public void TheCloseBox_AnswersNo()
    {
        var dialog = ShowModally(new DeleteQuestion(false, 2, null), d =>
        {
            Named<CheckBox>(d, "NeverAskCheck").IsChecked = true;
            d.Close();
        }, out _);

        Assert.Equal(new DeleteAnswer(false, false), dialog.Answer);
    }

    // What a press in the window's own question saw.
    private sealed class Asked
    {
        public bool Found, OverItsOwner, OffScreen, Active, LeftOpen;
        public Exception? PressFailed;
    }

    // Placed over an off-screen owner, Windows put the question on the nearest monitor, activated: the test places it.
    private static void OffScreen(Window window) => OnScreen.OffScreen(window);

    private static Window OwnerOffScreen()
    {
        var owner = OnScreen.OffScreen(new Window { Width = 300, Height = 200 });
        owner.Show();
        return owner;
    }

    // Runs act on the first Delete question this thread shows, once it's shown, looking until stopped. A press that throws
    // is kept (the test fails on it) and the question closed; one still open `patience` (10 s) after it was shown is closed,
    // and the test fails; so is one still open when the test stops it. Only this thread's questions.
    private sealed class Presser(DispatcherTimer timer, Asked asked)
    {
        public void Stop()
        {
            timer.Stop();
            var open = OpenQuestions();
            if (open.Count > 0)
                asked.LeftOpen = true;
            foreach (var question in open)
                question.Close();
        }
    }

    private static List<DeleteDialog> OpenQuestions() =>
        [.. PresentationSource.CurrentSources.OfType<PresentationSource>().Where(p => p.CheckAccess())
            .Select(p => p.RootVisual).OfType<DeleteDialog>().Where(d => d.IsVisible)];

    private static Presser PressWhenShown(Window owner, Action<DeleteDialog> act, Asked asked, TimeSpan? patience = null)
    {
        var leftOpenAfter = patience ?? TimeSpan.FromSeconds(10);
        DateTime? shownAt = null;
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) =>
        {
            var shown = OpenQuestions();
            if (!asked.Found && shown.Count > 0)
            {
                var dialog = shown[0];
                asked.Found = true;
                shownAt = DateTime.UtcNow;
                asked.OverItsOwner = ReferenceEquals(dialog.Owner, owner);
                asked.OffScreen = dialog.Left <= -10000 && dialog.Top <= -10000;
                asked.Active = dialog.IsActive; // it mustn't take the keyboard from whatever the user is typing in
                try
                {
                    act(dialog);
                }
                catch (Exception ex)
                {
                    asked.PressFailed = ex;
                    dialog.Close();
                }
            }
            else if (shownAt is { } at && DateTime.UtcNow - at > leftOpenAfter && shown.Count > 0)
            {
                asked.LeftOpen = true;
                foreach (var open in shown)
                    open.Close();
            }
        }, owner.Dispatcher);
        return new Presser(timer, asked);
    }

    private static void AssertAsked(Asked asked)
    {
        Assert.True(asked.PressFailed is null, $"the press failed: {asked.PressFailed?.Message}");
        Assert.False(asked.LeftOpen, "the question was left open (10 s on, or when the test ended)");
        Assert.True(asked.Found, "no question was shown");
        Assert.True(asked.OverItsOwner, "the question isn't over its owner");
        Assert.True(asked.OffScreen, "the question was put on screen");
        Assert.False(asked.Active, "the question took the keyboard");
    }

    private static void TickAndPress(DeleteDialog dialog, string button)
    {
        Named<CheckBox>(dialog, "NeverAskCheck").IsChecked = true;
        Press.Button(Named<Button>(dialog, button));
    }

    [Theory]
    [InlineData(false, "DeleteButton", true, true)]
    [InlineData(false, "CancelButton", false, false)]
    [InlineData(true, "DeleteButton", true, false)]
    [InlineData(true, "CancelButton", false, false)]
    public void TheWindowsOwnQuestion_ShowsTheDialog_AndAnswersWhatWasPressed(bool permanent, string button, bool go, bool neverAsk)
    {
        // Review round 44, D F-1 (X2, X3; round 43's R N-1, one link on): the tests above build the dialog themselves, so the
        // view model's own question, the only path from the dialog to a delete, ran under no test: answering go whatever was
        // pressed (lens D's OWN-2), or without asking (OWN-1), passed the whole suite. Asked over an owner of the test's own,
        // the question placed off screen as the tests' windows are; the box ticked and a button pressed once it's shown.
        DeleteAnswer? answer = null;
        var asked = new Asked();
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var owner = OwnerOffScreen();
            var press = PressWhenShown(owner, d => TickAndPress(d, button), asked);
            try
            {
                answer = MainViewModel.AskDeleteWithDialog(new DeleteQuestion(permanent, 2, null), owner, OffScreen);
            }
            finally
            {
                press.Stop();
                owner.Close();
            }
        });

        AssertAsked(asked);
        Assert.Equal(new DeleteAnswer(go, neverAsk), answer);
    }

    [Fact]
    public void ThePressHarness_FailsAPressThatThrew_AndAQuestionLeftOpen_ClosingEach()
    {
        // Review round 46, D F-2: a press that threw inside the question's own loop left the question open, and the test
        // passed. Kept, and the question closed; and a question still open when the harness stops is closed, and kept.
        var threw = new Asked();
        var idle = new Asked();
        bool? stillShown = null;
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var owner = OwnerOffScreen();
            try
            {
                var press = PressWhenShown(owner, _ => throw new InvalidOperationException("not pressable"), threw);
                try
                {
                    MainViewModel.AskDeleteWithDialog(new DeleteQuestion(false, 2, null), owner, OffScreen); // returns: closed
                }
                finally
                {
                    press.Stop();
                }

                var question = new DeleteDialog(new DeleteQuestion(false, 2, null)) { Owner = owner };
                OffScreen(question);
                var pressesNothing = PressWhenShown(owner, _ => { }, idle);
                question.Show();
                Assert.True(Sta.PumpUntil(() => idle.Found, TimeSpan.FromSeconds(10)));
                pressesNothing.Stop();
                stillShown = question.IsVisible;
            }
            finally
            {
                owner.Close();
            }
        });

        Assert.Equal("not pressable", threw.PressFailed?.Message);
        Assert.False(threw.LeftOpen);
        Assert.True(idle.LeftOpen);
        Assert.False(stillShown);
    }

    [Fact]
    public void ThePressHarness_KeepsLookingUntilStopped_ForAQuestionShownLongAfterItsPatience()
    {
        // 0.9.3's carried item: a look that stopped `patience` on with nothing shown yet would leave a later question open.
        var asked = new Asked();
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var owner = OwnerOffScreen();
            try
            {
                var press = PressWhenShown(owner, d => d.Close(), asked, patience: TimeSpan.FromMilliseconds(100));
                try
                {
                    Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(600)); // six times its patience, nothing shown
                    var question = new DeleteDialog(new DeleteQuestion(false, 2, null)) { Owner = owner };
                    OffScreen(question);
                    question.Show();
                    Assert.True(Sta.PumpUntil(() => asked.Found && !question.IsVisible, TimeSpan.FromSeconds(10)),
                        "the harness stopped looking before the question was shown");
                }
                finally
                {
                    press.Stop();
                }
            }
            finally
            {
                owner.Close();
            }
        });

        Assert.True(asked.Found);
        Assert.False(asked.LeftOpen);
        Assert.Null(asked.PressFailed);
    }

    // Deletes for real (the test's own temp file only, refusing any other path), counting its calls.
    private sealed class CountingShell(string mine) : IShellDelete
    {
        public int Calls;

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            Calls++;
            foreach (var path in paths)
            {
                if (!Path.GetFullPath(path).StartsWith(mine + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("refused: not this test's file: " + path);
                File.Delete(path);
            }
            return new ShellDeleteRun([.. paths.Select(p => new ShellItemResult(p, 0x00270008, false))], Aborted: false);
        }
    }

    [Theory]
    [InlineData("CancelButton", false)]
    [InlineData("DeleteButton", true)]
    public void Delete_AsksTheWindowsOwnQuestion_AndDoesWhatWasPressed(string button, bool deleted)
    {
        // Review round 45, R N-3 (X2: "First, unless turned off, it asks"; round 44's D F-1, one link on): every delete test
        // set its own question, so the link from Delete to the window's own ran under none: answering go without asking (lens
        // R's OWN-2) passed the whole suite; asking with no owner (OWN-3) passed every delete class. Unset here: Delete asks
        // the real question, over the test's owner, off screen. Cancel deletes nothing and keeps no tick; Delete deletes, and
        // keeps it.
        var asked = new Asked();
        var calls = -1;
        var askAfter = true;
        var gone = false;
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("a.jpg"), 32, 24);
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Path, "Photos"));
            var owner = OwnerOffScreen();
            var shell = new CountingShell(Path.GetFullPath(photos.Path));
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                Prefs = AppPrefsStore.InMemory(),
                Deleter = shell,
                ShowDeleteSummary = _ => { },
                QuestionOwner = () => owner,
                PlaceQuestion = OffScreen,
            };
            try
            {
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true,
                    TimeSpan.FromSeconds(20)));
                var tile = vm.ItemsView!.Cast<object>().OfType<TileVm>().Single();
                var press = PressWhenShown(owner, d => TickAndPress(d, button), asked);
                try
                {
                    vm.DeleteCommand.Execute(tile);
                    Assert.True(Sta.PumpUntil(() => !vm.IsDeleting, TimeSpan.FromSeconds(20)), "still deleting");
                    Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));
                }
                finally
                {
                    press.Stop();
                }
                calls = shell.Calls;
                askAfter = vm.AskBeforeDeleting;
                gone = !File.Exists(photos.Combine("a.jpg"));
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
                owner.Close();
            }
        });

        AssertAsked(asked);
        Assert.Equal(deleted ? 1 : 0, calls);
        Assert.Equal(deleted, gone);
        Assert.Equal(!deleted, askAfter); // the tick kept with Delete only
    }

    [Fact]
    public void InTheApp_DeletesQuestionIsTheWindowsOwn_PutOverItsOwner()
    {
        // Review round 46, R F-2 (X2; "unset in the app: over its owner, as before"): every test that reaches the question
        // sets its own placement or question, so the app's own were read by none: a test's placement left as the default
        // (the question at −20000, the main window disabled behind it, no key reaching it) or the dialog no longer centred
        // over its owner passed every test. Built, never shown.
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            var library = new LibraryService(data.Path);
            var vm = new MainViewModel(library, new ThumbnailService(library));
            try
            {
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView, TimeSpan.FromSeconds(20)));
                Assert.Null(vm.ConfirmDelete);
                Assert.Null(vm.PlaceQuestion);
                Assert.Equal(WindowStartupLocation.CenterOwner, new DeleteDialog(new DeleteQuestion(false, 2, null)).WindowStartupLocation);
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }
}
