namespace DynaZip.Core.Archives;

/// <summary>A format provider that can recognise, read and possibly create one family of archives.</summary>
public interface IArchiveFormat
{
    /// <summary>Short display name, such as "ZIP" or "7z".</summary>
    string Name { get; }

    /// <summary>File extensions this provider claims, lower case with a leading dot.</summary>
    IReadOnlyList<string> Extensions { get; }

    /// <summary>True when this provider can also create archives.</summary>
    bool CanWrite { get; }

    /// <summary>Checks the leading bytes of a file to see whether this provider can read it.</summary>
    bool IsMatch(ReadOnlySpan<byte> header);

    /// <summary>Opens an archive for reading. The stream must be seekable.</summary>
    IArchiveReader OpenReader(Stream archive, bool leaveOpen = false);

    /// <summary>Starts a new archive. The stream must be seekable and writable.</summary>
    IArchiveWriter CreateWriter(Stream output, bool leaveOpen = false);
}
