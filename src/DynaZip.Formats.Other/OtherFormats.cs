namespace DynaZip.Formats.Other;

/// <summary>
/// Placeholder for the adapter over SharpCompress and ZstdSharp (7z, RAR, TAR, GZ, BZ2, XZ, ZST).
/// Filled in during Phase 5 of the build plan.
/// </summary>
public static class OtherFormats
{
    /// <summary>Extensions planned for extract support.</summary>
    public static IReadOnlyList<string> PlannedExtensions { get; } =
        [".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst"];
}
