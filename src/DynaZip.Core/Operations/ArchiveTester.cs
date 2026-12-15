using DynaZip.Core.Security;
using DynaZip.Core.Archives;
using DynaZip.Core.Model;

namespace DynaZip.Core.Operations;

/// <summary>Outcome of testing an archive.</summary>
public sealed record TestResult(int EntriesTested, IReadOnlyList<OperationIssue> Issues)
{
    public bool Succeeded => Issues.Count == 0;
}

/// <summary>Reads every entry to the end so checksums are verified, without writing anything.</summary>
public static class ArchiveTester
{
    public static TestResult Test(
        IArchiveReader reader,
        string? password = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var files = reader.Entries.Where(e => !e.IsDirectory).ToList();
        long total = files.Sum(e => e.UncompressedSize);
        long processed = 0;
        var issues = new List<OperationIssue>();
        byte[] buffer = new byte[1 << 17];

        for (int i = 0; i < files.Count; i++)
        {
            var entry = files[i];
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress(entry.Name, processed, total, i, files.Count));
            try
            {
                using var stream = reader.OpenEntry(entry, password);
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    processed += read;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or ArchivePasswordException)
            {
                issues.Add(new OperationIssue(entry.Name, ex.Message));
            }
        }

        progress?.Report(new OperationProgress(null, processed, total, files.Count, files.Count));
        return new TestResult(files.Count, issues);
    }
}
