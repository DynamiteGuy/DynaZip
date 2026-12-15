using DynaZip.Core.Model;

namespace DynaZip.App.Logic.Archive;

/// <summary>
/// Folder view of an archive's flat entry list. Folders that only appear inside other names
/// ("docs/a.txt" without a "docs/" entry) are created, so every archive browses like a disk.
/// </summary>
public sealed class ArchiveTree
{
    private ArchiveTree(FolderNode root) => Root = root;

    public FolderNode Root { get; }

    public static ArchiveTree Build(IEnumerable<ArchiveEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var root = new FolderNode(string.Empty, string.Empty, parent: null);
        foreach (var entry in entries)
        {
            var segments = Split(entry.Name);
            if (segments.Count == 0) continue;

            var folder = root;
            int folderDepth = entry.IsDirectory ? segments.Count : segments.Count - 1;
            for (int i = 0; i < folderDepth; i++)
            {
                folder = folder.GetOrAddFolder(segments[i]);
            }

            if (entry.IsDirectory)
            {
                folder.DirectoryEntry ??= entry;
            }
            else
            {
                folder.AddFile(new FileNode(segments[^1], folder.Path + segments[^1], entry, folder));
            }
        }

        return new ArchiveTree(root);
    }

    /// <summary>Finds a folder by its path ("docs/sub/"), or null when it no longer exists.</summary>
    public FolderNode? FindFolder(string path)
    {
        var folder = Root;
        foreach (string segment in Split(path))
        {
            if (!folder.Folders.TryGetValue(segment, out var next)) return null;
            folder = next;
        }

        return folder;
    }

    /// <summary>Splits an entry name on '/' and '\', dropping empty and "." segments.</summary>
    internal static List<string> Split(string name) =>
        name.Split('/', '\\').Where(s => s.Length > 0 && s != ".").ToList();
}

/// <summary>A file or folder shown in the browser.</summary>
public abstract class TreeNode(string name, string path, FolderNode? parent)
{
    /// <summary>Display name: the last part of the path.</summary>
    public string Name { get; } = name;

    /// <summary>Path inside the archive using '/', ending in '/' for folders. Empty for the root.</summary>
    public string Path { get; } = path;

    public FolderNode? Parent { get; } = parent;

    public abstract long Size { get; }
    public abstract long PackedSize { get; }
    public abstract DateTimeOffset? LastModified { get; }
    public abstract bool IsEncrypted { get; }

    /// <summary>Every archive entry this node stands for: the file, or a folder and all it holds.</summary>
    public abstract IEnumerable<ArchiveEntry> Entries { get; }
}

public sealed class FileNode(string name, string path, ArchiveEntry entry, FolderNode parent) : TreeNode(name, path, parent)
{
    public ArchiveEntry Entry { get; } = entry;
    public override long Size => Entry.UncompressedSize;
    public override long PackedSize => Entry.CompressedSize;
    public override DateTimeOffset? LastModified => Entry.LastModified;
    public override bool IsEncrypted => Entry.IsEncrypted;
    public override IEnumerable<ArchiveEntry> Entries => [Entry];
}

public sealed class FolderNode : TreeNode
{
    private readonly Dictionary<string, FolderNode> _folders = new(StringComparer.Ordinal);
    private readonly List<FileNode> _files = [];
    private (long Size, long Packed, DateTimeOffset? Modified, bool Encrypted, int Files)? _totals;

    internal FolderNode(string name, string path, FolderNode? parent)
        : base(name, path, parent)
    {
    }

    public IReadOnlyDictionary<string, FolderNode> Folders => _folders;
    public IReadOnlyList<FileNode> Files => _files;

    /// <summary>The archive's own entry for this folder, when it has one.</summary>
    public ArchiveEntry? DirectoryEntry { get; internal set; }

    public override long Size => Totals.Size;
    public override long PackedSize => Totals.Packed;
    public override DateTimeOffset? LastModified => DirectoryEntry?.LastModified ?? Totals.Modified;
    public override bool IsEncrypted => Totals.Encrypted;

    /// <summary>Number of files in this folder and all folders under it.</summary>
    public int FileCount => Totals.Files;

    public IEnumerable<TreeNode> Children => _folders.Values.Cast<TreeNode>().Concat(_files);

    public override IEnumerable<ArchiveEntry> Entries
    {
        get
        {
            if (DirectoryEntry is not null) yield return DirectoryEntry;
            foreach (var file in _files) yield return file.Entry;
            foreach (var folder in _folders.Values)
            {
                foreach (var entry in folder.Entries) yield return entry;
            }
        }
    }

    /// <summary>Folders from the root down to this one, for a breadcrumb bar.</summary>
    public IReadOnlyList<FolderNode> Lineage
    {
        get
        {
            var list = new List<FolderNode>();
            for (var f = this; f is not null; f = f.Parent) list.Add(f);
            list.Reverse();
            return list;
        }
    }

    private (long Size, long Packed, DateTimeOffset? Modified, bool Encrypted, int Files) Totals => _totals ??= Compute();

    internal FolderNode GetOrAddFolder(string name)
    {
        if (!_folders.TryGetValue(name, out var folder))
        {
            folder = new FolderNode(name, Path + name + "/", this);
            _folders.Add(name, folder);
        }

        return folder;
    }

    internal void AddFile(FileNode file)
    {
        // Two entries with the same name: the later one wins, as when extracting.
        int existing = _files.FindIndex(f => string.Equals(f.Name, file.Name, StringComparison.Ordinal));
        if (existing >= 0) _files[existing] = file;
        else _files.Add(file);
    }

    private (long, long, DateTimeOffset?, bool, int) Compute()
    {
        long size = 0, packed = 0;
        DateTimeOffset? modified = null;
        bool encrypted = false;
        int files = 0;
        foreach (var child in Children)
        {
            size += child.Size;
            packed += child.PackedSize;
            encrypted |= child.IsEncrypted;
            files += child is FolderNode f ? f.FileCount : 1;
            if (child.LastModified is { } t && (modified is null || t > modified)) modified = t;
        }

        return (size, packed, modified, encrypted, files);
    }
}
