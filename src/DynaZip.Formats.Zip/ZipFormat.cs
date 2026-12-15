using System.Buffers.Binary;
using DynaZip.Core.Archives;

namespace DynaZip.Formats.Zip;

/// <summary>The ZIP format provider.</summary>
public sealed class ZipFormat : IArchiveFormat
{
    public static ZipFormat Instance { get; } = new();

    public string Name => "ZIP";

    public IReadOnlyList<string> Extensions { get; } = [".zip", ".zipx", ".jar", ".docx", ".xlsx", ".pptx", ".epub", ".nupkg"];

    public bool CanWrite => true;

    public bool IsMatch(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4) return false;
        uint signature = BinaryPrimitives.ReadUInt32LittleEndian(header);
        return signature is ZipSignatures.LocalFileHeader or ZipSignatures.EndOfCentralDirectory or ZipSignatures.SplitArchiveMarker;
    }

    public IArchiveReader OpenReader(Stream archive, bool leaveOpen = false) => ZipReader.Open(archive, leaveOpen);

    public IArchiveWriter CreateWriter(Stream output, bool leaveOpen = false) => new ZipWriter(output, leaveOpen);
}
