namespace DynaZip.Formats.Zip;

/// <summary>
/// Record signatures from PKWARE APPNOTE.TXT section 4.3. Values are little-endian
/// as they appear on disk ("PK" followed by two record-type bytes).
/// </summary>
public static class ZipSignatures
{
    /// <summary>Local file header (APPNOTE 4.3.7).</summary>
    public const uint LocalFileHeader = 0x04034B50;

    /// <summary>Data descriptor, optional signature (APPNOTE 4.3.9).</summary>
    public const uint DataDescriptor = 0x08074B50;

    /// <summary>Central directory file header (APPNOTE 4.3.12).</summary>
    public const uint CentralDirectoryHeader = 0x02014B50;

    /// <summary>ZIP64 end of central directory record (APPNOTE 4.3.14).</summary>
    public const uint Zip64EndOfCentralDirectory = 0x06064B50;

    /// <summary>ZIP64 end of central directory locator (APPNOTE 4.3.15).</summary>
    public const uint Zip64EndOfCentralDirectoryLocator = 0x07064B50;

    /// <summary>End of central directory record (APPNOTE 4.3.16).</summary>
    public const uint EndOfCentralDirectory = 0x06054B50;

    /// <summary>First four bytes of the first volume of a split archive (APPNOTE 8.5.3).</summary>
    public const uint SplitArchiveMarker = 0x08074B50;
}
