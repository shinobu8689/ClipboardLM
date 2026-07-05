namespace ClipboardLM.Data;

// EF Core mapped row for a persisted ClipEntry. Kept separate from
// Models.ClipEntry (the view model WPF binds to) since that type uses
// `required`/`init` members and a live BitmapSource that EF can't map -
// images round-trip through ImageBytes (PNG-encoded) instead.
public class ClipEntryRecord
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Snippet { get; set; } = "";
    public string Source { get; set; } = "";
    public string RawText { get; set; } = "";
    public DateTime Timestamp { get; set; }
    public bool IsImage { get; set; }
    public byte[]? ImageBytes { get; set; }
    public string Category { get; set; } = "Uncategorized";
    public string Summary { get; set; } = "";
}
