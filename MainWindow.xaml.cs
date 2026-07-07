using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipboardLM.Models;
using ClipboardLM.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using ComboBox = System.Windows.Controls.ComboBox;
using MessageBox = System.Windows.MessageBox;
using NotifyIcon = System.Windows.Forms.NotifyIcon;
using ToolTipIcon = System.Windows.Forms.ToolTipIcon;

namespace ClipboardLM;

public partial class MainWindow : Window
{
    // Fixed tag applied to every image entry - images never go through
    // Ollama's tag-generation prompt (see SummarizeEntryAsync).
    private const string ImageTag = "Image";

    // ObservableCollection is like a normal List<T>, except the ListBox it's
    // bound to (see EntryList.ItemsSource below) automatically notices
    // Add/Insert/Remove calls and updates the UI - no manual refresh needed.
    private readonly ObservableCollection<ClipEntry> _entries = new();

    // Wraps _entries so the sidebar can be filtered by tag without touching
    // the underlying collection. Filter changes (Refresh()) are triggered
    // manually since ICollectionView doesn't watch item PropertyChanged.
    private ICollectionView _entriesView = null!;

    // Which tag tab is active; null means "All".
    private string? _selectedTag;

    // Tags created via the ribbon's "+" button that don't have any entries
    // yet - BuildTagOptions merges these in alongside tags derived from
    // _entries so an empty tag still gets a tab to drag cards onto.
    private readonly HashSet<string> _extraTags = new(StringComparer.OrdinalIgnoreCase);

    // Current search box text, applied on top of the tag filter below.
    private string _searchText = "";

    // Where the mouse went down on a card, so Card_PreviewMouseMove can tell
    // an actual drag-to-retag gesture apart from a plain click-to-select.
    private Point _cardDragStart;

    // Cached per-tag rollup summaries, keyed by tag. The stored count is how
    // many entries had that tag when the summary was generated - if the
    // count is unchanged next time the tab is clicked, the cache is reused
    // instead of calling Ollama again.
    private readonly Dictionary<string, (int Count, string Summary)> _tagRollupCache = new();

    private readonly OllamaService _ollama = new();

    // Persists entries to a local SQLite database (see Data/ClipboardDbContext)
    // so clipboard history survives closing and reopening the app.
    private readonly ClipboardStore _store = new();

    // Cycled through while at least one Ollama call is in flight, to animate
    // the "summarising" indicator in the toolbar.
    private static readonly string[] SpinnerFrames = { "◐", "◓", "◑", "◒" };
    private DispatcherTimer? _spinnerTimer;
    private int _spinnerFrame;
    private int _pendingOllamaCalls;

    // Tray icon used purely to surface a "new entry captured" balloon tip -
    // NotifyIcon.ShowBalloonTip is a no-op unless Visible is true, so it stays
    // visible for the app's whole lifetime rather than flashing in and out.
    private readonly NotifyIcon _notifyIcon = new()
    {
        Icon = System.Drawing.SystemIcons.Application,
        Text = "ClipboardLM",
        Visible = true,
    };

    public MainWindow()
    {
        InitializeComponent();

        _entriesView = CollectionViewSource.GetDefaultView(_entries);
        _entriesView.Filter = FilterEntry;
        EntryList.ItemsSource = _entriesView;

        RebuildTagRibbon();
        _ = PopulateModelCombosAsync();
        _ = LoadEntriesAsync();

        Closed += (_, _) => _notifyIcon.Dispose();
    }

    // Restores previously captured entries from SQLite on startup. Loaded
    // entries already have a title/tag/summary from their original capture,
    // so they're added straight in (unlike InsertEntry) without re-running
    // Ollama summarization or popping the "new entry" balloon tip.
    private async Task LoadEntriesAsync()
    {
        List<ClipEntry> loaded;
        try
        {
            loaded = await _store.LoadAllAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Couldn't load saved clipboard history: {ex.Message}",
                "ClipboardLM",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // LoadAllAsync returns oldest-first; inserting each at index 0 puts
        // the newest entry on top, matching InsertEntry's ordering.
        foreach (ClipEntry entry in loaded)
        {
            entry.PropertyChanged += Entry_PropertyChanged;
            _entries.Insert(0, entry);
        }

        RebuildTagRibbon();
    }

    // Populates both dropdowns from `ollama list` (GET /api/tags) instead of
    // a fixed set, so newly pulled models show up without a code change.
    // Falls back to leaving the combos empty if Ollama isn't reachable yet -
    // GetSelectedModel's fallback string covers that case at call time.
    private async Task PopulateModelCombosAsync()
    {
        List<string> models;
        try
        {
            models = await _ollama.ListModelsAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return;
        }

        if (models.Count == 0)
        {
            return;
        }

        TextModelCombo.ItemsSource = models;
        TextModelCombo.SelectedItem = models.Contains("gemma4:e4b") ? "gemma4:e4b" : models[0];

        ImageModelCombo.ItemsSource = models;
        ImageModelCombo.SelectedItem = models.Contains("gemma4:12b") ? "gemma4:12b" : models[0];
    }

    private bool FilterEntry(object obj)
    {
        if (obj is not ClipEntry entry)
        {
            return false;
        }

        bool matchesTag = _selectedTag == null || entry.Category == _selectedTag;
        return matchesTag && MatchesSearch(entry);
    }

    private bool MatchesSearch(ClipEntry entry)
    {
        if (_searchText.Length == 0)
        {
            return true;
        }

        return Contains(entry.Title) || Contains(entry.Snippet) || Contains(entry.Summary) || Contains(entry.RawText);

        bool Contains(string text) => text.Contains(_searchText, StringComparison.OrdinalIgnoreCase);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchText = SearchBox.Text.Trim();
        _entriesView.Refresh();
    }

    // Called by App.xaml.cs whenever HotkeyWindow captures text. Category and
    // Summary are placeholders - the plan's LLM call would eventually fill
    // those in instead of "Uncategorized" / the raw text.
    public void AddCapturedEntry(string capturedText)
    {
        AddTextEntry(capturedText, "clipboard · hotkey capture");
    }

    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        bool accepted = e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetDataPresent(DataFormats.Bitmap)
            || e.Data.GetDataPresent(DataFormats.UnicodeText)
            || e.Data.GetDataPresent(DataFormats.Text);

        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        SetDropZoneHighlighted(accepted);
        e.Handled = true;
    }

    private void DropZone_DragLeave(object sender, DragEventArgs e)
    {
        SetDropZoneHighlighted(false);
    }

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        SetDropZoneHighlighted(false);

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var paths = (string[])e.Data.GetData(DataFormats.FileDrop)!;
            foreach (string path in paths)
            {
                if (Array.IndexOf(ImageExtensions, Path.GetExtension(path).ToLowerInvariant()) >= 0)
                {
                    AddImageEntry(Path.GetFileName(path), $"drag-and-drop · {Path.GetFileName(path)}", TryLoadImageFile(path));
                }
                else
                {
                    AddTextEntry(File.ReadAllText(path), $"drag-and-drop · {Path.GetFileName(path)}");
                }
            }
        }
        else if (e.Data.GetDataPresent(DataFormats.Bitmap) && e.Data.GetData(DataFormats.Bitmap) is BitmapSource droppedBitmap)
        {
            // An image dragged directly from another app (e.g. a browser),
            // not a file on disk.
            AddImageEntry("Dropped image", "drag-and-drop · image", droppedBitmap);
        }
        else if (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
        {
            string text = e.Data.GetDataPresent(DataFormats.UnicodeText)
                ? (string)e.Data.GetData(DataFormats.UnicodeText)!
                : (string)e.Data.GetData(DataFormats.Text)!;
            AddTextEntry(text, "drag-and-drop · text");
        }

        e.Handled = true;
    }

    // BitmapCacheOption.OnLoad reads the whole file into memory immediately
    // and releases the file handle, instead of lazily streaming it - without
    // this the file would stay locked and CreateHandle-style delayed loads
    // could fail once the temp file is gone. Freeze() makes the bitmap
    // immutable, which WPF requires for using it safely outside the thread
    // that created it.
    private static BitmapSource? TryLoadImageFile(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException)
        {
            return null;
        }
    }

    private void SetDropZoneHighlighted(bool highlighted)
    {
        DropZoneBorder.BorderBrush = (Brush)FindResource(highlighted ? "AccentBrush" : "LineBrush");
        DropZoneBorder.Background = highlighted ? (Brush)FindResource("SelectedBgBrush") : Brushes.Transparent;
    }

    private void AddTextEntry(string text, string source)
    {
        string trimmed = text.Trim();
        string title = trimmed.Length > 60 ? trimmed[..60] + "…" : trimmed;
        if (title.Length == 0)
        {
            title = "(empty capture)";
        }

        InsertEntry(new ClipEntry
        {
            Title = title,
            Snippet = trimmed.Length > 0 ? trimmed : "(nothing was selected)",
            Category = "Uncategorized",
            Source = source,
            RawText = trimmed,
            Timestamp = DateTime.Now,
        });
    }

    private void AddImageEntry(string title, string source, BitmapSource? image)
    {
        InsertEntry(new ClipEntry
        {
            Title = title,
            Snippet = image != null ? "Image capture" : "(image capture — no preview available)",
            Category = ImageTag,
            Source = source,
            RawText = "(image capture — no text content)",
            Timestamp = DateTime.Now,
            IsImage = true,
            Image = image,
        });
    }

    private void InsertEntry(ClipEntry entry)
    {
        entry.PropertyChanged += Entry_PropertyChanged;
        _entries.Insert(0, entry);
        EntryList.SelectedIndex = 0;
        RebuildTagRibbon();

        _notifyIcon.ShowBalloonTip(3000, "New entry captured", entry.Title, ToolTipIcon.Info);

        _ = PersistAndSummarizeAsync(entry);
    }

    // Saves the new entry to SQLite first so entry.Id is populated before
    // SummarizeEntryAsync starts mutating Title/Category/Summary -
    // Entry_PropertyChanged's UpdateAsync calls are no-ops until Id is set.
    private async Task PersistAndSummarizeAsync(ClipEntry entry)
    {
        try
        {
            await _store.AddAsync(entry);
        }
        catch (Exception ex)
        {
            entry.Summary = $"(couldn't save to local database: {ex.Message})";
        }

        await SummarizeEntryAsync(entry);
    }

    // A tag changing (Ollama assigning one, initial "Image" default) can
    // change which tab an entry belongs to, and a title/summary changing can
    // change whether it matches the current search - either way the filtered
    // view needs to be re-run.
    private void Entry_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ClipEntry.Category):
                _entriesView.Refresh();
                RebuildTagRibbon();
                break;
            case nameof(ClipEntry.Title):
            case nameof(ClipEntry.Summary):
                _entriesView.Refresh();
                break;
            default:
                return;
        }

        if (sender is ClipEntry entry)
        {
            _ = _store.UpdateAsync(entry);
        }
    }

    private void DeleteEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ClipEntry entry })
        {
            return;
        }

        MessageBoxResult result = MessageBox.Show(
            $"Delete \"{entry.Title}\"? This can't be undone.",
            "Delete entry",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        entry.PropertyChanged -= Entry_PropertyChanged;
        _entries.Remove(entry);
        RebuildTagRibbon();
        _ = _store.DeleteAsync(entry);
    }

    private void Card_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _cardDragStart = e.GetPosition(null);
    }

    // Starts a drag once the mouse has actually moved past the system's drag
    // threshold with the button still down - MakeTabButton's Drop handler is
    // what actually applies the retag once it lands on a tab.
    private void Card_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || sender is not FrameworkElement { DataContext: ClipEntry entry } element)
        {
            return;
        }

        Point current = e.GetPosition(null);
        if (Math.Abs(current.X - _cardDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _cardDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        DragDrop.DoDragDrop(element, entry, DragDropEffects.Move);
    }

    // Sends the entry to Ollama with the model selected for its media type,
    // then writes the tag/summary back onto the entry once it responds. The
    // sidebar card picks up the new Category via ClipEntry's PropertyChanged;
    // the detail pane only needs a manual refresh if this entry is still the
    // one currently selected. Image entries always keep the fixed "Image"
    // tag - only their description comes from Ollama.
    private async Task SummarizeEntryAsync(ClipEntry entry)
    {
        string model = entry.IsImage
            ? GetSelectedModel(ImageModelCombo, "gemma4:12b")
            : GetSelectedModel(TextModelCombo, "gemma4:e4b");

        BeginOllamaCall();
        try
        {
            if (entry.IsImage)
            {
                entry.Summary = await _ollama.DescribeImageAsync(entry.Image, model);
            }
            else
            {
                List<string> existingTags = _entries
                    .Where(e => !ReferenceEquals(e, entry))
                    .Select(e => e.Category)
                    .Where(tag => !string.IsNullOrWhiteSpace(tag) && tag != "Uncategorized" && tag != ImageTag)
                    .Distinct()
                    .ToList();

                (string title, string tag, string summary) = await _ollama.SummarizeTextAsync(entry.RawText, model, existingTags);
                if (!string.IsNullOrWhiteSpace(title))
                {
                    entry.Title = title;
                }

                entry.Category = tag;
                entry.Summary = summary;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            entry.Summary = $"(couldn't reach Ollama: {ex.Message})";
        }
        finally
        {
            EndOllamaCall();
        }

        if (ReferenceEquals(EntryList.SelectedItem, entry))
        {
            RefreshDetailPane(entry);
        }
    }

    private static string GetSelectedModel(ComboBox combo, string fallback)
    {
        return combo.SelectedItem as string ?? fallback;
    }

    private void BeginOllamaCall()
    {
        _pendingOllamaCalls++;
        if (_pendingOllamaCalls > 1)
        {
            return;
        }

        _spinnerFrame = 0;
        SummarizingIndicator.Text = $"{SpinnerFrames[0]} Summarising...";
        SummarizingIndicator.Visibility = Visibility.Visible;

        _spinnerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _spinnerTimer.Tick += (_, _) =>
        {
            _spinnerFrame = (_spinnerFrame + 1) % SpinnerFrames.Length;
            SummarizingIndicator.Text = $"{SpinnerFrames[_spinnerFrame]} Summarising...";
        };
        _spinnerTimer.Start();
    }

    private void EndOllamaCall()
    {
        _pendingOllamaCalls = Math.Max(0, _pendingOllamaCalls - 1);
        if (_pendingOllamaCalls > 0)
        {
            return;
        }

        _spinnerTimer?.Stop();
        _spinnerTimer = null;
        SummarizingIndicator.Visibility = Visibility.Collapsed;
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Commit any unsaved edit on the entry we're navigating away from
        // before its text is replaced on screen by the new selection.
        if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is ClipEntry previous && !previous.IsImage)
        {
            CommitRawTextEdit(previous);
        }

        if (EntryList.SelectedItem is ClipEntry entry)
        {
            TagRollupContent.Visibility = Visibility.Collapsed;
            RefreshDetailPane(entry);
        }
        else if (_selectedTag == null || _selectedTag == ImageTag)
        {
            // Otherwise a real tag tab is active and SelectTag is already
            // showing (or about to show) its rollup - leave it alone.
            ClearDetailPane();
        }
    }

    private void SaveRawButton_Click(object sender, RoutedEventArgs e)
    {
        if (EntryList.SelectedItem is ClipEntry entry)
        {
            CommitRawTextEdit(entry);
        }
    }

    // Persists an edited "original capture" and re-runs the LLM against the
    // new text - a no-op if the box wasn't actually changed, so switching
    // between entries doesn't spam Ollama.
    private void CommitRawTextEdit(ClipEntry entry)
    {
        string edited = DetailRaw.Text;
        if (edited == entry.RawText)
        {
            return;
        }

        entry.RawText = edited;
        _ = _store.UpdateAsync(entry);
        _ = SummarizeEntryAsync(entry);
    }

    private void RefreshDetailPane(ClipEntry entry)
    {
        DetailContent.Visibility = Visibility.Visible;

        DetailEyebrow.Text = entry.Category;
        DetailTitle.Text = entry.Title;
        DetailSource.Text = $"Source: {entry.Source} · {entry.Timestamp:t}";
        DetailSummary.Text = string.IsNullOrEmpty(entry.Summary) ? "(summarising…)" : entry.Summary;

        if (entry.Image != null)
        {
            DetailRawImage.Source = entry.Image;
            DetailRawImage.Visibility = Visibility.Visible;
            DetailRaw.Visibility = Visibility.Collapsed;
            SaveRawButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            DetailRaw.Text = entry.RawText;
            DetailRaw.Visibility = Visibility.Visible;
            DetailRawImage.Visibility = Visibility.Collapsed;
            SaveRawButton.Visibility = Visibility.Visible;
        }

        DetailChips.Children.Clear();
        DetailChips.Children.Add(MakeChip(entry.Category));
    }

    private void ClearDetailPane()
    {
        DetailContent.Visibility = Visibility.Collapsed;

        DetailEyebrow.Text = "";
        DetailTitle.Text = "";
        DetailSource.Text = "";
        DetailSummary.Text = "";
        DetailRaw.Text = "";
        DetailRaw.Visibility = Visibility.Visible;
        DetailRawImage.Source = null;
        DetailRawImage.Visibility = Visibility.Collapsed;
        SaveRawButton.Visibility = Visibility.Collapsed;
        DetailChips.Children.Clear();
    }

    private Border MakeChip(string text)
    {
        return new Border
        {
            Background = (Brush)FindResource("BgBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(9, 3, 9, 3),
            Child = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
            },
        };
    }

    // Groups the real entries by their current Category to drive both the
    // ribbon tabs and the "all tags" popup - "All" is always first with the
    // total count, followed by each distinct tag sorted by size.
    private List<TagOption> BuildTagOptions()
    {
        var options = new List<TagOption> { new("All", _entries.Count, Tag: null) };

        Dictionary<string, int> counts = _entries
            .GroupBy(e => e.Category)
            .ToDictionary(g => g.Key, g => g.Count());

        foreach (string tag in _extraTags)
        {
            counts.TryAdd(tag, 0);
        }

        var ordered = counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase);

        options.AddRange(ordered.Select(kv => new TagOption(kv.Key, kv.Value, kv.Key)));
        return options;
    }

    private void RebuildTagRibbon()
    {
        TagRibbon.Children.Clear();
        foreach (TagOption option in BuildTagOptions())
        {
            TagRibbon.Children.Add(MakeTabButton(option, isSelected: option.Tag == _selectedTag));
        }

        TagRibbon.Children.Add(MakeAddTagButton());
    }

    // "+" tab at the end of the ribbon - prompts for a new tag name via
    // TagInputDialog and adds it to _extraTags so it shows up as an empty tab
    // even before any entry is dragged onto it.
    private Border MakeAddTagButton()
    {
        var border = new Border
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 7, 10, 7),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = "New tag",
            Child = new TextBlock
            {
                Text = "+",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("InkSoftBrush"),
            },
        };

        border.MouseLeftButtonUp += (_, _) => AddTag_Click();
        return border;
    }

    private void AddTag_Click()
    {
        IEnumerable<string> existingTags = BuildTagOptions()
            .Where(o => o.Tag != null)
            .Select(o => o.Tag!);

        var dialog = new Dialogs.TagInputDialog(existingTags) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _extraTags.Add(dialog.TagName);
            SelectTag(dialog.TagName);
        }
    }

    private Border MakeTabButton(TagOption option, bool isSelected)
    {
        Brush normalBackground = isSelected ? (Brush)FindResource("PanelBrush") : Brushes.Transparent;

        var content = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        content.Children.Add(new TextBlock
        {
            Text = option.Display,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource(isSelected ? "InkBrush" : "InkSoftBrush"),
        });

        var border = new Border
        {
            Background = normalBackground,
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = isSelected ? new Thickness(1, 1, 1, 0) : new Thickness(0),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 2, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = content,
        };

        border.MouseLeftButtonUp += (_, _) => SelectTag(option.Tag);

        // "All" isn't a real tag, so it has no entries to bulk-close and no
        // card can be dropped onto it.
        if (option.Tag != null)
        {
            string tag = option.Tag;

            var closeButton = new System.Windows.Controls.Button
            {
                Content = "✕",
                FontSize = 8,
                Width = 14,
                Height = 14,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = (Brush)FindResource("InkSoftBrush"),
                ToolTip = $"Close all \"{tag}\" entries",
            };
            closeButton.Click += (_, e) => CloseTag_Click(tag, e);
            content.Children.Add(closeButton);

            border.AllowDrop = true;
            border.DragEnter += (_, e) =>
            {
                bool accepted = e.Data.GetDataPresent(typeof(ClipEntry));
                e.Effects = accepted ? DragDropEffects.Move : DragDropEffects.None;
                if (accepted)
                {
                    border.Background = (Brush)FindResource("SelectedBgBrush");
                }
            };
            border.DragLeave += (_, _) => border.Background = normalBackground;
            border.Drop += (_, e) =>
            {
                border.Background = normalBackground;
                if (e.Data.GetData(typeof(ClipEntry)) is ClipEntry droppedEntry)
                {
                    droppedEntry.Category = tag;
                }
            };
        }

        return border;
    }

    private void SelectTag(string? tag)
    {
        _selectedTag = tag;
        _entriesView.Refresh();
        RebuildTagRibbon();

        // Clicking a tab always drops back to the tab-level view rather than
        // whatever entry happened to still be selected.
        EntryList.SelectedItem = null;

        if (tag != null && tag != ImageTag)
        {
            _ = ShowTagRollupAsync(tag);
        }
        else
        {
            TagRollupContent.Visibility = Visibility.Collapsed;
        }
    }

    // Shows a cached or freshly generated full report covering every entry
    // under `tag`. Only regenerates via Ollama when the number of entries
    // carrying that tag has changed since the cached run.
    private async Task ShowTagRollupAsync(string tag)
    {
        DetailContent.Visibility = Visibility.Collapsed;
        TagRollupContent.Visibility = Visibility.Visible;
        TagRollupTitle.Text = tag;

        List<ClipEntry> members = _entries.Where(e => e.Category == tag).ToList();
        TagRollupCount.Text = members.Count == 1 ? "1 entry" : $"{members.Count} entries";
        TagRollupEntries.ItemsSource = members;

        if (_tagRollupCache.TryGetValue(tag, out var cached) && cached.Count == members.Count)
        {
            TagRollupSummary.Text = cached.Summary;
            return;
        }

        if (members.Count == 0)
        {
            TagRollupSummary.Text = "(no entries yet — drag a card onto this tag)";
            return;
        }

        TagRollupSummary.Text = "(generating report…)";

        string model = GetSelectedModel(TextModelCombo, "gemma4:e4b");
        List<string> summaries = members
            .Select(e => string.IsNullOrWhiteSpace(e.Summary) ? e.Title : e.Summary)
            .ToList();

        BeginOllamaCall();
        try
        {
            string rollup = await _ollama.SummarizeGroupAsync(tag, summaries, model);
            _tagRollupCache[tag] = (members.Count, rollup);

            // Only overwrite what's currently on screen if the user hasn't
            // since switched to a different tab.
            if (_selectedTag == tag)
            {
                TagRollupSummary.Text = rollup;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (_selectedTag == tag)
            {
                TagRollupSummary.Text = $"(couldn't reach Ollama: {ex.Message})";
            }
        }
        finally
        {
            EndOllamaCall();
        }
    }

    // Deletes every entry under `tag` in one shot (the tab's "✕" button).
    // Distinct from DeleteEntry_Click, which removes a single card.
    private void CloseTag_Click(string tag, RoutedEventArgs e)
    {
        e.Handled = true;

        List<ClipEntry> members = _entries.Where(entry => entry.Category == tag).ToList();
        if (members.Count == 0)
        {
            // Nothing to confirm-delete - just drop the empty tag itself.
            if (_extraTags.Remove(tag))
            {
                if (_selectedTag == tag)
                {
                    SelectTag(null);
                }
                else
                {
                    RebuildTagRibbon();
                }
            }

            return;
        }

        MessageBoxResult result = MessageBox.Show(
            members.Count == 1
                ? $"Delete 1 entry tagged \"{tag}\"? This can't be undone."
                : $"Delete all {members.Count} entries tagged \"{tag}\"? This can't be undone.",
            "Close tag",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        foreach (ClipEntry entry in members)
        {
            entry.PropertyChanged -= Entry_PropertyChanged;
            _entries.Remove(entry);
            _ = _store.DeleteAsync(entry);
        }

        _tagRollupCache.Remove(tag);

        if (_selectedTag == tag)
        {
            SelectTag(null);
        }
        else
        {
            RebuildTagRibbon();
        }
    }

    // Far-right "Delete all" button on the ribbon (row 0) - wipes every
    // entry regardless of tag, unlike CloseTag_Click which is scoped to one.
    private void DeleteAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_entries.Count == 0)
        {
            return;
        }

        MessageBoxResult result = MessageBox.Show(
            $"Delete all {_entries.Count} entries? This can't be undone.",
            "Delete all",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        foreach (ClipEntry entry in _entries.ToList())
        {
            entry.PropertyChanged -= Entry_PropertyChanged;
            _entries.Remove(entry);
            _ = _store.DeleteAsync(entry);
        }

        _tagRollupCache.Clear();
        SelectTag(null);
    }

    private void AllTagsButton_Click(object sender, RoutedEventArgs e)
    {
        AllTagsList.ItemsSource = BuildTagOptions();
        AllTagsPopup.IsOpen = true;
    }

    private void AllTagsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AllTagsList.SelectedItem is TagOption option)
        {
            SelectTag(option.Tag);
        }

        AllTagsPopup.IsOpen = false;
        AllTagsList.SelectedItem = null;
    }

    // Tag is null for the "All" pseudo-tag, non-null for a real Category value.
    private record TagOption(string Label, int Count, string? Tag)
    {
        public string Display => $"{Label}   {Count}";
    }
}
