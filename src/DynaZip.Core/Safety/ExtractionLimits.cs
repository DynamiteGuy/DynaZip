namespace DynaZip.Core.Safety;

/// <summary>Caps that stop decompression bombs from filling the disk.</summary>
/// <param name="MaxCompressionRatio">Largest allowed uncompressed-to-compressed ratio per entry.</param>
/// <param name="MaxTotalBytes">Largest total number of bytes one extract job may write.</param>
public sealed record ExtractionLimits(double MaxCompressionRatio, long MaxTotalBytes)
{
    /// <summary>Defaults: 1000:1 per entry and 1 TiB per job. Real archives rarely pass 100:1.</summary>
    public static ExtractionLimits Default { get; } = new(1000, 1L << 40);

    /// <summary>Returns true when an entry's sizes are within the ratio cap.</summary>
    public bool IsRatioAllowed(long uncompressedSize, long compressedSize)
    {
        if (uncompressedSize <= 0) return true;
        if (compressedSize <= 0) return uncompressedSize <= 1024;
        return (double)uncompressedSize / compressedSize <= MaxCompressionRatio;
    }
}
