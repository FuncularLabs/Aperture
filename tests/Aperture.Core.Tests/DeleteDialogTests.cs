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

    [Fact]
    public void ARecycle_HasTheCheckbox_DeleteIsTheDefault()
    {
        Sta.Run(() =>
        {
            var dialog = new DeleteDialog(new DeleteQuestion(Permanent: false, Count: 3, OnlyName: null));

            Assert.Equal("Move 3 files to the Recycle Bin?", Named<TextBlock>(dialog, "QuestionText").Text);
            Assert.Equal(Visibility.Visible, Named<CheckBox>(dialog, "NeverAskCheck").Visibility);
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
            var dialog = new DeleteDialog(new DeleteQuestion(Permanent: true, Count: 1, OnlyName: "beach.jpg"));

            Assert.Equal("Permanently delete “beach.jpg”? This can't be undone.", Named<TextBlock>(dialog, "QuestionText").Text);
            Assert.Equal(Visibility.Collapsed, Named<CheckBox>(dialog, "NeverAskCheck").Visibility);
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
