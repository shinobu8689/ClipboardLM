using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ClipboardLM.Models;

// One row in the sidebar / one entry's detail view. Category and Summary
// start as placeholders and are filled in asynchronously once Ollama
// responds (see MainWindow.SummarizeEntryAsync) - they need to raise
// PropertyChanged so the bound sidebar card and detail pane pick up the
// update after the fact.
public class ClipEntry : INotifyPropertyChanged
{
    // Row id in the SQLite store (see Data/ClipboardDbContext) once this
    // entry has been persisted; 0 until then.
    public int Id { get; set; }

    // Starts as a truncated raw-text placeholder (see MainWindow.AddTextEntry)
    // and gets replaced with a short, glanceable Ollama-generated title once
    // summarization finishes.
    private string _title = "";
    public required string Title
    {
        get => _title;
        set => SetField(ref _title, value);
    }

    public required string Snippet { get; init; }
    public required string Source { get; init; }
    // Mutable (not init-only) since the "original capture" box is now
    // editable - see MainWindow.SaveRawButton_Click / CommitRawTextEdit.
    private string _rawText = "";
    public required string RawText
    {
        get => _rawText;
        set => SetField(ref _rawText, value);
    }
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public bool IsImage { get; init; }

    // Only set for image entries where we actually managed to load the
    // pixels (a dropped file, or a bitmap dragged straight from another
    // app). Null means "no preview available" - falls back to the Thumb icon.
    public BitmapSource? Image { get; init; }

    private string _category = "Uncategorized";
    public string Category
    {
        get => _category;
        set => SetField(ref _category, value);
    }

    private string _summary = "";
    public string Summary
    {
        get => _summary;
        set => SetField(ref _summary, value);
    }

    public string TimeLabel => Timestamp.ToString("HH:mm");
    public string Thumb => IsImage ? "\U0001F5BC" : "Aa";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
