using DynaZip.Core.Security;
using DynaZip.Core.Archives;
using DynaZip.Core.Model;
using DynaZip.Core.Safety;

namespace DynaZip.Core.Operations;

/// <summary>What to do when a file being extracted already exists.</summary>
public enum OverwriteMode
{
    /// <summary>Leave the existing file and report the entry as skipped.</summary>
    Skip,

    /// <summary>Replace the existing file.</summary>
    Overwrite,
}

/// <summary>Options for <see cref="ArchiveExtractor"/>.</summary>
public sealed record ExtractOptions
{
    public OverwriteMode Overwrite { get; init; } = OverwriteMode.Skip;
    public ExtractionLimits Limits { get; init; } = ExtractionLimits.Default;
    public string? Password { get; init; }

    /// <summary>Only extract entries this returns true for. Null extracts everything.</summary>
    public Func<ArchiveEntry, bool>? Filter { get; init; }

    /// <summary>
    /// Folder inside the archive, such as "docs/2026/", whose contents are extracted directly into
    /// the destination: "docs/2026/a.txt" becomes "a.txt". Entries outside it keep their full names.
    /// </summary>
    public string EntryRoot { get; init; } = string.Empty;
}

/// <summary>Outcome of an extract job.</summary>
public sealed record ExtractResult(int FilesWritten, int DirectoriesCreated, long BytesWritten, IReadOnlyList<OperationIssue> Issues)
{
    public bool Succeeded => Issues.Count == 0;
}

/// <summary>Extracts archive entries to a folder, refusing any entry that would escape it.</summary>
public static class ArchiveExtractor
{
    private const string TempSuffix = ".dynazip-partial";

    public static ExtractResult Extract(
        IArchiveReader reader,
        string destinationFolder,
        ExtractOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(destinationFolder);
        options ??= new ExtractOptions();

        Directory.CreateDirectory(destinationFolder);

        var entries = reader.Entries.Where(e => options.Filter?.Invoke(e) ?? true).ToList();
        long totalBytes = entries.Where(e => !e.IsDirectory).Sum(e => e.UncompressedSize);
        var issues = new List<OperationIssue>();
        var directoryTimes = new List<(string Path, DateTimeOffset Time)>();
        int files = 0, directories = 0, done = 0;
        long written = 0;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress(entry.Name, written, totalBytes, done, entries.Count));
            done++;

            string relativeName = RelativeName(entry.Name, options.EntryRoot);
            if (relativeName.Length == 0)
            {
                // The root folder's own entry: the destination itself.
                continue;
            }

            if (!SafeExtractPath.TryResolve(destinationFolder, relativeName, out string target, out string? reason))
            {
                issues.Add(new OperationIssue(entry.Name, $"Not extracted: {reason}"));
                continue;
            }

            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(target);
                directories++;
                if (entry.LastModified is { } dirTime) directoryTimes.Add((target, dirTime));
                continue;
            }

            if (!options.Limits.IsRatioAllowed(entry.UncompressedSize, entry.CompressedSize))
            {
                issues.Add(new OperationIssue(entry.Name, "Not extracted: compression ratio is suspiciously high (possible zip bomb)."));
                continue;
            }

            if (written + entry.UncompressedSize > options.Limits.MaxTotalBytes)
            {
                issues.Add(new OperationIssue(entry.Name, "Not extracted: the job would exceed the total size limit."));
                continue;
            }

            if (Directory.Exists(target))
            {
                issues.Add(new OperationIssue(entry.Name, "Not extracted: a folder with that name already exists."));
                continue;
            }

            if (File.Exists(target) && options.Overwrite == OverwriteMode.Skip)
            {
                issues.Add(new OperationIssue(entry.Name, "Skipped: file already exists."));
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temp = target + TempSuffix;
            long before = written;
            try
            {
                using (var input = reader.OpenEntry(entry, options.Password))
                using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    byte[] buffer = new byte[1 << 17];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        written += read;
                        progress?.Report(new OperationProgress(entry.Name, written, totalBytes, done - 1, entries.Count));
                    }
                }

                File.Move(temp, target, overwrite: true);
                if (entry.LastModified is { } time) File.SetLastWriteTimeUtc(target, time.UtcDateTime);
                files++;
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException or ArchivePasswordException)
            {
                TryDelete(temp);
                written = before;
                issues.Add(new OperationIssue(entry.Name, ex.Message));
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }

        // Folder times last, since writing files into a folder changes its time.
        foreach (var (path, time) in directoryTimes)
        {
            try { Directory.SetLastWriteTimeUtc(path, time.UtcDateTime); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        progress?.Report(new OperationProgress(null, written, totalBytes, entries.Count, entries.Count));
        return new ExtractResult(files, directories, written, issues);
    }

    private static string RelativeName(string name, string root)
    {
        if (root.Length == 0) return name;
        string normalizedRoot = root.Replace('\\', '/').Trim('/') + "/";
        string normalized = name.Replace('\\', '/');
        if (normalized.StartsWith(normalizedRoot, StringComparison.Ordinal)) return normalized[normalizedRoot.Length..];
        if (normalized == normalizedRoot.TrimEnd('/')) return string.Empty;
        return name;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
