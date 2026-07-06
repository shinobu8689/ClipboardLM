using System.IO;
using System.Windows.Media.Imaging;
using ClipboardLM.Data;
using ClipboardLM.Models;
using Microsoft.EntityFrameworkCore;

namespace ClipboardLM.Services;

// Persists ClipEntry objects to the local SQLite database via EF Core so
// captured entries survive the app being closed and reopened. Every call
// opens its own short-lived DbContext - entry volume here is small (a
// personal clipboard history) so there's no need to keep one alive across
// the app's lifetime or worry about DbContext thread-affinity.
public class ClipboardStore
{
    public ClipboardStore()
    {
        using var db = new ClipboardDbContext();
        db.Database.EnsureCreated();
    }

    // Oldest first, so callers that insert each one at index 0 (see
    // MainWindow.InsertEntry) end up with the original newest-first order.
    public async Task<List<ClipEntry>> LoadAllAsync()
    {
        using var db = new ClipboardDbContext();
        List<ClipEntryRecord> records = await db.Entries
            .OrderBy(r => r.Timestamp)
            .ToListAsync();

        return records.Select(ToEntry).ToList();
    }

    public async Task AddAsync(ClipEntry entry)
    {
        using var db = new ClipboardDbContext();
        ClipEntryRecord record = ToRecord(entry);
        db.Entries.Add(record);
        await db.SaveChangesAsync();
        entry.Id = record.Id;
    }

    public async Task UpdateAsync(ClipEntry entry)
    {
        if (entry.Id == 0)
        {
            return;
        }

        using var db = new ClipboardDbContext();
        ClipEntryRecord? record = await db.Entries.FindAsync(entry.Id);
        if (record == null)
        {
            return;
        }

        record.Title = entry.Title;
        record.Category = entry.Category;
        record.Summary = entry.Summary;
        record.RawText = entry.RawText;
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(ClipEntry entry)
    {
        if (entry.Id == 0)
        {
            return;
        }

        using var db = new ClipboardDbContext();
        ClipEntryRecord? record = await db.Entries.FindAsync(entry.Id);
        if (record == null)
        {
            return;
        }

        db.Entries.Remove(record);
        await db.SaveChangesAsync();
    }

    private static ClipEntryRecord ToRecord(ClipEntry entry)
    {
        return new ClipEntryRecord
        {
            Title = entry.Title,
            Snippet = entry.Snippet,
            Source = entry.Source,
            RawText = entry.RawText,
            Timestamp = entry.Timestamp,
            IsImage = entry.IsImage,
            ImageBytes = EncodeImage(entry.Image),
            Category = entry.Category,
            Summary = entry.Summary,
        };
    }

    private static ClipEntry ToEntry(ClipEntryRecord record)
    {
        return new ClipEntry
        {
            Id = record.Id,
            Title = record.Title,
            Snippet = record.Snippet,
            Source = record.Source,
            RawText = record.RawText,
            Timestamp = record.Timestamp,
            IsImage = record.IsImage,
            Image = DecodeImage(record.ImageBytes),
            Category = record.Category,
            Summary = record.Summary,
        };
    }

    private static byte[]? EncodeImage(BitmapSource? image)
    {
        if (image == null)
        {
            return null;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapSource? DecodeImage(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0)
        {
            return null;
        }

        var bitmap = new BitmapImage();
        using var stream = new MemoryStream(bytes);
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
