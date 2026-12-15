using System.IO.Compression;

namespace DynaZip.Core.Archives;

/// <summary>Write access to a new archive. Call <see cref="Finish"/> once every entry is added.</summary>
public interface IArchiveWriter : IDisposable
{
    /// <summary>Adds a folder entry. <paramref name="name"/> uses '/' as the separator.</summary>
    void AddDirectory(string name, DateTimeOffset lastModified);

    /// <summary>
    /// Adds a file entry, reading <paramref name="source"/> to its end.
    /// <paramref name="sizeHint"/> is the source length when known; it lets small files skip ZIP64 records.
    /// </summary>
    void AddFile(
        string name,
        Stream source,
        DateTimeOffset lastModified,
        CompressionLevel level,
        long? sizeHint,
        IProgress<long>? bytesRead = null,
        CancellationToken cancellationToken = default);

    /// <summary>Writes the archive's index. No entries can be added afterwards.</summary>
    void Finish();
}
