using System.IO.Compression;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;

namespace DynaZip.App.Logic.Services;

/// <summary>Choices for a new archive, or for files added to one.</summary>
/// <param name="SplitSize">Bytes per part for a split archive, or null for one file. Only for new archives.</param>
public sealed record ArchiveSettings(
    CompressionLevel Level,
    EncryptionMethod Encryption,
    string? Password,
    long? SplitSize);

/// <summary>Where and how to extract.</summary>
public sealed record ExtractSettings(string Folder, OverwriteMode Overwrite, bool OpenFolderWhenDone);

/// <summary>Why a password is being asked for.</summary>
public enum PasswordPrompt
{
    /// <summary>First time for this archive.</summary>
    Needed,

    /// <summary>The last one was wrong.</summary>
    WrongPassword,
}

/// <summary>
/// Everything the view models need from the screen: pickers, dialogs and the shell. The desktop
/// app shows real windows; tests answer with canned values.
/// </summary>
public interface IUserInteraction
{
    Task<string?> PickArchiveToOpenAsync();

    Task<IReadOnlyList<string>> PickFilesToAddAsync();

    Task<string?> PickFolderToAddAsync();

    /// <summary>Asks where to save a new archive. Returns the full path, or null.</summary>
    Task<string?> PickNewArchivePathAsync(string suggestedName);

    /// <summary>Compression, encryption and (for a new archive) split options. Null when cancelled.</summary>
    Task<ArchiveSettings?> AskArchiveSettingsAsync(string title, bool allowSplit);

    Task<ExtractSettings?> AskExtractSettingsAsync(string suggestedFolder, int itemCount);

    Task<string?> AskPasswordAsync(string archiveName, PasswordPrompt prompt);

    /// <summary>Asks for a new name. Returns it, or null when cancelled.</summary>
    Task<string?> AskNewNameAsync(string currentName);

    Task<bool> ConfirmAsync(string title, string message, string confirmLabel);

    Task ShowMessageAsync(string title, string message);

    /// <summary>Shows a job's result with the per-item problems it hit.</summary>
    Task ShowIssuesAsync(string title, string summary, IReadOnlyList<OperationIssue> issues);

    /// <summary>Opens a file with its default app.</summary>
    void LaunchFile(string path);

    /// <summary>Opens a folder in File Explorer.</summary>
    void OpenFolder(string path);
}
