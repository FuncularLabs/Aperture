using System.Windows;
using System.Windows.Controls;
using Aperture.App;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// Delete's question (0.9.3 item 3, X2–X3): to the Recycle Bin, with a "Never ask again" box and Delete the default; for
/// good, no box, and Cancel the default (Enter doesn't delete for good). Built, not shown.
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
}
