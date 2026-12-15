namespace DynaZip.App.Logic.Services;

/// <summary>What the app was started to do.</summary>
public enum LaunchAction
{
    /// <summary>Just show the window.</summary>
    None,

    /// <summary>Open an archive.</summary>
    Open,

    /// <summary>Make a new archive from files, asking where and how.</summary>
    Add,

    /// <summary>Make "name.zip" next to the files with default settings, no questions.</summary>
    AddToZip,

    /// <summary>Extract archives into the folder they are in.</summary>
    ExtractHere,

    /// <summary>Extract each archive into a folder named after it.</summary>
    ExtractToFolder,
}

/// <summary>
/// The command line the Explorer menu and file associations start DynaZip with:
/// <c>DynaZip.exe [verb] [--list file] [paths…]</c>. Verbs: <c>open</c> (the default),
/// <c>add</c>, <c>add-to-zip</c>, <c>extract-here</c>, <c>extract-to</c>. A list file holds one
/// path per line, for selections too long for a command line, and is deleted once read.
/// </summary>
public sealed record LaunchRequest(LaunchAction Action, IReadOnlyList<string> Paths)
{
    public static LaunchRequest None { get; } = new(LaunchAction.None, []);

    public static LaunchRequest Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count == 0) return None;

        int i = 0;
        var action = args[0].ToLowerInvariant() switch
        {
            "open" => LaunchAction.Open,
            "add" => LaunchAction.Add,
            "add-to-zip" => LaunchAction.AddToZip,
            "extract-here" => LaunchAction.ExtractHere,
            "extract-to" => LaunchAction.ExtractToFolder,
            _ => (LaunchAction?)null,
        };
        if (action is not null) i = 1;

        var paths = new List<string>();
        for (; i < args.Count; i++)
        {
            if (args[i] == "--list" && i + 1 < args.Count)
            {
                paths.AddRange(ReadList(args[++i]));
            }
            else if (args[i].Length > 0)
            {
                paths.Add(args[i]);
            }
        }

        paths = paths.Where(p => File.Exists(p) || Directory.Exists(p)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count == 0) return None;
        return new LaunchRequest(action ?? LaunchAction.Open, paths);
    }

    private static List<string> ReadList(string listFile)
    {
        try
        {
            var lines = File.ReadAllLines(listFile).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            File.Delete(listFile);
            return lines;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Where "Add to name.zip" saves: next to the first item, named after it (one item) or after
    /// the folder holding them (several), never over an existing file.
    /// </summary>
    public static string ZipNameFor(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string first = Path.TrimEndingDirectorySeparator(paths[0]);
        string folder = Path.GetDirectoryName(first) ?? first;
        string stem = paths.Count == 1
            ? (Directory.Exists(first) ? Path.GetFileName(first) : Path.GetFileNameWithoutExtension(first))
            : Path.GetFileName(folder);
        if (string.IsNullOrEmpty(stem)) stem = "Archive";

        string candidate = Path.Combine(folder, stem + ".zip");
        for (int n = 2; File.Exists(candidate) || Directory.Exists(candidate); n++)
        {
            candidate = Path.Combine(folder, $"{stem} ({n}).zip");
        }

        return candidate;
    }

    /// <summary>"Extract to" folder: the archive's name without .zip (and without .zip.001 or .z01).</summary>
    public static string ExtractFolderFor(string archivePath)
    {
        ArgumentNullException.ThrowIfNull(archivePath);
        string folder = Path.GetDirectoryName(Path.GetFullPath(archivePath)) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(archivePath);
        if (stem.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        return Path.Combine(folder, stem.Length > 0 ? stem : "Extracted");
    }
}
