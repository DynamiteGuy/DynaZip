using DynaZip.Core.Model;

namespace DynaZip.Core;

/// <summary>A format provider that can recognise and read one family of archives.</summary>
public interface IArchiveFormat
{
    /// <summary>Short display name, such as "ZIP" or "7z".</summary>
    string Name { get; }

    /// <summary>File extensions this provider claims, lower case with a leading dot.</summary>
    IReadOnlyList<string> Extensions { get; }

    /// <summary>True when this provider can also create archives.</summary>
    bool CanWrite { get; }

    /// <summary>Checks the leading bytes of a stream to see whether this provider can read it.</summary>
    bool IsMatch(ReadOnlySpan<byte> header);

    /// <summary>Lists the entries in an archive without extracting them.</summary>
    IAsyncEnumerable<ArchiveEntry> ListAsync(Stream archive, string? password, CancellationToken cancellationToken);
}
