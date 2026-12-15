using System.IO.Hashing;

namespace DynaZip.Formats.Zip.IO;

/// <summary>
/// Passes decompressed data through while computing its CRC-32. At the end of the data it checks
/// the CRC and length against the archive's records, and it refuses to return more bytes than the
/// archive declared, which stops decompression bombs that lie about their size.
/// </summary>
internal sealed class CrcVerifyingStream : Stream
{
    private readonly Stream _inner;
    private readonly uint _expectedCrc;
    private readonly long _expectedLength;
    private readonly string _entryName;
    private readonly bool _checkCrc;
    private readonly Stream? _drainAtEnd;
    private readonly Crc32 _crc = new();
    private long _read;
    private bool _verified;

    /// <param name="checkCrc">False for AES AE-2 entries, which store no CRC and rely on their HMAC instead.</param>
    /// <param name="drainAtEnd">
    /// A lower stream to read to its end once the data is complete. Decompressors can stop before
    /// their input is exhausted, and an AES stream only checks its authentication code at its end.
    /// </param>
    public CrcVerifyingStream(Stream inner, uint expectedCrc, long expectedLength, string entryName, bool checkCrc = true, Stream? drainAtEnd = null)
    {
        _inner = inner;
        _checkCrc = checkCrc;
        _drainAtEnd = drainAtEnd;
        _expectedCrc = expectedCrc;
        _expectedLength = expectedLength;
        _entryName = entryName;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _expectedLength;

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;

        int read = _inner.Read(buffer);
        if (read > 0)
        {
            _read += read;
            if (_read > _expectedLength)
            {
                throw new InvalidDataException(
                    $"\"{_entryName}\" holds more data than its declared size of {_expectedLength:N0} bytes.");
            }

            _crc.Append(buffer[..read]);
            return read;
        }

        Verify();
        return 0;
    }

    private void Verify()
    {
        if (_verified) return;
        _verified = true;

        if (_read != _expectedLength)
        {
            throw new InvalidDataException(
                $"\"{_entryName}\" is truncated: expected {_expectedLength:N0} bytes, found {_read:N0}.");
        }

        if (_drainAtEnd is not null)
        {
            Span<byte> sink = stackalloc byte[512];
            while (_drainAtEnd.Read(sink) > 0)
            {
            }
        }

        uint actual = _crc.GetCurrentHashAsUInt32();
        if (_checkCrc && actual != _expectedCrc)
        {
            throw new InvalidDataException(
                $"\"{_entryName}\" is damaged: CRC is {actual:X8}, expected {_expectedCrc:X8}.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
