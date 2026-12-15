namespace DynaZip.Formats.Zip.IO;

/// <summary>A read-only, seekable view of several files laid end to end, used for split archives.</summary>
internal sealed class ConcatenatedReadStream : Stream
{
    private readonly FileStream[] _parts;
    private readonly long[] _starts;
    private readonly long _length;
    private long _position;

    public ConcatenatedReadStream(IReadOnlyList<string> paths)
    {
        _parts = new FileStream[paths.Count];
        _starts = new long[paths.Count];
        long start = 0;
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                _parts[i] = new FileStream(paths[i], FileMode.Open, FileAccess.Read, ZipReader.ShareAll, 1 << 16, FileOptions.RandomAccess);
                _starts[i] = start;
                start += _parts[i].Length;
            }
        }
        catch
        {
            foreach (var part in _parts) part?.Dispose();
            throw;
        }

        _length = start;
    }

    /// <summary>Where each file begins in the combined stream.</summary>
    public IReadOnlyList<long> Starts => _starts;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int total = 0;
        while (!buffer.IsEmpty && _position < _length)
        {
            int index = Array.BinarySearch(_starts, _position);
            if (index < 0) index = ~index - 1;
            while (index < _parts.Length - 1 && _starts[index + 1] <= _position) index++;

            var part = _parts[index];
            part.Position = _position - _starts[index];
            int n = part.Read(buffer);
            if (n == 0) break;
            _position += n;
            total += n;
            buffer = buffer[n..];
        }

        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _length + offset,
        };
        return _position;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var part in _parts) part.Dispose();
        }

        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
