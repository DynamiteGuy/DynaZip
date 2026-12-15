using DynaZip.Core.Model;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;

namespace DynaZip.Formats.Zip;

/// <summary>Changes to make to an existing ZIP archive.</summary>
public sealed record ZipUpdate
{
    /// <summary>
    /// Entries to remove. A name ending in '/' removes that folder and everything under it,
    /// whether or not the archive has an entry for the folder itself.
    /// </summary>
    public IReadOnlyCollection<string> Delete { get; init; } = [];

    /// <summary>
    /// Entries to rename, old name to new name. Folder names end in '/' and move everything under them.
    /// </summary>
    public IReadOnlyDictionary<string, string> Rename { get; init; } = new Dictionary<string, string>();

    /// <summary>Files and folders on disk to add. An entry with the same name is replaced.</summary>
    public IReadOnlyCollection<string> Add { get; init; } = [];

    /// <summary>Folder inside the archive that <see cref="Add"/> goes into, such as "docs/".</summary>
    public string AddPrefix { get; init; } = string.Empty;

    /// <summary>Compression for added files.</summary>
    public System.IO.Compression.CompressionLevel Level { get; init; } = System.IO.Compression.CompressionLevel.Optimal;

    /// <summary>Encryption for added files. Entries already in the archive keep theirs.</summary>
    public EncryptionMethod Encryption { get; init; } = EncryptionMethod.None;

    /// <summary>Password for <see cref="Encryption"/>.</summary>
    public string? Password { get; init; }
}

/// <summary>Outcome of an update.</summary>
public sealed record UpdateResult(int EntriesKept, int EntriesRemoved, int EntriesRenamed, int FilesAdded, IReadOnlyList<OperationIssue> Issues);

/// <summary>
/// Adds, removes and renames entries in a ZIP archive. The archive is rewritten to a temporary
/// file next to it, copying kept entries as stored bytes (no recompression, and encrypted entries
/// need no password), and the original is replaced only when everything succeeded.
/// </summary>
public static class ZipUpdater
{
    private const string TempSuffix = ".dynazip-update";

    public static UpdateResult Update(
        string archivePath,
        ZipUpdate update,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        ArgumentNullException.ThrowIfNull(update);

        string fullPath = Path.GetFullPath(archivePath);
        string tempPath = fullPath + TempSuffix;
        var createOptions = new CreateOptions
        {
            Level = update.Level,
            ArchivePath = fullPath,
            EntryPrefix = update.AddPrefix,
            FinishArchive = false,
        };

        var plan = ArchiveCreator.Scan(update.Add, createOptions, cancellationToken);
        var added = new HashSet<string>(plan.Items.Select(i => i.EntryName), StringComparer.OrdinalIgnoreCase);

        int kept = 0, removed = 0, renamed = 0;
        CreateResult created;

        using (var reader = ZipReader.Open(fullPath))
        {
            if (reader.IsSplit)
            {
                throw new NotSupportedException("Split archives cannot be changed. Extract the files and make a new archive instead.");
            }

            var copies = new List<(ArchiveEntry Entry, string Name)>();
            foreach (var entry in reader.Entries)
            {
                if (IsDeleted(entry.Name, update.Delete))
                {
                    removed++;
                    continue;
                }

                string name = Renamed(entry.Name, update.Rename);
                if (!string.Equals(name, entry.Name, StringComparison.Ordinal)) renamed++;

                if (added.Contains(name))
                {
                    // Replaced by a file or folder being added.
                    removed++;
                    continue;
                }

                copies.Add((entry, name));
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (entry, name) in copies)
            {
                if (!names.Add(name))
                {
                    throw new InvalidOperationException($"The archive would have two entries named \"{name}\".");
                }
            }

            long copyBytes = copies.Sum(c => c.Entry.CompressedSize);
            long totalBytes = copyBytes + plan.TotalBytes;
            int totalEntries = copies.Count + plan.Items.Count;

            try
            {
                using var output = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
                using var writer = new ZipWriter(output, leaveOpen: true, new ZipWriterOptions
                {
                    Encryption = update.Encryption,
                    Password = update.Password,
                    Comment = reader.Comment,
                });

                long done = 0;
                foreach (var (entry, name) in copies)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new OperationProgress(name, done, totalBytes, kept, totalEntries));
                    var reporter = new InlineProgress(read =>
                    {
                        done += read;
                        progress?.Report(new OperationProgress(name, done, totalBytes, kept, totalEntries));
                    });
                    writer.CopyEntryFrom(reader, entry, name, reporter, cancellationToken);
                    kept++;
                }

                var offset = new InlineProgress<OperationProgress>(p => progress?.Report(p with
                {
                    BytesProcessed = copyBytes + p.BytesProcessed,
                    BytesTotal = totalBytes,
                    EntriesProcessed = kept + p.EntriesProcessed,
                    EntriesTotal = totalEntries,
                }));
                created = ArchiveCreator.Create(writer, plan, createOptions, offset, cancellationToken);
                writer.Finish();
                output.Flush(flushToDisk: true);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }

        // The reader is closed now, so the original can be replaced.
        try
        {
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }

        return new UpdateResult(kept, removed, renamed, created.FilesAdded, created.Issues);
    }

    /// <summary>True when <paramref name="name"/> is one of the deleted entries or inside a deleted folder.</summary>
    public static bool IsDeleted(string name, IReadOnlyCollection<string> deleted)
    {
        foreach (string target in deleted)
        {
            if (string.Equals(name, target, StringComparison.Ordinal)) return true;
            if (target.EndsWith('/') && name.StartsWith(target, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>The name an entry gets after the renames: its own, or its folder's.</summary>
    public static string Renamed(string name, IReadOnlyDictionary<string, string> renames)
    {
        if (renames.TryGetValue(name, out string? exact)) return exact;
        foreach (var (from, to) in renames)
        {
            if (from.EndsWith('/') && name.StartsWith(from, StringComparison.Ordinal))
            {
                return to.TrimEnd('/') + "/" + name[from.Length..];
            }
        }

        return name;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temp file is harmless.
        }
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
