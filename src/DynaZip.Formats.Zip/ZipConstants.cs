namespace DynaZip.Formats.Zip;

/// <summary>Compression method numbers (APPNOTE 4.4.5).</summary>
internal static class ZipMethod
{
    public const ushort Stored = 0;
    public const ushort Deflated = 8;
    public const ushort Deflate64 = 9;
    public const ushort BZip2 = 12;
    public const ushort Lzma = 14;
    public const ushort Zstandard = 93;
    public const ushort Xz = 95;
    /// <summary>WinZip AES marker (AE-x spec); the real method sits in the 0x9901 extra field.</summary>
    public const ushort Aes = 99;

    public static string Describe(ushort method) => method switch
    {
        Stored => "Store",
        Deflated => "Deflate",
        Deflate64 => "Deflate64",
        BZip2 => "BZip2",
        Lzma => "LZMA",
        Zstandard => "Zstandard",
        Xz => "XZ",
        Aes => "AES",
        _ => $"Method {method}",
    };
}

/// <summary>General purpose bit flags (APPNOTE 4.4.4).</summary>
[Flags]
internal enum ZipFlags : ushort
{
    None = 0,
    Encrypted = 1 << 0,
    DataDescriptor = 1 << 3,
    StrongEncryption = 1 << 6,
    Utf8 = 1 << 11,
}

/// <summary>Extra field header IDs (APPNOTE 4.5.2 and 4.6).</summary>
internal static class ZipExtraId
{
    public const ushort Zip64 = 0x0001;
    public const ushort Ntfs = 0x000A;
    public const ushort UnicodePath = 0x7075;
    public const ushort WinZipAes = 0x9901;
}

internal static class ZipLimits
{
    public const uint Max32 = 0xFFFFFFFF;
    public const ushort Max16 = 0xFFFF;

    /// <summary>
    /// Files at or above this size get a ZIP64 record in their local header. Deflate's worst-case
    /// growth on incompressible data is about 5 bytes per 16 KB block, so this leaves ample margin
    /// for the compressed size to stay under 4 GiB.
    /// </summary>
    public const long Zip64LocalThreshold = 0xFF000000;

    public const ushort VersionStored = 10;
    public const ushort VersionDeflate = 20;
    public const ushort VersionZip64 = 45;

    /// <summary>Spec version 6.3 in the low byte; host 0 (MS-DOS/Windows attributes) in the high byte.</summary>
    public const ushort VersionMadeBy = 63;
}
