using DynaZip.Core.Model;

namespace DynaZip.Core.Archives;

/// <summary>Read access to an opened archive, independent of its format.</summary>
public interface IArchiveReader : IDisposable
{
    /// <summary>All entries, in the order the archive stores them.</summary>
    IReadOnlyList<ArchiveEntry> Entries { get; }

    /// <summary>
    /// Opens a stream of an entry's uncompressed data. Reading it to the end verifies its checksum,
    /// and an <see cref="InvalidDataException"/> is thrown when the data is damaged.
    /// </summary>
    Stream OpenEntry(ArchiveEntry entry, string? password = null);
}
