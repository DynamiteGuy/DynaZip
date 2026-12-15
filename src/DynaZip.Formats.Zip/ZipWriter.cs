using System.Buffers;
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

/// <summary>Options for <see cref="ZipWriter"/>.</summary>
public sealed record ZipWriterOptions
{
    /// <summary>Write ZIP64 records for every entry and the archive end, even when not needed. For testing.</summary>
    public bool ForceZip64 { get; init; }

    /// <summary>Optional archive comment, ASCII only.</summary>
    public string Comment { get; init; } = string.Empty;

    /// <summary>Encryption for file entries. Needs <see cref="Password"/>. Folder entries are never encrypted.</summary>
    public EncryptionMethod Encryption { get; init; } = EncryptionMethod.None;

    /// <summary>Password used when <see cref="Encryption"/> is not <see cref="EncryptionMethod.None"/>.</summary>
    public string? Password { get; init; }

    /// <summary>Test hook: encode the AES password with this instead of UTF-8, to mimic other tools.</summary>
    internal System.Text.Encoding? PasswordEncoding { get; init; }
}

/// <summary>
/// Writes ZIP archives as described in PKWARE APPNOTE.TXT. Output must be seekable: each entry's
/// CRC and sizes are patched into its local header after the data is written, so no data
/// descriptors are needed. ZIP64 records are added only where sizes, offsets or counts need them.
/// File entries can be encrypted with WinZip AES (AE-2). Writing to a <see cref="SplitVolumeStream"/>
/// produces a split archive (APPNOTE 8.5).
/// </summary>
public sealed class ZipWriter : IArchiveWriter
{
    private const int LocalHeaderSize = 30;
    private const int CentralHeaderSize = 46;
    private const int NtfsExtraSize = 36;
    private const int Zip64LocalExtraSize = 20;
    private const int AesExtraSize = 4 + WinZipAes.ExtraDataLength;
    private const int BufferSize = 1 << 17;
    private const uint SingleSegmentMarker = 0x30304B50; // APPNOTE 8.5.4 "PK00"

    private readonly Stream _output;
    private readonly SplitVolumeStream? _split;
    private readonly bool _leaveOpen;
    private readonly ZipWriterOptions _options;
    private readonly byte? _aesStrength;
    private readonly List<PendingEntry> _entries = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private bool _finished;

    private sealed class PendingEntry
    {
        public required byte[] NameBytes { get; init; }
        public required ZipFlags Flags { get; init; }
        public required ushort Method { get; set; }
        public required byte? AesStrength { get; init; }
        public ushort AesVendorVersion { get; init; } = WinZipAes.VendorAe2;
        public ushort MinVersionNeeded { get; init; }
        public required ushort DosDate { get; init; }
        public required ushort DosTime { get; init; }
        public required long FileTime { get; init; }
        public required long LocalHeaderOffset { get; init; }
        public required uint DiskNumber { get; init; }
        public required long DiskOffset { get; init; }
        public required uint ExternalAttributes { get; init; }
        public required bool Zip64InLocal { get; init; }
        public uint Crc { get; set; }
        public long CompressedSize { get; set; }
        public long UncompressedSize { get; set; }
        public uint CentralDisk { get; set; }

        /// <summary>Method written in the header: 99 for AES, else the real method.</summary>
        public ushort HeaderMethod => AesStrength is null ? Method : ZipMethod.Aes;
    }

    public ZipWriter(Stream output, bool leaveOpen = false, ZipWriterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite || !output.CanSeek)
        {
            throw new ArgumentException("ZIP writing needs a writable, seekable stream.", nameof(output));
        }

        _output = output;
        _split = output as SplitVolumeStream;
        _leaveOpen = leaveOpen;
        _options = options ?? new ZipWriterOptions();
        if (_options.Comment.Length > ZipLimits.Max16 || _options.Comment.Any(c => c > 127))
        {
            throw new ArgumentException("The comment must be ASCII and at most 65,535 characters.", nameof(options));
        }

        _aesStrength = _options.Encryption switch
        {
            EncryptionMethod.None => null,
            EncryptionMethod.Aes128 => 1,
            EncryptionMethod.Aes192 => 2,
            EncryptionMethod.Aes256 => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(options), "Unknown encryption method."),
        };

        if (_aesStrength is not null && string.IsNullOrEmpty(_options.Password))
        {
            throw new ArgumentException("Encryption needs a password.", nameof(options));
        }

        if (_split is not null)
        {
            // APPNOTE 8.5.3: a split archive starts with the spanning signature.
            Span<byte> marker = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(marker, ZipSignatures.SplitArchiveMarker);
            _output.Write(marker);
        }
    }

    /// <summary>Creates (or overwrites) a ZIP file on disk.</summary>
    public static ZipWriter Create(string path, ZipWriterOptions? options = null) =>
        new(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16), leaveOpen: false, options);

    /// <summary>Creates a split archive: path.z01, path.z02, … and path.zip, each at most <paramref name="volumeSize"/> bytes.</summary>
    public static ZipWriter CreateSplit(string path, long volumeSize, ZipWriterOptions? options = null) =>
        new(new SplitVolumeStream(path, volumeSize), leaveOpen: false, options);

    /// <summary>Volume files of a split archive, once finished; otherwise just the archive.</summary>
    public IReadOnlyList<string>? VolumePaths => _split?.VolumePaths;

    /// <inheritdoc />
    public void AddDirectory(string name, DateTimeOffset lastModified)
    {
        string normalized = NormalizeName(name).TrimEnd('/') + "/";
        WriteLocalHeader(normalized, ZipMethod.Stored, aesStrength: null, lastModified, zip64: _options.ForceZip64, attributes: 0x10, out _);
    }

    /// <inheritdoc />
    public void AddFile(
        string name,
        Stream source,
        DateTimeOffset lastModified,
        CompressionLevel level,
        long? sizeHint,
        IProgress<long>? bytesRead = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        string normalized = NormalizeName(name);
        if (normalized.EndsWith('/'))
        {
            throw new ArgumentException("A file name cannot end with '/'.", nameof(name));
        }

        bool store = level == CompressionLevel.NoCompression || sizeHint == 0;
        ushort method = store ? ZipMethod.Stored : ZipMethod.Deflated;
        bool zip64 = _options.ForceZip64 || sizeHint is null || sizeHint >= ZipLimits.Zip64LocalThreshold;

        var entry = WriteLocalHeader(normalized, method, _aesStrength, lastModified, zip64, attributes: 0x20, out long dataStart);
        long sourceStart = source.CanSeek ? source.Position : 0;

        var (crc, total) = WriteData(source, method, level, bytesRead, cancellationToken);
        long end = _output.Position;
        long overhead = _aesStrength is { } s ? WinZipAes.Overhead(s) : 0;

        // Already-compressed data (JPEG, MP4, other archives) grows slightly under Deflate.
        // When the source can be rewound, store it instead so the archive never gets bigger.
        if (!store && end - dataStart > total + overhead && source.CanSeek)
        {
            source.Position = sourceStart;
            _output.SetLength(dataStart);
            _output.Position = dataStart;
            (crc, total) = WriteData(source, ZipMethod.Stored, level, progress: null, cancellationToken);
            end = _output.Position;
            entry.Method = ZipMethod.Stored;
            PatchMethod(entry);
        }

        // AE-2 stores no CRC so the checksum of the plaintext is not exposed.
        entry.Crc = entry.AesStrength is null ? crc : 0;
        entry.UncompressedSize = total;
        entry.CompressedSize = end - dataStart;

        if (!entry.Zip64InLocal && (entry.UncompressedSize >= ZipLimits.Max32 || entry.CompressedSize >= ZipLimits.Max32))
        {
            throw new InvalidOperationException(
                $"\"{normalized}\" grew past 4 GiB but was started without ZIP64. Pass an accurate size hint.");
        }

        PatchLocalSizes(entry, end);
    }

    /// <summary>
    /// Copies an entry from another ZIP archive without decompressing or decrypting it, optionally
    /// under a new name. Encrypted entries stay encrypted with their original password.
    /// </summary>
    public void CopyEntryFrom(
        ZipReader source,
        ArchiveEntry entry,
        string? newName = null,
        IProgress<long>? bytesCopied = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (record, data) = source.OpenRaw(entry);
        using (data)
        {
            if ((record.Flags & ZipFlags.StrongEncryption) != 0)
            {
                throw new NotSupportedException($"\"{record.Name}\" uses PKWARE strong encryption, which DynaZip cannot copy.");
            }

            string name = NormalizeName(newName ?? record.Name);
            if (record.IsDirectory && !name.EndsWith('/')) name += "/";
            if (!record.IsDirectory && name.EndsWith('/'))
            {
                throw new ArgumentException("A file name cannot end with '/'.", nameof(newName));
            }

            bool zip64 = _options.ForceZip64 ||
                         record.CompressedSize >= ZipLimits.Zip64LocalThreshold ||
                         record.UncompressedSize >= ZipLimits.Zip64LocalThreshold;

            // ZipCrypto checks its password against the DOS time when bit 3 is set, so the bit and the time are kept.
            var keptFlags = record.Flags & (ZipFlags.Encrypted | ZipFlags.DataDescriptor);
            byte host = (byte)(record.VersionMadeBy >> 8);
            uint attributes = host is 0 or 10 or 14
                ? record.ExternalAttributes & 0xFFFF
                : record.IsDirectory ? 0x10u : 0x20u;
            DateTimeOffset modified = record.LastModified ?? DosDateTime.ToDateTime(record.DosDate, record.DosTime) ?? DateTimeOffset.UnixEpoch;

            var pending = WriteLocalHeader(
                name,
                record.ActualMethod,
                record.Aes?.Strength,
                modified,
                zip64,
                attributes,
                out long dataStart,
                keptFlags,
                (record.DosDate, record.DosTime),
                record.Aes?.VendorVersion ?? WinZipAes.VendorAe2,
                (ushort)(record.VersionNeeded & 0xFF));

            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int read;
                while ((read = data.Read(buffer, 0, BufferSize)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _output.Write(buffer, 0, read);
                    bytesCopied?.Report(read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            long end = _output.Position;
            if (end - dataStart != record.CompressedSize)
            {
                throw new InvalidDataException($"\"{record.Name}\" is shorter than the archive says.");
            }

            pending.Crc = record.Crc32;
            pending.CompressedSize = record.CompressedSize;
            pending.UncompressedSize = record.UncompressedSize;

            if ((keptFlags & ZipFlags.DataDescriptor) != 0)
            {
                // Bit 3: the local header keeps zeros and a data descriptor follows the data (APPNOTE 4.3.9).
                int length = zip64 ? 24 : 16;
                EnsureContiguous(length);
                Span<byte> descriptor = stackalloc byte[24];
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor, ZipSignatures.DataDescriptor);
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], pending.Crc);
                if (zip64)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(descriptor[8..], pending.CompressedSize);
                    BinaryPrimitives.WriteInt64LittleEndian(descriptor[16..], pending.UncompressedSize);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(descriptor[8..], (uint)pending.CompressedSize);
                    BinaryPrimitives.WriteUInt32LittleEndian(descriptor[12..], (uint)pending.UncompressedSize);
                }

                _output.Write(descriptor[..length]);
            }
            else
            {
                PatchLocalSizes(pending, end);
            }
        }
    }

    private void PatchLocalSizes(PendingEntry entry, long end)
    {
        // Patch CRC and sizes into the local header (APPNOTE 4.3.7).
        Span<byte> patch = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(patch, entry.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(patch[4..], entry.Zip64InLocal ? ZipLimits.Max32 : (uint)entry.CompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(patch[8..], entry.Zip64InLocal ? ZipLimits.Max32 : (uint)entry.UncompressedSize);
        _output.Position = entry.LocalHeaderOffset + 14;
        _output.Write(patch);

        if (entry.Zip64InLocal)
        {
            Span<byte> sizes = stackalloc byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(sizes, entry.UncompressedSize);
            BinaryPrimitives.WriteInt64LittleEndian(sizes[8..], entry.CompressedSize);
            _output.Position = entry.LocalHeaderOffset + LocalHeaderSize + entry.NameBytes.Length + 4;
            _output.Write(sizes);
        }

        _output.Position = end;
    }

    /// <inheritdoc />
    public void Finish()
    {
        if (_finished) return;
        _finished = true;

        long directoryStart = _output.Position;
        var (directoryDisk, directoryDiskOffset) = Locate(directoryStart);
        bool directoryDiskKnown = false;
        foreach (var entry in _entries)
        {
            WriteCentralHeader(entry, ref directoryDisk, ref directoryDiskOffset, ref directoryDiskKnown);
        }

        long directorySize = _output.Position - directoryStart;
        byte[] comment = Encoding.ASCII.GetBytes(_options.Comment);

        // All end records stay together in the last volume.
        EnsureContiguous(56 + 20 + 22 + comment.Length);

        long zip64EndPosition = _output.Position;
        var (lastDisk, zip64EndOffset) = Locate(zip64EndPosition);
        int entriesOnLastDisk = _entries.Count(e => e.CentralDisk == lastDisk);

        bool zip64End = _options.ForceZip64 ||
                        _entries.Count >= ZipLimits.Max16 ||
                        directoryDiskOffset >= ZipLimits.Max32 ||
                        directorySize >= ZipLimits.Max32 ||
                        lastDisk >= ZipLimits.Max16;

        if (zip64End)
        {
            // ZIP64 end of central directory record (APPNOTE 4.3.14).
            Span<byte> record = stackalloc byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(record, ZipSignatures.Zip64EndOfCentralDirectory);
            BinaryPrimitives.WriteUInt64LittleEndian(record[4..], 44);
            BinaryPrimitives.WriteUInt16LittleEndian(record[12..], ZipLimits.VersionMadeBy);
            BinaryPrimitives.WriteUInt16LittleEndian(record[14..], ZipLimits.VersionZip64);
            BinaryPrimitives.WriteUInt32LittleEndian(record[16..], lastDisk);
            BinaryPrimitives.WriteUInt32LittleEndian(record[20..], directoryDisk);
            BinaryPrimitives.WriteInt64LittleEndian(record[24..], entriesOnLastDisk);
            BinaryPrimitives.WriteInt64LittleEndian(record[32..], _entries.Count);
            BinaryPrimitives.WriteInt64LittleEndian(record[40..], directorySize);
            BinaryPrimitives.WriteInt64LittleEndian(record[48..], directoryDiskOffset);
            _output.Write(record);

            // ZIP64 end of central directory locator (APPNOTE 4.3.15).
            Span<byte> locator = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(locator, ZipSignatures.Zip64EndOfCentralDirectoryLocator);
            BinaryPrimitives.WriteUInt32LittleEndian(locator[4..], lastDisk);
            BinaryPrimitives.WriteInt64LittleEndian(locator[8..], zip64EndOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(locator[16..], lastDisk + 1);
            _output.Write(locator);
        }

        // End of central directory record (APPNOTE 4.3.16).
        Span<byte> eocd = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, ZipSignatures.EndOfCentralDirectory);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[4..], Clamp16(lastDisk, zip64End));
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[6..], Clamp16(directoryDisk, zip64End));
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[8..], Clamp16((uint)entriesOnLastDisk, zip64End));
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[10..], Clamp16((uint)_entries.Count, zip64End));
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[12..], zip64End ? ZipLimits.Max32 : (uint)directorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[16..], zip64End ? ZipLimits.Max32 : (uint)directoryDiskOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[20..], (ushort)comment.Length);
        _output.Write(eocd);
        _output.Write(comment);

        _output.SetLength(_output.Position);

        if (_split is not null)
        {
            if (_split.VolumeCount == 1)
            {
                // APPNOTE 8.5.4: a split that needed only one segment uses the temporary marker.
                Span<byte> marker = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(marker, SingleSegmentMarker);
                _output.Position = 0;
                _output.Write(marker);
            }

            _split.Complete();
        }
        else
        {
            _output.Flush();
        }
    }

    public void Dispose()
    {
        if (!_leaveOpen) _output.Dispose();
    }

    private static ushort Clamp16(uint value, bool zip64) => zip64 || value >= ZipLimits.Max16 ? ZipLimits.Max16 : (ushort)value;

    private (uint Disk, long Offset) Locate(long position) => _split?.Locate(position) ?? (0, position);

    private void EnsureContiguous(int count) => _split?.EnsureContiguous(count);

    private (uint Crc, long Total) WriteData(Stream source, ushort method, CompressionLevel level, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var crc = new Crc32();
        long total = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using Stream encrypted = _aesStrength is { } strength
                ? new WinZipAesWriteStream(new NonClosingStream(_output), (_options.PasswordEncoding ?? System.Text.Encoding.UTF8).GetBytes(_options.Password!), strength)
                : new NonClosingStream(_output);
            using (Stream sink = method == ZipMethod.Stored ? new NonClosingStream(encrypted) : new DeflateStream(encrypted, level, leaveOpen: true))
            {
                int read;
                while ((read = source.Read(buffer, 0, BufferSize)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    crc.Append(buffer.AsSpan(0, read));
                    sink.Write(buffer, 0, read);
                    total += read;
                    progress?.Report(read);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (crc.GetCurrentHashAsUInt32(), total);
    }

    private void PatchMethod(PendingEntry entry)
    {
        long resume = _output.Position;
        if (entry.AesStrength is not null)
        {
            // The real method lives in the last two bytes of the AES extra field.
            long aesExtra = entry.LocalHeaderOffset + LocalHeaderSize + entry.NameBytes.Length + (entry.Zip64InLocal ? Zip64LocalExtraSize : 0);
            Span<byte> method = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(method, entry.Method);
            _output.Position = aesExtra + 9;
            _output.Write(method);
        }
        else
        {
            Span<byte> fields = stackalloc byte[6];
            BinaryPrimitives.WriteUInt16LittleEndian(fields, VersionNeeded(entry.Method, entry.Zip64InLocal));
            BinaryPrimitives.WriteUInt16LittleEndian(fields[2..], (ushort)entry.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(fields[4..], entry.Method);
            _output.Position = entry.LocalHeaderOffset + 4;
            _output.Write(fields);
        }

        _output.Position = resume;
    }

    private string NormalizeName(string name)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        ArgumentException.ThrowIfNullOrEmpty(name);

        string normalized = name.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0)
        {
            throw new ArgumentException("Entry name is empty.", nameof(name));
        }

        if (!_names.Add(normalized))
        {
            throw new ArgumentException($"The archive already has an entry named \"{normalized}\".", nameof(name));
        }

        return normalized;
    }

    private PendingEntry WriteLocalHeader(
        string name,
        ushort method,
        byte? aesStrength,
        DateTimeOffset modified,
        bool zip64,
        uint attributes,
        out long dataStart,
        ZipFlags copiedFlags = ZipFlags.None,
        (ushort Date, ushort Time)? dos = null,
        ushort aesVendorVersion = WinZipAes.VendorAe2,
        ushort minVersionNeeded = 0)
    {
        bool ascii = name.All(c => c < 128);
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length > ZipLimits.Max16)
        {
            throw new ArgumentException("Entry name is longer than 65,535 bytes.", nameof(name));
        }

        int extraLength = NtfsExtraSize + (zip64 ? Zip64LocalExtraSize : 0) + (aesStrength is null ? 0 : AesExtraSize);
        EnsureContiguous(LocalHeaderSize + nameBytes.Length + extraLength);

        var flags = (ascii ? ZipFlags.None : ZipFlags.Utf8) | (aesStrength is null ? ZipFlags.None : ZipFlags.Encrypted) | copiedFlags;
        var (dosDate, dosTime) = dos ?? DosDateTime.FromDateTime(modified);
        long offset = _output.Position;
        var (disk, diskOffset) = Locate(offset);
        var entry = new PendingEntry
        {
            NameBytes = nameBytes,
            Flags = flags,
            Method = method,
            AesStrength = aesStrength,
            AesVendorVersion = aesVendorVersion,
            MinVersionNeeded = minVersionNeeded,
            DosDate = dosDate,
            DosTime = dosTime,
            FileTime = modified.ToFileTime(),
            LocalHeaderOffset = offset,
            DiskNumber = disk,
            DiskOffset = diskOffset,
            ExternalAttributes = attributes,
            Zip64InLocal = zip64,
        };

        Span<byte> header = stackalloc byte[LocalHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, ZipSignatures.LocalFileHeader);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], Math.Max(VersionNeeded(method, zip64), minVersionNeeded));
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], entry.HeaderMethod);
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], dosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], dosDate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[14..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[18..], zip64 ? ZipLimits.Max32 : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[22..], zip64 ? ZipLimits.Max32 : 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header[26..], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[28..], (ushort)extraLength);
        _output.Write(header);
        _output.Write(nameBytes);

        if (zip64)
        {
            // Sizes are patched once the data is written.
            Span<byte> z = stackalloc byte[Zip64LocalExtraSize];
            BinaryPrimitives.WriteUInt16LittleEndian(z, ZipExtraId.Zip64);
            BinaryPrimitives.WriteUInt16LittleEndian(z[2..], 16);
            _output.Write(z);
        }

        if (aesStrength is { } strength) WriteAesExtra(strength, method, aesVendorVersion);
        WriteNtfsExtra(entry.FileTime);

        dataStart = _output.Position;
        _entries.Add(entry);
        return entry;
    }

    private void WriteCentralHeader(PendingEntry entry, ref uint directoryDisk, ref long directoryDiskOffset, ref bool directoryDiskKnown)
    {
        bool bigUncompressed = _options.ForceZip64 || entry.UncompressedSize >= ZipLimits.Max32;
        bool bigCompressed = _options.ForceZip64 || entry.CompressedSize >= ZipLimits.Max32;
        bool bigOffset = _options.ForceZip64 || entry.DiskOffset >= ZipLimits.Max32;
        bool bigDisk = entry.DiskNumber >= ZipLimits.Max16;
        int zip64Fields = (bigUncompressed ? 8 : 0) + (bigCompressed ? 8 : 0) + (bigOffset ? 8 : 0) + (bigDisk ? 4 : 0);
        int zip64Length = zip64Fields > 0 ? 4 + zip64Fields : 0;
        bool zip64 = zip64Fields > 0 || entry.Zip64InLocal;
        int aesLength = entry.AesStrength is null ? 0 : AesExtraSize;

        EnsureContiguous(CentralHeaderSize + entry.NameBytes.Length + zip64Length + aesLength + NtfsExtraSize);
        var (disk, diskOffset) = Locate(_output.Position);
        if (!directoryDiskKnown)
        {
            // The directory starts wherever its first header lands (possibly a fresh volume).
            directoryDisk = disk;
            directoryDiskOffset = diskOffset;
            directoryDiskKnown = true;
        }

        entry.CentralDisk = disk;

        Span<byte> header = stackalloc byte[CentralHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, ZipSignatures.CentralDirectoryHeader);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], ZipLimits.VersionMadeBy);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], Math.Max(VersionNeeded(entry.Method, zip64), entry.MinVersionNeeded));
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], (ushort)entry.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], entry.HeaderMethod);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], entry.DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], entry.DosDate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], entry.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], bigCompressed ? ZipLimits.Max32 : (uint)entry.CompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], bigUncompressed ? ZipLimits.Max32 : (uint)entry.UncompressedSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[28..], (ushort)entry.NameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[30..], (ushort)(zip64Length + aesLength + NtfsExtraSize));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], bigDisk ? ZipLimits.Max16 : (ushort)entry.DiskNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(header[36..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[38..], entry.ExternalAttributes);
        BinaryPrimitives.WriteUInt32LittleEndian(header[42..], bigOffset ? ZipLimits.Max32 : (uint)entry.DiskOffset);
        _output.Write(header);
        _output.Write(entry.NameBytes);

        if (zip64Length > 0)
        {
            Span<byte> z = stackalloc byte[zip64Length];
            BinaryPrimitives.WriteUInt16LittleEndian(z, ZipExtraId.Zip64);
            BinaryPrimitives.WriteUInt16LittleEndian(z[2..], (ushort)(zip64Length - 4));
            int p = 4;
            if (bigUncompressed) { BinaryPrimitives.WriteInt64LittleEndian(z[p..], entry.UncompressedSize); p += 8; }
            if (bigCompressed) { BinaryPrimitives.WriteInt64LittleEndian(z[p..], entry.CompressedSize); p += 8; }
            if (bigOffset) { BinaryPrimitives.WriteInt64LittleEndian(z[p..], entry.DiskOffset); p += 8; }
            if (bigDisk) { BinaryPrimitives.WriteUInt32LittleEndian(z[p..], entry.DiskNumber); }
            _output.Write(z);
        }

        if (entry.AesStrength is { } strength) WriteAesExtra(strength, entry.Method, entry.AesVendorVersion);
        WriteNtfsExtra(entry.FileTime);
    }

    private void WriteAesExtra(byte strength, ushort actualMethod, ushort vendorVersion)
    {
        // WinZip AES extra field: vendor version (AE-2), vendor ID "AE", strength, actual method.
        Span<byte> aes = stackalloc byte[AesExtraSize];
        BinaryPrimitives.WriteUInt16LittleEndian(aes, ZipExtraId.WinZipAes);
        BinaryPrimitives.WriteUInt16LittleEndian(aes[2..], WinZipAes.ExtraDataLength);
        BinaryPrimitives.WriteUInt16LittleEndian(aes[4..], vendorVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(aes[6..], WinZipAes.VendorId);
        aes[8] = strength;
        BinaryPrimitives.WriteUInt16LittleEndian(aes[9..], actualMethod);
        _output.Write(aes);
    }

    private void WriteNtfsExtra(long fileTime)
    {
        // NTFS extra field (APPNOTE 4.5.5): reserved, then tag 1 with modified, accessed, created FILETIMEs.
        Span<byte> ntfs = stackalloc byte[NtfsExtraSize];
        BinaryPrimitives.WriteUInt16LittleEndian(ntfs, ZipExtraId.Ntfs);
        BinaryPrimitives.WriteUInt16LittleEndian(ntfs[2..], NtfsExtraSize - 4);
        BinaryPrimitives.WriteUInt32LittleEndian(ntfs[4..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(ntfs[8..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ntfs[10..], 24);
        BinaryPrimitives.WriteInt64LittleEndian(ntfs[12..], fileTime);
        BinaryPrimitives.WriteInt64LittleEndian(ntfs[20..], fileTime);
        BinaryPrimitives.WriteInt64LittleEndian(ntfs[28..], fileTime);
        _output.Write(ntfs);
    }

    /// <summary>WinZip's AES spec keeps the version needed the same as for the unencrypted entry.</summary>
    private static ushort VersionNeeded(ushort method, bool zip64) =>
        zip64 ? ZipLimits.VersionZip64 : method == ZipMethod.Deflated ? ZipLimits.VersionDeflate : ZipLimits.VersionStored;

    /// <summary>Lets layered streams be disposed without closing the archive stream underneath.</summary>
    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    }
}
