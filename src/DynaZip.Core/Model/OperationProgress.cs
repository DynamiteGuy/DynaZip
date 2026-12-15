namespace DynaZip.Core.Model;

/// <summary>Progress report for a long-running archive job.</summary>
public readonly record struct OperationProgress(
    string? CurrentEntry,
    long BytesProcessed,
    long BytesTotal,
    int EntriesProcessed,
    int EntriesTotal)
{
    /// <summary>Fraction complete in the range 0 to 1, or null when the total is unknown.</summary>
    public double? Fraction => BytesTotal > 0 ? Math.Clamp((double)BytesProcessed / BytesTotal, 0, 1) : null;
}
