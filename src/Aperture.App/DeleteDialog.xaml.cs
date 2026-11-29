using System.Windows;
using System.Windows.Media;

namespace Aperture.App;

/// <summary>Delete's question (0.9.3 item 3): for how many files (one is named), and whether for good.</summary>
public sealed record DeleteQuestion(bool Permanent, int Count, string? OnlyName)
{
    /// <summary>"Move 3 files to the Recycle Bin?", "Permanently delete “beach.jpg”? This can't be undone."</summary>
    public string Text
    {
        get
        {
            var what = OnlyName is { } name ? $"“{name}”" : Count == 1 ? "1 file" : $"{Count:n0} files";
            return Permanent ? $"Permanently delete {what}? This can't be undone." : $"Move {what} to the Recycle Bin?";
        }
    }

    /// <summary>The line under the question: where they go, and what becomes of their tags and notes.</summary>
    public string Detail
    {
        get
        {
            var one = Count == 1;
            return Permanent
                ? $"{(one ? "It" : "They")} won't go to the Recycle Bin, and {(one ? "its" : "their")} tags and notes go with {(one ? "it" : "them")}."
                : $"You can restore {(one ? "it" : "them")} from the Recycle Bin " +
                  $"({(one ? "Windows asks first if it can't put it there" : "Windows asks first about any it can't put there")}). " +
                  $"{(one ? "Its" : "Their")} tags and notes stay in Aperture, and come back with {(one ? "it" : "them")}.";
        }
    }
}

/// <summary>The answer: go ahead or not, and (for the Recycle Bin only) never ask again.</summary>
public readonly record struct DeleteAnswer(bool Go, bool NeverAsk);

/// <summary>
/// Asks before a delete (0.9.3 item 3). To the Recycle Bin: a "Never ask again" box (unticked), Delete the default. For
/// good: no box, Cancel the default. Esc, Cancel and the close box answer no, and never keep the tick.
/// </summary>
public partial class DeleteDialog : Window
{
    private readonly DeleteQuestion _question;

    public DeleteDialog(DeleteQuestion question)
    {
        _question = question;
        InitializeComponent();
        Title = question.Permanent ? "Delete permanently" : "Delete";
        QuestionText.Text = question.Text;
        DetailText.Text = question.Detail;
        var boxShown = question.Permanent ? Visibility.Collapsed : Visibility.Visible;
        NeverAskCheck.Visibility = boxShown;
        NeverAskNote.Visibility = boxShown;
        DeleteButton.IsDefault = !question.Permanent;
        CancelButton.IsDefault = question.Permanent;
        if (question.Permanent)
        {
            DeleteButton.Content = "Delete permanently";
            DeleteButton.Foreground = (Brush)FindResource("Danger");
        }
    }

    /// <summary>What the user chose; no (and no tick) until they choose Delete.</summary>
    public DeleteAnswer Answer { get; private set; }

    private void OnDelete(object sender, RoutedEventArgs e) => Choose(go: true);

    private void OnCancel(object sender, RoutedEventArgs e) => Choose(go: false);

    /// <summary>Answers (the buttons; tests): Delete carries the tick for a recycle; Cancel never does.</summary>
    internal void Choose(bool go)
    {
        Answer = new DeleteAnswer(go, go && !_question.Permanent && NeverAskCheck.IsChecked == true);
        if (IsLoaded)
            DialogResult = go;
    }
}
