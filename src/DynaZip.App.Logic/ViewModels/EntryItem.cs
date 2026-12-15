using DynaZip.App.Logic.Archive;
using Fmt = DynaZip.App.Logic.Formatting.SizeText;

namespace DynaZip.App.Logic.ViewModels;

/// <summary>One row in the archive browser.</summary>
public sealed partial class EntryItem(TreeNode node)
{
    public TreeNode Node { get; } = node;
    public string Name => Node.Name;
    public string Path => Node.Path;
    public bool IsFolder => Node is FolderNode;
    public bool IsEncrypted => Node.IsEncrypted;

    public string SizeText => Fmt.Format(Node.Size);
    public string PackedText => Fmt.Format(Node.PackedSize);
    public string SavingText => Fmt.Saving(Node.Size, Node.PackedSize);
    public string ModifiedText => Fmt.Date(Node.LastModified);

    /// <summary>"Folder", or the file type from its extension, like "TXT file".</summary>
    public string TypeText
    {
        get
        {
            if (IsFolder) return "Folder";
            string extension = System.IO.Path.GetExtension(Name);
            return extension.Length > 1 ? extension[1..].ToUpperInvariant() + " file" : "File";
        }
    }

    /// <summary>Segoe Fluent Icons glyph: folder or document.</summary>
    public string Glyph => IsFolder ? "" : "";

    /// <summary>Lock glyph for encrypted items, else empty.</summary>
    public string LockGlyph => IsEncrypted ? "" : string.Empty;

    public string AccessibleName => IsFolder
        ? $"{Name}, folder{(IsEncrypted ? ", encrypted" : "")}"
        : $"{Name}, {SizeText}{(IsEncrypted ? ", encrypted" : "")}";
}

/// <summary>One step of the breadcrumb bar.</summary>
public sealed record Crumb(string Name, string Path)
{
    public override string ToString() => Name;
}

/// <summary>Columns the browser can sort by.</summary>
public enum SortColumn
{
    Name,
    Size,
    Packed,
    Modified,
    Type,
}
