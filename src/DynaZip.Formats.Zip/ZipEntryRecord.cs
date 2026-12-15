using DynaZip.Core.Model;

namespace DynaZip.Formats.Zip;

/// <summary>Everything the central directory says about one entry.</summary>
internal sealed class ZipEntryRecord
{
    public required string Name { get; init; }
    public required ushort VersionMadeBy { get; init; }
    public required ushort VersionNeeded { get; init; }
    public required ZipFlags Flags { get; init; }
    public required ushort Method { get; init; }
    public required uint Crc32 { get; init; }
    public required long CompressedSize { get; init; }
    public required long UncompressedSize { get; init; }
    public required long LocalHeaderOffset { get; init; }
    public required uint DiskNumberStart { get; init; }
    public required uint ExternalAttributes { get; init; }
    public required DateTimeOffset? LastModified { get; init; }
    public required bool IsDirectory { get; init; }

    public bool IsEncrypted => (Flags & ZipFlags.Encrypted) != 0;

    public ArchiveEntry ToArchiveEntry() => new(
        Name,
        IsDirectory,
        UncompressedSize,
        CompressedSize,
        LastModified,
        IsEncrypted,
        Crc32);
}
