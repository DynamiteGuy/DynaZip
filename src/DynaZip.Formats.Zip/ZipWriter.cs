using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using DynaZip.Core.Archives;

namespace DynaZip.Formats.Zip;

/// <summary>Options for <see cref="ZipWriter"/>.</summary>
public sealed record ZipWriterOptions
{
    /// <summary>Write ZIP64 records for every entry and the archive end, even when not needed. For testing.</summary>
    public bool ForceZip64 { get; init; }

    /// <summary>Optional archive comment, ASCII only.</summary>
    public string Comment { get; init; } = string.Empty;
}

/// <summary>
/// Writes ZIP archives as described in PKWARE APPNOTE.TXT. Output must be seekable: each entry's
/// CRC and sizes are patched into its local header after the data is written, so no data
/// descriptors are needed. ZIP64 records are added only where sizes, offsets or counts need them.
/// </summary>
public sealed class ZipWriter : IArchiveWriter
{
    private const int LocalHeaderSize = 30;
    private const int NtfsExtraSize = 36;
    private const int Zip64LocalExtraSize = 20;
    private const int BufferSize = 1 << 17;

    private readonly Stream _output;
    private readonly bool _leaveOpen;
    private readonly ZipWriterOptions _options;
    private readonly List<PendingEntry> _entries = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private bool _finished;

    private sealed class PendingEntry
    {
        public required byte[] NameBytes { get; init; }
        public required ZipFlags Flags { get; init; }
        public required ushort Method { get; set; }
        public required ushort DosDate { get; init; }
        public required ushort DosTime { get; init; }
        public required long FileTime { get; init; }
        public required long LocalHeaderOffset { get; init; }
        public required uint ExternalAttributes { get; init; }
        public required bool Zip64InLocal { get; init; }
        public uint Crc { get; set; }
        public long CompressedSize { get; set; }
        public long UncompressedSize { get; set; }
    }

    public ZipWriter(Stream output, bool leaveOpen = false, ZipWriterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite || !output.CanSeek)
        {
            throw new ArgumentException("ZIP writing needs a writable, seekable stream.", nameof(output));
        }

        _output = output;
        _leaveOpen = leaveOpen;
        _options = options ?? new ZipWriterOptions();
        if (_options.Comment.Length > ZipLimits.Max16 || _options.Comment.Any(c => c > 127))
        {
            throw new ArgumentException("The comment must be ASCII and at most 65,535 characters.", nameof(options));
        }
    }

    /// <summary>Creates (or overwrites) a ZIP file on disk.</summary>
    public static ZipWriter Create(string path, ZipWriterOptions? options = null) =>
        new(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16), leaveOpen: false, options);

    /// <inheritdoc />
    public void AddDirectory(string name, DateTimeOffset lastModified)
    {
        string normalized = NormalizeName(name).TrimEnd('/') + "/";
        WriteLocalHeader(normalized, ZipMethod.Stored, lastModified, zip64: _options.ForceZip64, attributes: 0x10, out _);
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

        var entry = WriteLocalHeader(normalized, method, lastModified, zip64, attributes: 0x20, out long dataStart);

        var crc = new Crc32();
        long total = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using (Stream sink = store ? new NonClosingStream(_output) : new DeflateStream(_output, level, leaveOpen: true))
            {
                int read;
                while ((read = source.Read(buffer, 0, BufferSize)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    crc.Append(buffer.AsSpan(0, read));
                    sink.Write(buffer, 0, read);
                    total += read;
                    bytesRead?.Report(read);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        long end = _output.Position;
        entry.Crc = crc.GetCurrentHashAsUInt32();
        entry.UncompressedSize = total;
        entry.CompressedSize = end - dataStart;

        // Already-compressed data (JPEG, MP4, other archives) grows slightly under Deflate.
        // When the source can be rewound, store it instead so the archive never gets bigger.
        if (!store && entry.CompressedSize > entry.UncompressedSize && source.CanSeek)
        {
            source.Position = source.Position - total;
            _output.Position = dataStart;
            _output.SetLength(dataStart);
            source.CopyTo(_output, BufferSize);
            end = _output.Position;
            entry.Method = ZipMethod.Stored;
            entry.CompressedSize = end - dataStart;

            Span<byte> methodPatch = stackalloc byte[6];
            BinaryPrimitives.WriteUInt16LittleEndian(methodPatch, VersionNeeded(ZipMethod.Stored, entry.Zip64InLocal));
            BinaryPrimitives.WriteUInt16LittleEndian(methodPatch[2..], (ushort)entry.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(methodPatch[4..], ZipMethod.Stored);
            _output.Position = entry.LocalHeaderOffset + 4;
            _output.Write(methodPatch);
        }

        if (!entry.Zip64InLocal && (entry.UncompressedSize >= ZipLimits.Max32 || entry.CompressedSize >= ZipLimits.Max32))
        {
            throw new InvalidOperationException(
                $"\"{normalized}\" grew past 4 GiB but was started without ZIP64. Pass an accurate size hint.");
        }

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
        foreach (var entry in _entries)
        {
            WriteCentralHeader(entry);
        }

        long directorySize = _output.Position - directoryStart;
        bool zip64End = _options.ForceZip64 ||
                        _entries.Count >= ZipLimits.Max16 ||
                        directoryStart >= ZipLimits.Max32 ||
                        directorySize >= ZipLimits.Max32;

        if (zip64End)
        {
            long zip64EndPosition = _output.Position;

            // ZIP64 end of central directory record (APPNOTE 4.3.14).
            Span<byte> record = stackalloc byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(record, ZipSignatures.Zip64EndOfCentralDirectory);
            BinaryPrimitives.WriteUInt64LittleEndian(record[4..], 44);
            BinaryPrimitives.WriteUInt16LittleEndian(record[12..], ZipLimits.VersionMadeBy);
            BinaryPrimitives.WriteUInt16LittleEndian(record[14..], ZipLimits.VersionZip64);
            BinaryPrimitives.WriteUInt32LittleEndian(record[16..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(record[20..], 0);
            BinaryPrimitives.WriteInt64LittleEndian(record[24..], _entries.Count);
            BinaryPrimitives.WriteInt64LittleEndian(record[32..], _entries.Count);
            BinaryPrimitives.WriteInt64LittleEndian(record[40..], directorySize);
            BinaryPrimitives.WriteInt64LittleEndian(record[48..], directoryStart);
            _output.Write(record);

            // ZIP64 end of central directory locator (APPNOTE 4.3.15).
            Span<byte> locator = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(locator, ZipSignatures.Zip64EndOfCentralDirectoryLocator);
            BinaryPrimitives.WriteUInt32LittleEndian(locator[4..], 0);
            BinaryPrimitives.WriteInt64LittleEndian(locator[8..], zip64EndPosition);
            BinaryPrimitives.WriteUInt32LittleEndian(locator[16..], 1);
            _output.Write(locator);
        }

        // End of central directory record (APPNOTE 4.3.16).
        byte[] comment = Encoding.ASCII.GetBytes(_options.Comment);
        Span<byte> eocd = stackalloc byte[22];
        ushort count16 = zip64End ? ZipLimits.Max16 : (ushort)_entries.Count;
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, ZipSignatures.EndOfCentralDirectory);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[4..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[8..], count16);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[10..], count16);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[12..], zip64End ? ZipLimits.Max32 : (uint)directorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[16..], zip64End ? ZipLimits.Max32 : (uint)directoryStart);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[20..], (ushort)comment.Length);
        _output.Write(eocd);
        _output.Write(comment);

        _output.SetLength(_output.Position);
        _output.Flush();
    }

    public void Dispose()
    {
        if (!_leaveOpen) _output.Dispose();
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

    private PendingEntry WriteLocalHeader(string name, ushort method, DateTimeOffset modified, bool zip64, uint attributes, out long dataStart)
    {
        bool ascii = name.All(c => c < 128);
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length > ZipLimits.Max16)
        {
            throw new ArgumentException("Entry name is longer than 65,535 bytes.", nameof(name));
        }

        var (dosDate, dosTime) = DosDateTime.FromDateTime(modified);
        var entry = new PendingEntry
        {
            NameBytes = nameBytes,
            Flags = ascii ? ZipFlags.None : ZipFlags.Utf8,
            Method = method,
            DosDate = dosDate,
            DosTime = dosTime,
            FileTime = modified.ToFileTime(),
            LocalHeaderOffset = _output.Position,
            ExternalAttributes = attributes,
            Zip64InLocal = zip64,
        };

        int extraLength = NtfsExtraSize + (zip64 ? Zip64LocalExtraSize : 0);
        Span<byte> header = stackalloc byte[LocalHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, ZipSignatures.LocalFileHeader);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], VersionNeeded(method, zip64));
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)entry.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], method);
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

        WriteNtfsExtra(entry.FileTime);

        dataStart = _output.Position;
        _entries.Add(entry);
        return entry;
    }

    private void WriteCentralHeader(PendingEntry entry)
    {
        bool bigUncompressed = _options.ForceZip64 || entry.UncompressedSize >= ZipLimits.Max32;
        bool bigCompressed = _options.ForceZip64 || entry.CompressedSize >= ZipLimits.Max32;
        bool bigOffset = _options.ForceZip64 || entry.LocalHeaderOffset >= ZipLimits.Max32;
        int zip64Fields = (bigUncompressed ? 1 : 0) + (bigCompressed ? 1 : 0) + (bigOffset ? 1 : 0);
        int zip64Length = zip64Fields > 0 ? 4 + 8 * zip64Fields : 0;
        bool zip64 = zip64Fields > 0 || entry.Zip64InLocal;

        Span<byte> header = stackalloc byte[46];
        BinaryPrimitives.WriteUInt32LittleEndian(header, ZipSignatures.CentralDirectoryHeader);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], ZipLimits.VersionMadeBy);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], VersionNeeded(entry.Method, zip64));
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], (ushort)entry.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], entry.Method);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], entry.DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], entry.DosDate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], entry.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], bigCompressed ? ZipLimits.Max32 : (uint)entry.CompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], bigUncompressed ? ZipLimits.Max32 : (uint)entry.UncompressedSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[28..], (ushort)entry.NameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[30..], (ushort)(zip64Length + NtfsExtraSize));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header[36..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[38..], entry.ExternalAttributes);
        BinaryPrimitives.WriteUInt32LittleEndian(header[42..], bigOffset ? ZipLimits.Max32 : (uint)entry.LocalHeaderOffset);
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
            if (bigOffset) { BinaryPrimitives.WriteInt64LittleEndian(z[p..], entry.LocalHeaderOffset); }
            _output.Write(z);
        }

        WriteNtfsExtra(entry.FileTime);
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

    private static ushort VersionNeeded(ushort method, bool zip64) =>
        zip64 ? ZipLimits.VersionZip64 : method == ZipMethod.Deflated ? ZipLimits.VersionDeflate : ZipLimits.VersionStored;

    /// <summary>Lets the stored path share the deflate code path without closing the archive stream.</summary>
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
