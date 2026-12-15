using System.Buffers;

namespace DynaZip.Core.Safety;

/// <summary>
/// Turns an entry name from an untrusted archive into a path that is guaranteed to stay
/// inside the destination folder. Blocks "zip slip" (../ traversal), absolute and UNC paths,
/// drive letters, NTFS alternate data streams and reserved Windows device names.
/// </summary>
public static class SafeExtractPath
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly SearchValues<char> InvalidNameChars = SearchValues.Create("<>:\"|?*");

    /// <summary>
    /// Splits an archive entry name into safe path segments.
    /// Returns false, with a reason, when the name must not be extracted.
    /// </summary>
    public static bool TryGetSegments(string entryName, out IReadOnlyList<string> segments, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(entryName);
        segments = [];

        if (entryName.Length == 0) { reason = "Empty name."; return false; }
        if (entryName.Contains('\0')) { reason = "Name contains a NUL character."; return false; }

        // Archives from Windows tools sometimes use '\' even though APPNOTE requires '/'.
        string normalized = entryName.Replace('\\', '/');

        if (normalized.StartsWith('/')) { reason = "Absolute path."; return false; }
        if (normalized.Length >= 2 && normalized[1] == ':') { reason = "Drive-letter path."; return false; }

        var result = new List<string>();
        foreach (string raw in normalized.Split('/'))
        {
            if (raw.Length == 0 || raw == ".") continue;
            if (raw == "..") { reason = "Parent-folder traversal (..)."; return false; }

            if (raw.AsSpan().ContainsAny(InvalidNameChars) || raw.Any(c => c < 32))
            {
                reason = $"Invalid character in \"{raw}\".";
                return false;
            }

            // Windows silently drops trailing dots and spaces, which can make "..." or ".. " act like "..".
            string trimmed = raw.TrimEnd('.', ' ');
            if (trimmed.Length == 0) { reason = $"Name \"{raw}\" is only dots or spaces."; return false; }

            string stem = trimmed.Split('.')[0];
            if (ReservedNames.Contains(stem)) { reason = $"Reserved device name \"{raw}\"."; return false; }

            result.Add(trimmed);
        }

        if (result.Count == 0) { reason = "Name has no usable parts."; return false; }

        segments = result;
        reason = null;
        return true;
    }

    /// <summary>
    /// Resolves an entry name to a full path under <paramref name="destinationFolder"/>.
    /// Returns false when the entry would land outside it or is otherwise unsafe.
    /// </summary>
    public static bool TryResolve(string destinationFolder, string entryName, out string fullPath, out string? reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationFolder);
        fullPath = string.Empty;

        if (!TryGetSegments(entryName, out var segments, out reason)) return false;

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationFolder));
        string candidate = Path.GetFullPath(Path.Combine([root, .. segments]));

        // Belt and braces: the joined path must still sit under the root.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            reason = "Path resolves outside the destination folder.";
            return false;
        }

        fullPath = candidate;
        return true;
    }
}
