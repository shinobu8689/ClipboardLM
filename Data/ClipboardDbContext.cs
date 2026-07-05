using System.IO;
using Microsoft.EntityFrameworkCore;

namespace ClipboardLM.Data;

public class ClipboardDbContext : DbContext
{
    // %LocalAppData%\ClipboardLM\clipboard.db - survives app restarts and
    // doesn't need admin rights to write to, unlike Program Files.
    public static readonly string DbPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClipboardLM",
        "clipboard.db");

    public DbSet<ClipEntryRecord> Entries => Set<ClipEntryRecord>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        optionsBuilder.UseSqlite($"Data Source={DbPath}");
    }
}
