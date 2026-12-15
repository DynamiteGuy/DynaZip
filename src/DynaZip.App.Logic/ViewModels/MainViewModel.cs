using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DynaZip.App.Logic.Archive;
using DynaZip.App.Logic.Formatting;
using DynaZip.App.Logic.Services;
using DynaZip.Core.Model;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;
using DynaZip.Formats.Zip;

namespace DynaZip.App.Logic.ViewModels;

/// <summary>
/// The main window: one open archive, browsed folder by folder, with every job (create, add,
/// extract, test, delete, rename) run off the UI thread with progress and cancel.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    public const string AppName = "DynaZip";
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    private readonly IUserInteraction _ui;
    private readonly string _tempRoot;
    private ZipReader? _reader;
    private ArchiveTree? _tree;
    private FolderNode? _folder;
    private string? _password;
    private CancellationTokenSource? _cts;
    private int _jobId;
    private IReadOnlyList<EntryItem> _selection = [];

    private string? _archivePath;
    private bool _isBusy;
    private string _busyText = string.Empty;
    private double _progressValue;
    private bool _isProgressIndeterminate;
    private string _progressDetails = string.Empty;
    private string _statusText = "Open an archive, or drop files here to make a new one.";
    private SortColumn _sortColumn = SortColumn.Name;
    private bool _sortAscending = true;

    public MainViewModel(IUserInteraction ui, string? tempRoot = null)
    {
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _tempRoot = tempRoot ?? Path.Combine(Path.GetTempPath(), AppName, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

        NewArchiveCommand = new AsyncRelayCommand(NewArchiveAsync, () => !IsBusy);
        OpenArchiveCommand = new AsyncRelayCommand(() => OpenArchiveAsync(), () => !IsBusy);
        CloseArchiveCommand = new RelayCommand(CloseArchive, () => HasArchive && !IsBusy);
        AddFilesCommand = new AsyncRelayCommand(AddFilesAsync, () => CanModify);
        AddFolderCommand = new AsyncRelayCommand(AddFolderAsync, () => CanModify);
        ExtractAllCommand = new AsyncRelayCommand(() => ExtractAsync(selectedOnly: false), () => HasArchive && !IsBusy);
        ExtractSelectedCommand = new AsyncRelayCommand(() => ExtractAsync(selectedOnly: true), () => HasArchive && !IsBusy && _selection.Count > 0);
        TestCommand = new AsyncRelayCommand(TestAsync, () => HasArchive && !IsBusy);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => CanModify && _selection.Count > 0);
        RenameCommand = new AsyncRelayCommand(RenameAsync, () => CanModify && _selection.Count == 1);
        UpCommand = new RelayCommand(GoUp, () => _folder?.Parent is not null && !IsBusy);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        SortCommand = new RelayCommand<SortColumn>(SortBy);
    }

    public IAsyncRelayCommand NewArchiveCommand { get; }
    public IAsyncRelayCommand OpenArchiveCommand { get; }
    public IRelayCommand CloseArchiveCommand { get; }
    public IAsyncRelayCommand AddFilesCommand { get; }
    public IAsyncRelayCommand AddFolderCommand { get; }
    public IAsyncRelayCommand ExtractAllCommand { get; }
    public IAsyncRelayCommand ExtractSelectedCommand { get; }
    public IAsyncRelayCommand TestCommand { get; }
    public IAsyncRelayCommand DeleteCommand { get; }
    public IAsyncRelayCommand RenameCommand { get; }
    public IRelayCommand UpCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand<SortColumn> SortCommand { get; }

    /// <summary>Rows of the folder being shown: folders first, then files.</summary>
    public ObservableCollection<EntryItem> Items { get; } = [];

    /// <summary>Archive name, then each folder down to the current one.</summary>
    public ObservableCollection<Crumb> Breadcrumbs { get; } = [];

    public string? ArchivePath
    {
        get => _archivePath;
        private set
        {
            if (SetProperty(ref _archivePath, value))
            {
                OnPropertyChanged(nameof(HasArchive));
                OnPropertyChanged(nameof(ShowWelcome));
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(ArchiveName));
            }
        }
    }

    public bool HasArchive => _archivePath is not null;

    /// <summary>True when no archive is open: show the drop target and the start buttons.</summary>
    public bool ShowWelcome => _archivePath is null;

    public string ArchiveName => _archivePath is null ? string.Empty : Path.GetFileName(_archivePath);

    public string Title => _archivePath is null ? AppName : $"{ArchiveName} - {AppName}";

    /// <summary>Split archives can be browsed and extracted, but not changed.</summary>
    public bool IsReadOnlyArchive => _reader?.IsSplit ?? false;

    public bool CanModify => HasArchive && !IsBusy && !IsReadOnlyArchive;

    /// <summary>Path of the folder being shown, like "docs/2026/". Empty at the top.</summary>
    public string CurrentPath => _folder?.Path ?? string.Empty;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                OnPropertyChanged(nameof(CanModify));
                RefreshCommands();
            }
        }
    }

    public bool IsIdle => !_isBusy;

    /// <summary>What the running job is doing, like "Extracting".</summary>
    public string BusyText
    {
        get => _busyText;
        private set => SetProperty(ref _busyText, value);
    }

    /// <summary>0 to 100.</summary>
    public double ProgressValue
    {
        get => _progressValue;
        private set => SetProperty(ref _progressValue, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetProperty(ref _isProgressIndeterminate, value);
    }

    /// <summary>"42% · 18.3 MB/s · 12 s left · photos/beach.jpg".</summary>
    public string ProgressDetails
    {
        get => _progressDetails;
        private set => SetProperty(ref _progressDetails, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public SortColumn SortColumn => _sortColumn;
    public bool SortAscending => _sortAscending;

    /// <summary>The view reports its selected rows here.</summary>
    public void UpdateSelection(IReadOnlyList<EntryItem> selection)
    {
        _selection = selection ?? [];
        RefreshCommands();
        UpdateStatus();
    }

    public IReadOnlyList<EntryItem> Selection => _selection;

    // ---------------------------------------------------------------- opening and browsing

    /// <summary>Opens an archive, asking for one when <paramref name="path"/> is null.</summary>
    public async Task OpenArchiveAsync(string? path = null)
    {
        path ??= await _ui.PickArchiveToOpenAsync();
        if (path is null) return;
        await GuardAsync("Could not open the archive", () => LoadAsync(path, string.Empty));
    }

    private async Task LoadAsync(string path, string folderPath)
    {
        string fullPath = Path.GetFullPath(path);
        bool sameArchive = string.Equals(fullPath, _archivePath, StringComparison.OrdinalIgnoreCase);
        CloseReader();

        var reader = await RunJobAsync("Opening", (_, _) => ZipReader.Open(fullPath), indeterminate: true);
        _reader = reader;
        _tree = ArchiveTree.Build(reader.Entries);
        if (!sameArchive) _password = null;
        ArchivePath = fullPath;
        OnPropertyChanged(nameof(IsReadOnlyArchive));
        OnPropertyChanged(nameof(CanModify));

        // Stay in the same folder after a change, or the nearest one that still exists.
        FolderNode? folder = null;
        for (string p = folderPath; folder is null; p = ParentPath(p))
        {
            folder = _tree.FindFolder(p);
            if (p.Length == 0) break;
        }

        ShowFolder(folder ?? _tree.Root);
    }

    public void CloseArchive()
    {
        CloseReader();
        _tree = null;
        _folder = null;
        _password = null;
        ArchivePath = null;
        Items.Clear();
        Breadcrumbs.Clear();
        _selection = [];
        OnPropertyChanged(nameof(IsReadOnlyArchive));
        OnPropertyChanged(nameof(CurrentPath));
        StatusText = "Open an archive, or drop files here to make a new one.";
        RefreshCommands();
    }

    /// <summary>Double-click or Enter: go into a folder, or open a file with its app.</summary>
    public async Task OpenItemAsync(EntryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Node is FolderNode folder)
        {
            ShowFolder(folder);
            return;
        }

        if (IsBusy || _reader is null) return;
        await GuardAsync("Could not open the file", async () =>
        {
            var paths = await ExtractToTempAsync([item], "Opening");
            if (paths.Count == 1) _ui.LaunchFile(paths[0]);
        });
    }

    /// <summary>Breadcrumb click.</summary>
    public void NavigateTo(Crumb crumb)
    {
        ArgumentNullException.ThrowIfNull(crumb);
        if (_tree?.FindFolder(crumb.Path) is { } folder) ShowFolder(folder);
    }

    private void GoUp()
    {
        if (_folder?.Parent is { } parent) ShowFolder(parent);
    }

    private void SortBy(SortColumn column)
    {
        if (_sortColumn == column) _sortAscending = !_sortAscending;
        else (_sortColumn, _sortAscending) = (column, column == SortColumn.Name || column == SortColumn.Type);
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortAscending));
        if (_folder is not null) ShowFolder(_folder);
    }

    private void ShowFolder(FolderNode folder)
    {
        _folder = folder;
        _selection = [];

        IEnumerable<TreeNode> folders = folder.Folders.Values;
        IEnumerable<TreeNode> files = folder.Files;
        var rows = Sort(folders).Concat(Sort(files)).Select(n => new EntryItem(n));
        Items.Clear();
        foreach (var row in rows) Items.Add(row);

        Breadcrumbs.Clear();
        foreach (var step in folder.Lineage)
        {
            Breadcrumbs.Add(new Crumb(step.Parent is null ? ArchiveName : step.Name, step.Path));
        }

        OnPropertyChanged(nameof(CurrentPath));
        RefreshCommands();
        UpdateStatus();
    }

    private IEnumerable<TreeNode> Sort(IEnumerable<TreeNode> nodes)
    {
        var byName = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
        IOrderedEnumerable<TreeNode> sorted = _sortColumn switch
        {
            SortColumn.Size => Order(nodes, n => n.Size),
            SortColumn.Packed => Order(nodes, n => n.PackedSize),
            SortColumn.Modified => Order(nodes, n => n.LastModified ?? DateTimeOffset.MinValue),
            SortColumn.Type => _sortAscending
                ? nodes.OrderBy(n => Path.GetExtension(n.Name), StringComparer.OrdinalIgnoreCase)
                : nodes.OrderByDescending(n => Path.GetExtension(n.Name), StringComparer.OrdinalIgnoreCase),
            _ => _sortAscending ? nodes.OrderBy(n => n.Name, byName) : nodes.OrderByDescending(n => n.Name, byName),
        };
        return sorted.ThenBy(n => n.Name, byName);
    }

    private IOrderedEnumerable<TreeNode> Order<TKey>(IEnumerable<TreeNode> nodes, Func<TreeNode, TKey> key) =>
        _sortAscending ? nodes.OrderBy(key) : nodes.OrderByDescending(key);

    private void UpdateStatus()
    {
        if (_tree is null || _folder is null) return;
        var culture = CultureInfo.CurrentCulture;
        if (_selection.Count > 0)
        {
            long selectedSize = _selection.Sum(i => i.Node.Size);
            StatusText = $"{_selection.Count.ToString("N0", culture)} selected · {SizeText.Format(selectedSize)}";
            return;
        }

        var root = _tree.Root;
        string files = root.FileCount == 1 ? "1 file" : $"{root.FileCount.ToString("N0", culture)} files";
        string text = $"{files} · {SizeText.Format(root.Size)}, packed to {SizeText.Format(root.PackedSize)}";
        if (root.Size > 0 && root.PackedSize < root.Size) text += $" ({SizeText.Saving(root.Size, root.PackedSize)} smaller)";
        if (root.IsEncrypted) text += " · Encrypted";
        if (IsReadOnlyArchive) text += " · Split archive (read only)";
        StatusText = text;
    }

    // ---------------------------------------------------------------- making and changing archives

    private async Task NewArchiveAsync()
    {
        string? target = await _ui.PickNewArchivePathAsync("New archive.zip");
        if (target is null) return;
        await GuardAsync("Could not make the archive", async () =>
        {
            await Task.Run(() =>
            {
                using var writer = ZipWriter.Create(target);
                writer.Finish();
            });
            await LoadAsync(target, string.Empty);
            StatusText = "New empty archive. Add files with Add, or drop them here.";
        });
    }

    /// <summary>Files dropped on the window: open a dropped archive, add to the open one, or make a new one.</summary>
    public async Task DropAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0 || IsBusy) return;

        if (!HasArchive)
        {
            if (paths.Count == 1 && File.Exists(paths[0]) && IsArchiveFile(paths[0]))
            {
                await OpenArchiveAsync(paths[0]);
            }
            else
            {
                await CreateFromAsync(paths);
            }

            return;
        }

        if (!CanModify)
        {
            await _ui.ShowMessageAsync("Can't add files", "Split archives can't be changed. Extract the files and make a new archive instead.");
            return;
        }

        await AddPathsAsync(paths);
    }

    /// <summary>Makes a new archive from files and folders, asking where to save it and how.</summary>
    public async Task CreateFromAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) return;

        string first = Path.TrimEndingDirectorySeparator(paths[0]);
        string suggested = paths.Count == 1
            ? Path.GetFileNameWithoutExtension(first) + ".zip"
            : (Path.GetFileName(Path.GetDirectoryName(first)) is { Length: > 0 } parent ? parent : "Archive") + ".zip";
        if (Directory.Exists(first) && paths.Count == 1) suggested = Path.GetFileName(first) + ".zip";

        string? target = await _ui.PickNewArchivePathAsync(suggested);
        if (target is null) return;
        var settings = await _ui.AskArchiveSettingsAsync("New archive", allowSplit: true);
        if (settings is null) return;
        await CreateArchiveAtAsync(paths, target, settings);
    }

    /// <summary>Makes an archive at <paramref name="target"/> without asking anything, then opens it.</summary>
    public async Task CreateArchiveAtAsync(IReadOnlyList<string> paths, string target, ArchiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        await GuardAsync("Could not make the archive", async () =>
        {
            CloseReader();
            var options = new ZipWriterOptions { Encryption = settings.Encryption, Password = settings.Password };
            CreateResult result;
            try
            {
                result = await RunJobAsync("Compressing", (progress, token) =>
                {
                    using var writer = settings.SplitSize is { } size
                        ? ZipWriter.CreateSplit(target, size, options)
                        : ZipWriter.Create(target, options);
                    return ArchiveCreator.Create(writer, paths, new CreateOptions { Level = settings.Level, ArchivePath = target }, progress, token);
                });
            }
            catch
            {
                // A half-written archive is useless; split parts clean themselves up.
                if (settings.SplitSize is null) TryDeleteFile(target);
                throw;
            }

            await LoadAsync(target, string.Empty);
            if (settings.Encryption != EncryptionMethod.None) _password = settings.Password;
            await ReportAsync("Archive made", $"Added {Count(result.FilesAdded, "file")} to {ArchiveName}.", result.Issues);
        });
    }

    private async Task AddFilesAsync()
    {
        var files = await _ui.PickFilesToAddAsync();
        if (files.Count > 0) await AddPathsAsync(files);
    }

    private async Task AddFolderAsync()
    {
        string? folder = await _ui.PickFolderToAddAsync();
        if (folder is not null) await AddPathsAsync([folder]);
    }

    /// <summary>Adds files and folders to the folder being shown. Same-named entries are replaced.</summary>
    public async Task AddPathsAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!CanModify || _archivePath is null || paths.Count == 0) return;

        string where = CurrentPath.Length == 0 ? ArchiveName : CurrentPath.TrimEnd('/');
        var settings = await _ui.AskArchiveSettingsAsync($"Add to {where}", allowSplit: false);
        if (settings is null) return;

        var update = new ZipUpdate
        {
            Add = paths,
            AddPrefix = CurrentPath,
            Level = settings.Level,
            Encryption = settings.Encryption,
            Password = settings.Password,
        };
        var result = await UpdateAsync("Adding", update);
        if (result is not null)
        {
            if (settings.Encryption != EncryptionMethod.None) _password ??= settings.Password;
            await ReportAsync("Files added", $"Added {Count(result.FilesAdded, "file")}.", result.Issues);
        }
    }

    private async Task DeleteAsync()
    {
        var selection = _selection.ToList();
        if (selection.Count == 0) return;

        string what = selection.Count == 1 ? $"\"{selection[0].Name}\"" : $"{selection.Count} items";
        bool confirmed = await _ui.ConfirmAsync("Delete from archive", $"Delete {what} from {ArchiveName}? This can't be undone.", "Delete");
        if (!confirmed) return;

        var names = selection.SelectMany(i => i.Node.Entries).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var result = await UpdateAsync("Deleting", new ZipUpdate { Delete = names });
        if (result is not null) StatusText = $"Deleted {what}.";
    }

    private async Task RenameAsync()
    {
        if (_selection.Count != 1 || _folder is null) return;
        var item = _selection[0];
        string? input = await _ui.AskNewNameAsync(item.Name);
        string newName = input?.Trim() ?? string.Empty;
        if (newName.Length == 0 || newName == item.Name) return;

        if (newName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || newName is "." or "..")
        {
            await _ui.ShowMessageAsync("Can't rename", "A name can't contain any of these characters: / \\ : * ? \" < > |");
            return;
        }

        bool taken = _folder.Children.Any(c => !ReferenceEquals(c, item.Node) && string.Equals(c.Name, newName, StringComparison.OrdinalIgnoreCase));
        if (taken)
        {
            await _ui.ShowMessageAsync("Can't rename", $"There is already an item named \"{newName}\" here.");
            return;
        }

        string oldPath = item.Path;
        string newPath = _folder.Path + newName + (item.IsFolder ? "/" : string.Empty);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in item.Node.Entries)
        {
            string normalized = string.Join('/', ArchiveTree.Split(entry.Name)) + (entry.IsDirectory ? "/" : string.Empty);
            renames[entry.Name] = item.IsFolder && normalized.StartsWith(oldPath, StringComparison.Ordinal)
                ? newPath + normalized[oldPath.Length..]
                : newPath;
        }

        var result = await UpdateAsync("Renaming", new ZipUpdate { Rename = renames });
        if (result is not null) StatusText = $"Renamed \"{item.Name}\" to \"{newName}\".";
    }

    /// <summary>Closes the archive, rewrites it, and opens it again in the same folder, even after a failure.</summary>
    private async Task<UpdateResult?> UpdateAsync(string verb, ZipUpdate update)
    {
        string path = _archivePath!;
        string folder = CurrentPath;
        UpdateResult? result = null;
        await GuardAsync($"{verb} failed", async () =>
        {
            CloseReader();
            try
            {
                result = await RunJobAsync(verb, (progress, token) => ZipUpdater.Update(path, update, progress, token));
            }
            finally
            {
                await LoadAsync(path, folder);
            }
        });
        return result;
    }

    // ---------------------------------------------------------------- started from Explorer

    /// <summary>Carries out what the app was started for: from the Explorer menu or a double-clicked archive.</summary>
    public async Task RunAsync(LaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        switch (request.Action)
        {
            case LaunchAction.Open:
                await OpenArchiveAsync(request.Paths[0]);
                break;
            case LaunchAction.Add:
                await CreateFromAsync(request.Paths);
                break;
            case LaunchAction.AddToZip:
                await CreateArchiveAtAsync(
                    request.Paths,
                    LaunchRequest.ZipNameFor(request.Paths),
                    new ArchiveSettings(System.IO.Compression.CompressionLevel.Optimal, EncryptionMethod.None, null, null));
                break;
            case LaunchAction.ExtractHere:
            case LaunchAction.ExtractToFolder:
                foreach (string archive in request.Paths.Where(p => File.Exists(p)))
                {
                    string folder = request.Action == LaunchAction.ExtractHere
                        ? Path.GetDirectoryName(Path.GetFullPath(archive))!
                        : LaunchRequest.ExtractFolderFor(archive);
                    if (!await ExtractArchiveAsync(archive, folder)) break;
                }

                break;
        }
    }

    /// <summary>
    /// Opens an archive and extracts all of it to <paramref name="folder"/>, keeping existing files.
    /// Returns false when it failed or the user cancelled.
    /// </summary>
    public async Task<bool> ExtractArchiveAsync(string archivePath, string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        bool done = false;
        await GuardAsync("Extract failed", async () =>
        {
            await LoadAsync(archivePath, string.Empty);
            var reader = _reader!;
            var (ok, password) = await EnsurePasswordAsync(reader.Entries);
            if (!ok) return;

            var options = new ExtractOptions { Overwrite = OverwriteMode.Skip, Password = password };
            var result = await RunJobAsync("Extracting", (progress, token) => ArchiveExtractor.Extract(reader, folder, options, progress, token));
            await ReportAsync("Extracted", $"Extracted {Count(result.FilesWritten, "file")} to {folder}.", result.Issues);
            done = true;
        });
        return done;
    }

    // ---------------------------------------------------------------- extracting and testing

    private async Task ExtractAsync(bool selectedOnly)
    {
        if (_reader is null || _tree is null || _archivePath is null) return;
        List<TreeNode> nodes = selectedOnly ? _selection.Select(i => i.Node).ToList() : [_tree.Root];
        if (nodes.Count == 0) return;

        string suggested = Path.Combine(Path.GetDirectoryName(_archivePath) ?? string.Empty, StripArchiveExtensions(ArchiveName));
        int count = selectedOnly ? nodes.Count : _tree.Root.FileCount;
        var settings = await _ui.AskExtractSettingsAsync(suggested, count);
        if (settings is null) return;

        await GuardAsync("Extract failed", async () =>
        {
            var entries = nodes.SelectMany(n => n.Entries).ToHashSet(ReferenceEqualityComparer.Instance);
            var (ok, password) = await EnsurePasswordAsync(entries.Cast<ArchiveEntry>());
            if (!ok) return;

            var options = new ExtractOptions
            {
                Overwrite = settings.Overwrite,
                Password = password,
                Filter = entries.Contains,
                EntryRoot = selectedOnly ? CurrentPath : string.Empty,
            };
            var reader = _reader;
            var result = await RunJobAsync("Extracting", (progress, token) => ArchiveExtractor.Extract(reader, settings.Folder, options, progress, token));
            await ReportAsync("Extracted", $"Extracted {Count(result.FilesWritten, "file")} to {settings.Folder}.", result.Issues);
            if (settings.OpenFolderWhenDone) _ui.OpenFolder(settings.Folder);
        });
    }

    /// <summary>
    /// Extracts rows to a private temp folder for dragging out to Explorer. Returns the extracted
    /// top-level files and folders, in the order given.
    /// </summary>
    public async Task<IReadOnlyList<string>> PrepareDragAsync(IReadOnlyList<EntryItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0 || IsBusy || _reader is null) return [];
        IReadOnlyList<string> paths = [];
        await GuardAsync("Could not extract for dragging", async () => paths = await ExtractToTempAsync(items, "Extracting"));
        return paths;
    }

    private async Task<IReadOnlyList<string>> ExtractToTempAsync(IReadOnlyList<EntryItem> items, string verb)
    {
        var entries = items.SelectMany(i => i.Node.Entries).ToHashSet(ReferenceEqualityComparer.Instance);
        var (ok, password) = await EnsurePasswordAsync(entries.Cast<ArchiveEntry>());
        if (!ok) return [];

        string folder = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N")[..8]);
        var options = new ExtractOptions
        {
            Overwrite = OverwriteMode.Overwrite,
            Password = password,
            Filter = entries.Contains,
            EntryRoot = CurrentPath,
        };
        var reader = _reader!;
        var result = await RunJobAsync(verb, (progress, token) => ArchiveExtractor.Extract(reader, folder, options, progress, token));
        if (result.Issues.Count > 0)
        {
            await ReportAsync("Some items could not be extracted", string.Empty, result.Issues);
        }

        return items.Select(i => Path.Combine(folder, i.Name)).Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
    }

    private async Task TestAsync()
    {
        if (_reader is null) return;
        await GuardAsync("Test failed", async () =>
        {
            var (ok, password) = await EnsurePasswordAsync(_reader.Entries);
            if (!ok) return;
            var reader = _reader;
            var result = await RunJobAsync("Testing", (progress, token) => ArchiveTester.Test(reader, password, progress, token));
            if (result.Succeeded)
            {
                await _ui.ShowMessageAsync("No problems found", $"All {Count(result.EntriesTested, "file")} in {ArchiveName} passed the check.");
            }
            else
            {
                await _ui.ShowIssuesAsync("Problems found", $"{Count(result.Issues.Count, "problem")} in {ArchiveName}.", result.Issues);
            }
        });
    }

    /// <summary>
    /// Gets a password that opens the first encrypted entry, asking again while it is wrong.
    /// Returns false when the user cancels. Archives without encryption need nothing.
    /// </summary>
    private async Task<(bool Ok, string? Password)> EnsurePasswordAsync(IEnumerable<ArchiveEntry> entries)
    {
        var reader = _reader;
        var probe = entries.FirstOrDefault(e => e.IsEncrypted && !e.IsDirectory);
        if (probe is null || reader is null) return (true, _password);

        if (_password is not null && await Task.Run(() => Works(reader, probe, _password))) return (true, _password);

        var prompt = _password is null ? PasswordPrompt.Needed : PasswordPrompt.WrongPassword;
        while (true)
        {
            string? candidate = await _ui.AskPasswordAsync(ArchiveName, prompt);
            if (candidate is null) return (false, null);
            if (await Task.Run(() => Works(reader, probe, candidate)))
            {
                _password = candidate;
                return (true, candidate);
            }

            prompt = PasswordPrompt.WrongPassword;
        }

        static bool Works(ZipReader reader, ArchiveEntry entry, string password)
        {
            try
            {
                // Opening checks the password verifier without reading the data.
                using var stream = reader.OpenEntry(entry, password);
                return true;
            }
            catch (ArchivePasswordException)
            {
                return false;
            }
        }
    }

    // ---------------------------------------------------------------- jobs

    private void Cancel() => _cts?.Cancel();

    private async Task<T> RunJobAsync<T>(string name, Func<IProgress<OperationProgress>, CancellationToken, T> work, bool indeterminate = false)
    {
        int job = ++_jobId;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        var tracker = new ProgressTracker();
        var lastUpdate = Stopwatch.StartNew();
        bool first = true;

        BusyText = name;
        ProgressValue = 0;
        ProgressDetails = string.Empty;
        IsProgressIndeterminate = indeterminate;
        IsBusy = true;

        var progress = new Progress<OperationProgress>(p =>
        {
            if (job != _jobId || !_isBusy) return;
            tracker.Report(p);
            bool done = p.BytesTotal > 0 && p.BytesProcessed >= p.BytesTotal;
            if (!first && !done && lastUpdate.Elapsed < ProgressInterval) return;
            first = false;
            lastUpdate.Restart();
            IsProgressIndeterminate = p.Fraction is null;
            ProgressValue = (p.Fraction ?? 0) * 100;
            string details = tracker.Describe();
            if (p.CurrentEntry is { Length: > 0 } entry) details = details.Length > 0 ? $"{details} · {entry}" : entry;
            ProgressDetails = details;
        });

        try
        {
            return await Task.Run(() => work(progress, cts.Token), cts.Token);
        }
        finally
        {
            _jobId++;
            _cts = null;
            IsBusy = false;
            BusyText = string.Empty;
            ProgressValue = 0;
            ProgressDetails = string.Empty;
            IsProgressIndeterminate = false;
        }
    }

    /// <summary>Runs a step and turns expected failures into a message instead of a crash.</summary>
    private async Task GuardAsync(string failureTitle, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException
                                       or InvalidOperationException or ArgumentException or ArchivePasswordException)
        {
            await _ui.ShowMessageAsync(failureTitle, ex.Message);
        }
    }

    private async Task ReportAsync(string title, string summary, IReadOnlyList<OperationIssue> issues)
    {
        if (issues.Count == 0)
        {
            if (summary.Length > 0) StatusText = summary;
            return;
        }

        string text = summary.Length > 0 ? $"{summary} {Count(issues.Count, "item")} had a problem." : $"{Count(issues.Count, "item")} had a problem.";
        await _ui.ShowIssuesAsync(title, text, issues);
    }

    private void RefreshCommands()
    {
        NewArchiveCommand.NotifyCanExecuteChanged();
        OpenArchiveCommand.NotifyCanExecuteChanged();
        CloseArchiveCommand.NotifyCanExecuteChanged();
        AddFilesCommand.NotifyCanExecuteChanged();
        AddFolderCommand.NotifyCanExecuteChanged();
        ExtractAllCommand.NotifyCanExecuteChanged();
        ExtractSelectedCommand.NotifyCanExecuteChanged();
        TestCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
        UpCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private void CloseReader()
    {
        _reader?.Dispose();
        _reader = null;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        CloseReader();
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file the user opened may still be in use; the OS temp cleanup gets it later.
        }
    }

    // ---------------------------------------------------------------- helpers

    public static bool IsArchiveFile(string path)
    {
        string extension = Path.GetExtension(path);
        return ZipFormat.Instance.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
               string.Equals(extension, ".001", StringComparison.Ordinal) ||
               (extension.Length == 4 && extension.StartsWith(".z", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(extension[2]) && char.IsAsciiDigit(extension[3]));
    }

    private static string StripArchiveExtensions(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        return string.Equals(Path.GetExtension(stem), ".zip", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(stem) : stem;
    }

    private static string ParentPath(string path)
    {
        string trimmed = path.TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');
        return slash < 0 ? string.Empty : trimmed[..(slash + 1)];
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n.ToString("N0", CultureInfo.CurrentCulture)} {noun}s";

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing more to do.
        }
    }
}
