namespace DynaZip.Formats.Zip.IO;

/// <summary>
/// A writable, seekable stream that spreads its bytes over a set of split-archive volumes
/// (APPNOTE 8.5): name.z01, name.z02, … and finally name.zip. Earlier volumes stay open so the
/// ZIP writer can still patch headers it wrote there. Positions are global across all volumes.
/// </summary>
public sealed class SplitVolumeStream : Stream
{
    /// <summary>APPNOTE 8.5.5: each segment of a split archive must be at least 64 KiB.</summary>
    public const long MinimumVolumeSize = 64 * 1024;

    private readonly string _finalPath;
    private readonly string _basePath;
    private readonly long _volumeSize;
    private readonly List<Volume> _volumes = [];
    private long _position;
    private bool _completed;

    private sealed class Volume(string path, FileStream stream, long start)
    {
        public string Path { get; set; } = path;
        public FileStream Stream { get; } = stream;
        public long Start { get; } = start;
        public long End => Start + Stream.Length;
    }

    public SplitVolumeStream(string finalPath, long volumeSize)
    {
        if (volumeSize < MinimumVolumeSize)
        {
            throw new ArgumentOutOfRangeException(nameof(volumeSize), "Split volumes must be at least 64 KB.");
        }

        _finalPath = Path.GetFullPath(finalPath);
        _basePath = Path.Combine(Path.GetDirectoryName(_finalPath)!, Path.GetFileNameWithoutExtension(_finalPath));
        _volumeSize = volumeSize;
        AddVolume();
    }

    /// <summary>Number of volumes written so far.</summary>
    public int VolumeCount => _volumes.Count;

    /// <summary>Paths of the volumes, in order. After <see cref="Complete"/> the last one is the .zip file.</summary>
    public IReadOnlyList<string> VolumePaths => _volumes.Select(v => v.Path).ToList();

    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => !_completed;
    public override long Length => _volumes[^1].End;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Length);
            _position = value;
        }
    }

    /// <summary>Disk number (0-based) and disk-relative offset of a global position.</summary>
    public (uint Disk, long Offset) Locate(long position)
    {
        for (int i = _volumes.Count - 1; i >= 0; i--)
        {
            if (position >= _volumes[i].Start) return ((uint)i, position - _volumes[i].Start);
        }

        return (0, position);
    }

    /// <summary>
    /// Makes sure the next <paramref name="count"/> bytes land in one volume, starting a new volume
    /// if the current one is too full. ZIP headers must not be split across volumes.
    /// </summary>
    public void EnsureContiguous(int count)
    {
        if (count > _volumeSize) throw new InvalidOperationException("A ZIP record is larger than the split volume size.");
        var last = _volumes[^1];
        if (_position == last.End && last.Stream.Length + count > _volumeSize)
        {
            AddVolume();
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        while (!buffer.IsEmpty)
        {
            var (disk, local) = Locate(_position);
            var volume = _volumes[(int)disk];
            bool isLast = disk == _volumes.Count - 1;

            long room = isLast ? _volumeSize - local : volume.Stream.Length - local;
            if (room <= 0)
            {
                if (!isLast) throw new InvalidOperationException("A patch would run past the end of a finished volume.");
                AddVolume();
                continue;
            }

            int n = (int)Math.Min(room, buffer.Length);
            volume.Stream.Position = local;
            volume.Stream.Write(buffer[..n]);
            _position += n;
            buffer = buffer[n..];
        }
    }

    public override void SetLength(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        while (_volumes.Count > 1 && _volumes[^1].Start >= value && _volumes[^1].Start > 0)
        {
            var dropped = _volumes[^1];
            _volumes.RemoveAt(_volumes.Count - 1);
            dropped.Stream.Dispose();
            File.Delete(dropped.Path);
        }

        var last = _volumes[^1];
        last.Stream.SetLength(value - last.Start);
        if (_position > value) _position = value;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };
        return _position;
    }

    public override void Flush()
    {
        foreach (var volume in _volumes) volume.Stream.Flush();
    }

    /// <summary>Closes every volume and renames the last one to the final .zip name.</summary>
    public void Complete()
    {
        if (_completed) return;
        Flush();
        foreach (var volume in _volumes) volume.Stream.Dispose();
        File.Move(_volumes[^1].Path, _finalPath, overwrite: true);
        _volumes[^1].Path = _finalPath;
        _completed = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_completed)
        {
            // Never leave a half-written set behind.
            foreach (var volume in _volumes)
            {
                volume.Stream.Dispose();
                try { File.Delete(volume.Path); }
                catch (IOException) { }
            }

            _completed = true;
        }

        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void AddVolume()
    {
        int number = _volumes.Count + 1;
        string path = $"{_basePath}.z{number:00}";
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
        long start = _volumes.Count == 0 ? 0 : _volumes[^1].End;
        _volumes.Add(new Volume(path, stream, start));
    }
}
