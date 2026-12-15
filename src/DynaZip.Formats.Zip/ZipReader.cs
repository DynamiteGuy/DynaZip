using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using DynaZip.Core.Archives;
using DynaZip.Core.Model;
using DynaZip.Core.Security;
using DynaZip.Formats.Zip.Crypto;
using DynaZip.Formats.Zip.IO;

namespace DynaZip.Formats.Zip;

/// <summary>
/// Reads ZIP archives as described in PKWARE APPNOTE.TXT: locates the end of central directory
/// record (and its ZIP64 counterpart), parses the central directory, and opens entry data.
/// </summary>
public sealed class ZipReader : IArchiveReader
{
    private const int EocdSize = 22;
    private const int Zip64LocatorSize = 20;
    private const int Zip64EocdMinSize = 56;
    private const int CentralHeaderSize = 46;
    private const int LocalHeaderSize = 30;
    private const int MaxCommentLength = 0xFFFF;

    private static readonly Encoding Cp437;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly List<ZipEntryRecord> _records;
    private readonly Dictionary<ArchiveEntry, ZipEntryRecord> _byEntry;

    static ZipReader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp437 = Encoding.GetEncoding(437);
    }

    private ZipReader(Stream stream, bool leaveOpen, List<ZipEntryRecord> records, string comment)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _records = records;
        Comment = comment;

        var entries = new List<ArchiveEntry>(records.Count);
        _byEntry = new Dictionary<ArchiveEntry, ZipEntryRecord>(records.Count, ReferenceEqualityComparer.Instance);
        foreach (var record in records)
        {
            var entry = record.ToArchiveEntry();
            entries.Add(entry);
            _byEntry[entry] = record;
        }

        Entries = entries;
    }

    /// <inheritdoc />
    public IReadOnlyList<ArchiveEntry> Entries { get; }

    /// <summary>The archive comment, or an empty string.</summary>
    public string Comment { get; }

    internal const FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;

    /// <summary>
    /// Opens a ZIP file from disk. Split archives are found automatically: pass the .zip of a
    /// .z01/.z02/.zip set, or any part of a .zip.001/.zip.002 set.
    /// </summary>
    /// <remarks>
    /// The file is shared for reading, writing and deleting, so an archive open in DynaZip never
    /// blocks another program (a backup or disc-burning tool, say) from reading, moving or
    /// replacing it.
    /// </remarks>
    public static ZipReader Open(string path)
    {
        var (parts, layout) = SplitArchive.Resolve(path);
        Stream stream = layout == SplitArchive.Layout.OneFile
            ? new FileStream(parts[0], FileMode.Open, FileAccess.Read, ShareAll, 1 << 16, FileOptions.RandomAccess)
            : new ConcatenatedReadStream(parts);
        try
        {
            IReadOnlyList<long>? diskStarts = layout == SplitArchive.Layout.Segmented ? ((ConcatenatedReadStream)stream).Starts : null;
            var reader = Open(stream, leaveOpen: false, diskStarts);
            reader.IsSplit = layout != SplitArchive.Layout.OneFile;
            return reader;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Opens a ZIP archive from a seekable stream.</summary>
    public static ZipReader Open(Stream stream, bool leaveOpen = false) => Open(stream, leaveOpen, diskStarts: null);

    /// <param name="diskStarts">For a split set joined into one stream: where each disk (part) begins.</param>
    internal static ZipReader Open(Stream stream, bool leaveOpen, IReadOnlyList<long>? diskStarts)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek || !stream.CanRead)
        {
            throw new ArgumentException("ZIP reading needs a readable, seekable stream.", nameof(stream));
        }

        var disks = new DiskMap(diskStarts);
        var directory = FindCentralDirectory(stream, disks);
        var records = ReadCentralDirectory(stream, directory, disks);
        return new ZipReader(stream, leaveOpen, records, directory.Comment);
    }

    /// <summary>Turns (disk number, disk-relative offset) pairs into positions in the joined stream.</summary>
    private sealed class DiskMap(IReadOnlyList<long>? starts)
    {
        public bool IsSplit => starts is { Count: > 1 };

        public long ToGlobal(uint disk, long offset, string what)
        {
            if (starts is null || starts.Count <= 1)
            {
                if (disk != 0) throw new InvalidDataException($"The {what} is on disk {disk + 1}, but only one part of a split archive was found.");
                return offset;
            }

            if (disk >= starts.Count) throw new InvalidDataException($"The {what} is on disk {disk + 1}, but the set has only {starts.Count} parts.");
            return starts[(int)disk] + offset;
        }
    }

    /// <inheritdoc />
    public Stream OpenEntry(ArchiveEntry entry, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_byEntry.TryGetValue(entry, out var record))
        {
            throw new ArgumentException("The entry does not belong to this archive.", nameof(entry));
        }

        if (record.IsDirectory)
        {
            return Stream.Null;
        }

        if ((record.Flags & ZipFlags.StrongEncryption) != 0)
        {
            throw new NotSupportedException($"\"{record.Name}\" uses PKWARE strong encryption, which DynaZip does not support.");
        }

        long dataStart = GetDataStart(record);
        Stream raw = new SubReadStream(_stream, dataStart, record.CompressedSize);
        Stream? encrypted = null;
        bool checkCrc = true;

        if (record.Method == ZipMethod.Aes)
        {
            if (record.Aes is null)
            {
                throw new InvalidDataException($"\"{record.Name}\" is marked as AES-encrypted but has no AES extra field.");
            }

            if (string.IsNullOrEmpty(password)) throw new ArchivePasswordException(record.Name, PasswordProblem.Required);
            raw = encrypted = new WinZipAesReadStream(raw, record.CompressedSize, record.Aes.Strength, password, record.Name);

            // AE-2 stores no CRC; the HMAC protects the data instead.
            checkCrc = record.Aes.VendorVersion == WinZipAes.VendorAe1;
        }
        else if (record.IsEncrypted)
        {
            if (string.IsNullOrEmpty(password)) throw new ArchivePasswordException(record.Name, PasswordProblem.Required);
            byte check = (record.Flags & ZipFlags.DataDescriptor) != 0 ? (byte)(record.DosTime >> 8) : (byte)(record.Crc32 >> 24);
            raw = encrypted = ZipCryptoReadStream.Open(raw, password, check, record.Name);
        }

        Stream decompressed = record.ActualMethod switch
        {
            ZipMethod.Stored => raw,
            ZipMethod.Deflated => new DeflateStream(raw, CompressionMode.Decompress),
            _ => throw new NotSupportedException(
                $"\"{record.Name}\" uses {ZipMethod.Describe(record.ActualMethod)} compression, which is not supported yet."),
        };

        return new CrcVerifyingStream(decompressed, record.Crc32, record.UncompressedSize, record.Name, checkCrc, encrypted);
    }

    /// <summary>True when the archive spans several files (.z01… or .zip.001…).</summary>
    public bool IsSplit { get; private set; }

    /// <summary>The central directory record of an entry, and a stream of its stored (still compressed and encrypted) bytes.</summary>
    internal (ZipEntryRecord Record, Stream Data) OpenRaw(ArchiveEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_byEntry.TryGetValue(entry, out var record))
        {
            throw new ArgumentException("The entry does not belong to this archive.", nameof(entry));
        }

        if (record.IsDirectory) return (record, Stream.Null);
        long dataStart = GetDataStart(record);
        return (record, new SubReadStream(_stream, dataStart, record.CompressedSize));
    }

    /// <summary>Compression method name for display, such as "Deflate".</summary>
    public string GetMethodName(ArchiveEntry entry) =>
        _byEntry.TryGetValue(entry, out var record) ? ZipMethod.Describe(record.ActualMethod) : "?";

    /// <summary>Encryption name for display, such as "AES-256", "ZipCrypto" or an empty string.</summary>
    public string GetEncryptionName(ArchiveEntry entry)
    {
        if (!_byEntry.TryGetValue(entry, out var record) || !record.IsEncrypted) return string.Empty;
        if (record.Aes is { } aes) return $"AES-{WinZipAes.KeyLength(aes.Strength) * 8}";
        return "ZipCrypto";
    }

    public void Dispose()
    {
        if (!_leaveOpen) _stream.Dispose();
    }

    private long GetDataStart(ZipEntryRecord record)
    {
        if (record.LocalHeaderOffset < 0 || record.LocalHeaderOffset > _stream.Length - LocalHeaderSize)
        {
            throw new InvalidDataException($"Local header offset for \"{record.Name}\" points outside the archive.");
        }

        Span<byte> header = stackalloc byte[LocalHeaderSize];
        _stream.Position = record.LocalHeaderOffset;
        _stream.ReadExactly(header);

        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != ZipSignatures.LocalFileHeader)
        {
            throw new InvalidDataException($"Local header for \"{record.Name}\" is missing or damaged.");
        }

        ushort nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[26..]);
        ushort extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
        return record.LocalHeaderOffset + LocalHeaderSize + nameLength + extraLength;
    }

    private sealed record DirectoryLocation(long Offset, long Size, long EntryCount, long BaseOffset, string Comment);

    private static DirectoryLocation FindCentralDirectory(Stream stream, DiskMap disks)
    {
        long length = stream.Length;
        if (length < EocdSize)
        {
            throw new InvalidDataException("The file is too small to be a ZIP archive.");
        }

        int tailLength = (int)Math.Min(length, EocdSize + MaxCommentLength);
        byte[] tail = new byte[tailLength];
        stream.Position = length - tailLength;
        stream.ReadExactly(tail);

        int eocd = -1;
        for (int i = tailLength - EocdSize; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) != ZipSignatures.EndOfCentralDirectory) continue;

            ushort commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20));
            if (i + EocdSize + commentLength <= tailLength)
            {
                eocd = i;
                break;
            }
        }

        if (eocd < 0)
        {
            throw new InvalidDataException("No end of central directory record found. The file is not a ZIP archive, or it is truncated.");
        }

        var record = tail.AsSpan(eocd, EocdSize);
        uint diskNumber = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        uint directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        long entryCount = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
        long directorySize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
        long directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(record[20..]);
        string comment = Cp437.GetString(tail, eocd + EocdSize, commentLen);

        long eocdPosition = length - tailLength + eocd;
        long directoryEnd = eocdPosition;

        // ZIP64: a locator sits immediately before the classic record.
        if (eocdPosition >= Zip64LocatorSize)
        {
            Span<byte> locator = stackalloc byte[Zip64LocatorSize];
            stream.Position = eocdPosition - Zip64LocatorSize;
            stream.ReadExactly(locator);

            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) == ZipSignatures.Zip64EndOfCentralDirectoryLocator)
            {
                uint zip64Disk = BinaryPrimitives.ReadUInt32LittleEndian(locator[4..]);
                long zip64Offset = ReadInt64(locator[8..]);
                long zip64Global = disks.ToGlobal(zip64Disk, zip64Offset, "ZIP64 end record");

                // Data may be prepended (for example a self-extractor stub), so trust the locator's
                // position over the stored offset when they disagree.
                long expected = eocdPosition - Zip64LocatorSize - Zip64EocdMinSize;
                long zip64Position = TryReadZip64Eocd(stream, zip64Global, out var zip64)
                    ? zip64Global
                    : TryReadZip64Eocd(stream, expected, out zip64) ? expected : -1;

                if (zip64Position < 0)
                {
                    throw new InvalidDataException("The ZIP64 end of central directory record is missing or damaged.");
                }

                diskNumber = zip64.Disk;
                directoryDisk = zip64.DirectoryDisk;
                entryCount = zip64.EntryCount;
                directorySize = zip64.DirectorySize;
                directoryOffset = zip64.DirectoryOffset;
                directoryEnd = zip64Position;
            }
        }

        if (disks.IsSplit || diskNumber != 0 || directoryDisk != 0)
        {
            // Split set: offsets are relative to the start of each part, and no stub can be prepended.
            long start = disks.ToGlobal(directoryDisk, directoryOffset, "central directory");
            return new DirectoryLocation(start, directorySize, entryCount, 0, comment);
        }

        if (directorySize < 0 || directoryOffset < 0 || directorySize > directoryEnd || directoryOffset > directoryEnd - directorySize)
        {
            throw new InvalidDataException("The central directory location is invalid.");
        }

        long baseOffset = directoryEnd - directorySize - directoryOffset;
        return new DirectoryLocation(directoryOffset + baseOffset, directorySize, entryCount, baseOffset, comment);
    }

    private readonly record struct Zip64Eocd(uint Disk, uint DirectoryDisk, long EntryCount, long DirectorySize, long DirectoryOffset);

    private static bool TryReadZip64Eocd(Stream stream, long position, out Zip64Eocd result)
    {
        result = default;
        if (position < 0 || position + Zip64EocdMinSize > stream.Length) return false;

        Span<byte> buffer = stackalloc byte[Zip64EocdMinSize];
        stream.Position = position;
        stream.ReadExactly(buffer);
        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != ZipSignatures.Zip64EndOfCentralDirectory) return false;

        result = new Zip64Eocd(
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[20..]),
            ReadInt64(buffer[32..]),
            ReadInt64(buffer[40..]),
            ReadInt64(buffer[48..]));
        return true;
    }

    private static List<ZipEntryRecord> ReadCentralDirectory(Stream stream, DirectoryLocation location, DiskMap disks)
    {
        if (location.Offset < 0 || location.Size < 0 || location.Offset > stream.Length || location.Size > stream.Length - location.Offset)
        {
            throw new InvalidDataException("The central directory runs past the end of the file.");
        }

        if (location.Size > int.MaxValue)
        {
            throw new NotSupportedException("Central directories over 2 GB are not supported.");
        }

        byte[] directory = new byte[location.Size];
        stream.Position = location.Offset;
        stream.ReadExactly(directory);

        // Each header is at least 46 bytes, which bounds how many entries a hostile count can claim.
        int capacity = (int)Math.Min(location.EntryCount, directory.Length / CentralHeaderSize);
        var records = new List<ZipEntryRecord>(capacity);

        int pos = 0;
        while (pos + CentralHeaderSize <= directory.Length &&
               BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(pos)) == ZipSignatures.CentralDirectoryHeader)
        {
            records.Add(ParseCentralHeader(directory, ref pos, location.BaseOffset, disks));
        }

        if (records.Count != location.EntryCount && location.EntryCount != ZipLimits.Max16)
        {
            throw new InvalidDataException(
                $"The central directory lists {records.Count:N0} entries but the archive declares {location.EntryCount:N0}.");
        }

        return records;
    }

    private static ZipEntryRecord ParseCentralHeader(byte[] directory, ref int pos, long baseOffset, DiskMap disks)
    {
        var h = directory.AsSpan(pos);
        ushort versionMadeBy = BinaryPrimitives.ReadUInt16LittleEndian(h[4..]);
        ushort versionNeeded = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
        var flags = (ZipFlags)BinaryPrimitives.ReadUInt16LittleEndian(h[8..]);
        ushort method = BinaryPrimitives.ReadUInt16LittleEndian(h[10..]);
        ushort time = BinaryPrimitives.ReadUInt16LittleEndian(h[12..]);
        ushort date = BinaryPrimitives.ReadUInt16LittleEndian(h[14..]);
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(h[16..]);
        long compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
        long uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
        ushort nameLength = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
        ushort extraLength = BinaryPrimitives.ReadUInt16LittleEndian(h[30..]);
        ushort commentLength = BinaryPrimitives.ReadUInt16LittleEndian(h[32..]);
        uint diskStart = BinaryPrimitives.ReadUInt16LittleEndian(h[34..]);
        uint externalAttributes = BinaryPrimitives.ReadUInt32LittleEndian(h[38..]);
        long localOffset = BinaryPrimitives.ReadUInt32LittleEndian(h[42..]);

        int total = CentralHeaderSize + nameLength + extraLength + commentLength;
        if (pos + total > directory.Length)
        {
            throw new InvalidDataException("A central directory header runs past the end of the directory.");
        }

        var nameBytes = h.Slice(CentralHeaderSize, nameLength);
        var extra = h.Slice(CentralHeaderSize + nameLength, extraLength);

        string name = (flags & ZipFlags.Utf8) != 0 ? Encoding.UTF8.GetString(nameBytes) : Cp437.GetString(nameBytes);
        DateTimeOffset? modified = DosDateTime.ToDateTime(date, time);

        AesExtra? aes = null;

        // Extra fields (APPNOTE 4.5).
        int e = 0;
        while (e + 4 <= extra.Length)
        {
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra[e..]);
            ushort size = BinaryPrimitives.ReadUInt16LittleEndian(extra[(e + 2)..]);
            if (e + 4 + size > extra.Length) break;
            var data = extra.Slice(e + 4, size);

            switch (id)
            {
                case ZipExtraId.Zip64:
                    // Only the fields whose classic value is all ones are present, in this order (APPNOTE 4.5.3).
                    int z = 0;
                    if (uncompressedSize == ZipLimits.Max32 && z + 8 <= data.Length) { uncompressedSize = ReadInt64(data[z..]); z += 8; }
                    if (compressedSize == ZipLimits.Max32 && z + 8 <= data.Length) { compressedSize = ReadInt64(data[z..]); z += 8; }
                    if (localOffset == ZipLimits.Max32 && z + 8 <= data.Length) { localOffset = ReadInt64(data[z..]); z += 8; }
                    if (diskStart == ZipLimits.Max16 && z + 4 <= data.Length) { diskStart = BinaryPrimitives.ReadUInt32LittleEndian(data[z..]); }
                    break;

                case ZipExtraId.Ntfs:
                    modified = ReadNtfsModified(data) ?? modified;
                    break;

                case ZipExtraId.WinZipAes when data.Length >= WinZipAes.ExtraDataLength:
                    aes = new AesExtra(
                        BinaryPrimitives.ReadUInt16LittleEndian(data),
                        data[4],
                        BinaryPrimitives.ReadUInt16LittleEndian(data[5..]));
                    break;

                case ZipExtraId.UnicodePath when data.Length > 5 && data[0] == 1:
                    // Only trust it when its CRC matches the header name it replaces (APPNOTE 4.6.9).
                    if (BinaryPrimitives.ReadUInt32LittleEndian(data[1..]) == Crc32.HashToUInt32(nameBytes))
                    {
                        name = Encoding.UTF8.GetString(data[5..]);
                    }

                    break;
            }

            e += 4 + size;
        }

        pos += total;

        long localHeader = disks.IsSplit
            ? disks.ToGlobal(diskStart, localOffset, $"entry \"{name}\"")
            : diskStart == 0 ? localOffset + baseOffset : disks.ToGlobal(diskStart, localOffset, $"entry \"{name}\"");

        byte host = (byte)(versionMadeBy >> 8);
        bool dosDirectory = host is 0 or 10 or 14 && (externalAttributes & 0x10) != 0;
        bool isDirectory = name.EndsWith('/') || name.EndsWith('\\') || (dosDirectory && uncompressedSize == 0);

        return new ZipEntryRecord
        {
            Name = name,
            VersionMadeBy = versionMadeBy,
            VersionNeeded = versionNeeded,
            Flags = flags,
            Method = method,
            Crc32 = crc,
            CompressedSize = compressedSize,
            UncompressedSize = uncompressedSize,
            LocalHeaderOffset = localHeader,
            DiskNumberStart = diskStart,
            ExternalAttributes = externalAttributes,
            LastModified = modified,
            IsDirectory = isDirectory,
            DosTime = time,
            DosDate = date,
            Aes = aes,
        };
    }

    private static long ReadInt64(ReadOnlySpan<byte> data)
    {
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(data);
        if (value > long.MaxValue) throw new InvalidDataException("A ZIP64 size or offset is out of range.");
        return (long)value;
    }

    private static DateTimeOffset? ReadNtfsModified(ReadOnlySpan<byte> data)
    {
        // 4 reserved bytes, then tag/size attributes; tag 1 holds three FILETIMEs (APPNOTE 4.5.5).
        int p = 4;
        while (p + 4 <= data.Length)
        {
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(data[p..]);
            ushort size = BinaryPrimitives.ReadUInt16LittleEndian(data[(p + 2)..]);
            if (p + 4 + size > data.Length) return null;
            if (tag == 1 && size >= 8)
            {
                long fileTime = BinaryPrimitives.ReadInt64LittleEndian(data[(p + 4)..]);
                if (fileTime <= 0 || fileTime > DateTime.MaxValue.ToFileTimeUtc()) return null;
                return DateTimeOffset.FromFileTime(fileTime);
            }

            p += 4 + size;
        }

        return null;
    }
}
