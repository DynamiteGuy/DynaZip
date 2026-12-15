namespace DynaZip.Core.Model;

/// <summary>One file or folder inside an archive, independent of archive format.</summary>
/// <param name="Name">Path inside the archive, using '/' as the separator.</param>
/// <param name="IsDirectory">True for folder entries.</param>
/// <param name="UncompressedSize">Size after extraction, in bytes.</param>
/// <param name="CompressedSize">Size stored in the archive, in bytes.</param>
/// <param name="LastModified">Last-modified time, if the archive records one.</param>
/// <param name="IsEncrypted">True when a password is needed to extract.</param>
/// <param name="Crc32">CRC-32 of the uncompressed data, when the format records it.</param>
public sealed record ArchiveEntry(
    string Name,
    bool IsDirectory,
    long UncompressedSize,
    long CompressedSize,
    DateTimeOffset? LastModified,
    bool IsEncrypted,
    uint? Crc32);
