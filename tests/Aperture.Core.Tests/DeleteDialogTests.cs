using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Aperture.App;
using Aperture.App.ViewModels;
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
            var dialog = new DeleteDialog(question)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false,
            };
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

    [Theory]
    [InlineData(false, "DeleteButton", true, true)]
    [InlineData(false, "CancelButton", false, false)]
    [InlineData(true, "DeleteButton", true, false)]
    [InlineData(true, "CancelButton", false, false)]
    public void TheWindowsOwnQuestion_ShowsTheDialog_AndAnswersWhatWasPressed(bool permanent, string button, bool go, bool neverAsk)
    {
        // Review round 44, D F-1 (X2, X3; round 43's R N-1, one link on): every delete test replaces ConfirmDelete and the
        // tests above build the dialog themselves, so the view model's own question, the only path from the dialog to a
        // delete, ran under no test: answering go whatever was pressed (lens D's OWN-2), or without asking (OWN-1), passed
        // the whole suite. Asked over an owner of the test's own, off screen; the dialog found once drawn, the box ticked
        // and a button pressed.
        DeleteAnswer? answer = null;
        var found = false;
        var ownedByIt = false;
        var leftOpen = false;
        // Every delete question shown on this thread, owned or not (an unowned one is found too, and fails the owner check
        // rather than hanging the test).
        static List<DeleteDialog> Shown() =>
            [.. PresentationSource.CurrentSources.OfType<PresentationSource>().Select(p => p.RootVisual).OfType<DeleteDialog>()];
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var owner = new Window
            {
                Width = 300, Height = 200, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                ShowActivated = false, ShowInTaskbar = false,
            };
            owner.Show();
            var started = DateTime.UtcNow;
            var look = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (s, _) =>
            {
                var dialog = Shown().FirstOrDefault(d => d.IsVisible);
                if (dialog is not null && !found)
                {
                    found = true;
                    ownedByIt = ReferenceEquals(dialog.Owner, owner);
                    ((DispatcherTimer)s!).Stop();
                    Named<CheckBox>(dialog, "NeverAskCheck").IsChecked = true;
                    Press.Button(Named<Button>(dialog, button));
                }
                else if (DateTime.UtcNow - started > TimeSpan.FromSeconds(10))
                {
                    leftOpen = true;
                    ((DispatcherTimer)s!).Stop();
                    foreach (var open in Shown())
                        open.Close();
                }
            }, owner.Dispatcher);
            try
            {
                answer = MainViewModel.AskDeleteWithDialog(new DeleteQuestion(permanent, 2, null), owner);
            }
            finally
            {
                look.Stop();
                owner.Close();
            }
        });

        Assert.False(leftOpen, "the question was still open 10 s on");
        Assert.True(found, "no dialog was shown");
        Assert.True(ownedByIt, "the dialog isn't over its owner");
        Assert.Equal(new DeleteAnswer(go, neverAsk), answer);
    }
}
