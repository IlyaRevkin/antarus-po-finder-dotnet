using System.Windows;

namespace AntarusPoFinder.App.Views;

/// <summary>Read-only scrollable full-text view — used where a card/list truncates long text
/// (e.g. FirmwareCard's description) and the operator needs to see the rest.</summary>
public partial class TextViewDialog : Window
{
    public TextViewDialog(string title, string text, bool asReleaseNotes = false)
    {
        InitializeComponent();
        Title = title;

        if (asReleaseNotes)
        {
            BodyText.Visibility = Visibility.Collapsed;
            BodyDocument.Visibility = Visibility.Visible;
            BodyDocument.Document = ReleaseNotesView.Build(text);
            Width = 720;
            Height = 600;
            return;
        }

        BodyText.Text = text;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    public static void Show(Window? owner, string title, string text)
    {
        var dlg = new TextViewDialog(title, text) { Owner = owner };
        dlg.ShowDialog();
    }

    /// <summary>То же окно, но для заметок к релизу: снимки экрана в них показываются картинками,
    /// а не строкой «![…](…)», и окно сразу шире — см. ReleaseNotesView.</summary>
    public static void ShowReleaseNotes(Window? owner, string title, string notes)
    {
        var dlg = new TextViewDialog(title, notes, asReleaseNotes: true) { Owner = owner };
        dlg.ShowDialog();
    }
}
