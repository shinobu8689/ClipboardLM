using System.Windows;
using System.Windows.Input;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace ClipboardLM.Dialogs;

// Small modal prompt used by MainWindow's "+" ribbon button to collect a new
// tag name. Rejects blank input and names that collide (case-insensitively)
// with a tag that already exists, rather than silently merging into it.
public partial class TagInputDialog : Window
{
    private readonly IReadOnlySet<string> _existingTags;

    public string TagName { get; private set; } = "";

    public TagInputDialog(IEnumerable<string> existingTags)
    {
        InitializeComponent();
        _existingTags = existingTags.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Loaded += (_, _) => NameBox.Focus();
    }

    private void CreateButton_Click(object sender, RoutedEventArgs e) => TryAccept();

    private void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TryAccept();
        }
    }

    private void TryAccept()
    {
        string name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowError("Enter a tag name.");
            return;
        }

        if (_existingTags.Contains(name))
        {
            ShowError("That tag already exists.");
            return;
        }

        TagName = name;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
