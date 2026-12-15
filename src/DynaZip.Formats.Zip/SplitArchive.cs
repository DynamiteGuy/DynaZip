using System.Globalization;
using System.Text.RegularExpressions;

namespace DynaZip.Formats.Zip;

/// <summary>Finds the files that make up a split archive.</summary>
public static partial class SplitArchive
{
    /// <summary>How the parts of an archive are laid out on disk.</summary>
    public enum Layout
    {
        /// <summary>One ordinary file.</summary>
        OneFile,

        /// <summary>PKWARE-style split set: name.z01, name.z02, …, name.zip. Each part is a "disk".</summary>
        Segmented,

        /// <summary>Plain byte split: name.zip.001, name.zip.002, … (as 7-Zip's -v switch makes).</summary>
        Numbered,
    }

    [GeneratedRegex(@"\.z(\d{2,})$", RegexOptions.IgnoreCase)]
    private static partial Regex SegmentSuffix();

    [GeneratedRegex(@"\.(\d{3})$")]
    private static partial Regex NumberedSuffix();

    /// <summary>
    /// Given any part of an archive, returns every part in order and the layout.
    /// Opening name.z03 or name.zip.002 finds the whole set.
    /// </summary>
    public static (IReadOnlyList<string> Parts, Layout Layout) Resolve(string path)
    {
        string full = Path.GetFullPath(path);

        var numbered = NumberedSuffix().Match(full);
        if (numbered.Success)
        {
            string stem = full[..numbered.Index];
            var parts = new List<string>();
            for (int n = 1; ; n++)
            {
                string part = $"{stem}.{n.ToString("000", CultureInfo.InvariantCulture)}";
                if (!File.Exists(part)) break;
                parts.Add(part);
            }

            if (parts.Count == 0) throw new FileNotFoundException("The first part (.001) of the archive is missing.", $"{stem}.001");
            return (parts, Layout.Numbered);
        }

        string zipPath = full;
        var segment = SegmentSuffix().Match(full);
        if (segment.Success) zipPath = full[..segment.Index] + ".zip";

        string basePath = Path.Combine(Path.GetDirectoryName(zipPath)!, Path.GetFileNameWithoutExtension(zipPath));
        string first = basePath + ".z01";
        if (!File.Exists(first)) return ([zipPath], Layout.OneFile);

        var segments = new List<string>();
        for (int n = 1; ; n++)
        {
            string part = $"{basePath}.z{n.ToString("00", CultureInfo.InvariantCulture)}";
            if (!File.Exists(part)) break;
            segments.Add(part);
        }

        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException("The last part (.zip) of the split archive is missing.", zipPath);
        }

        segments.Add(zipPath);
        return (segments, Layout.Segmented);
    }
}
