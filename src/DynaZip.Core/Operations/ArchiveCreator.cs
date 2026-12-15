using System.IO.Compression;
using DynaZip.Core.Archives;
using DynaZip.Core.Model;

namespace DynaZip.Core.Operations;

/// <summary>Options for <see cref="ArchiveCreator"/>.</summary>
public sealed record CreateOptions
{
    public CompressionLevel Level { get; init; } = CompressionLevel.Optimal;

    /// <summary>Full path of the archive being written, so it is never added to itself.</summary>
    public string? ArchivePath { get; init; }
}

/// <summary>Outcome of a create job.</summary>
public sealed record CreateResult(int FilesAdded, int DirectoriesAdded, long BytesRead, IReadOnlyList<OperationIssue> Issues);

/// <summary>Adds files and folders from disk to an archive.</summary>
public static class ArchiveCreator
{
    private sealed record Item(string FullPath, string EntryName, bool IsDirectory, long Length, DateTimeOffset Modified);

    public static CreateResult Create(
        IArchiveWriter writer,
        IEnumerable<string> paths,
        CreateOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(paths);
        options ??= new CreateOptions();

        var issues = new List<OperationIssue>();
        string? exclude = options.ArchivePath is null ? null : Path.GetFullPath(options.ArchivePath);
        var items = new List<Item>();

        foreach (string path in paths)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                items.Add(new Item(full, info.Name, false, info.Length, info.LastWriteTimeUtc));
            }
            else if (Directory.Exists(full))
            {
                var info = new DirectoryInfo(full);
                Collect(info, info.Name, items, issues, cancellationToken);
            }
            else
            {
                issues.Add(new OperationIssue(path, "Not found."));
            }
        }

        if (exclude is not null)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            items.RemoveAll(i => string.Equals(i.FullPath, exclude, comparison));
        }

        long totalBytes = items.Sum(i => i.Length);
        long processed = 0;
        int files = 0, directories = 0, done = 0;

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress(item.EntryName, processed, totalBytes, done, items.Count));
            done++;

            if (item.IsDirectory)
            {
                writer.AddDirectory(item.EntryName, item.Modified);
                directories++;
                continue;
            }

            FileStream source;
            try
            {
                source = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing has been written for this file yet, so it can be left out safely.
                issues.Add(new OperationIssue(item.FullPath, $"Not added: {ex.Message}"));
                continue;
            }

            // A failure while writing leaves the archive unusable, so it propagates to the caller.
            using (source)
            {
                var reporter = new InlineProgress(read =>
                {
                    processed += read;
                    progress?.Report(new OperationProgress(item.EntryName, processed, totalBytes, done - 1, items.Count));
                });
                writer.AddFile(item.EntryName, source, item.Modified, options.Level, source.Length, reporter, cancellationToken);
                files++;
            }
        }

        writer.Finish();
        progress?.Report(new OperationProgress(null, processed, totalBytes, items.Count, items.Count));
        return new CreateResult(files, directories, processed, issues);
    }

    private static void Collect(DirectoryInfo directory, string entryName, List<Item> items, List<OperationIssue> issues, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        items.Add(new Item(directory.FullName, entryName + "/", true, 0, directory.LastWriteTimeUtc));

        IEnumerable<FileSystemInfo> children;
        try
        {
            children = directory.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(new OperationIssue(directory.FullName, ex.Message));
            return;
        }

        foreach (var child in children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            string childName = entryName + "/" + child.Name;
            if (child is DirectoryInfo subdirectory)
            {
                // Do not follow junctions or folder symlinks: they can loop or reach outside the selection.
                if ((subdirectory.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    issues.Add(new OperationIssue(subdirectory.FullName, "Skipped: folder link or junction."));
                    continue;
                }

                Collect(subdirectory, childName, items, issues, cancellationToken);
            }
            else if (child is FileInfo file)
            {
                items.Add(new Item(file.FullName, childName, false, file.Length, file.LastWriteTimeUtc));
            }
        }
    }

    /// <summary>Synchronous progress callback; <see cref="Progress{T}"/> would post to another thread.</summary>
    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
