using System.Globalization;
using System.IO.Compression;
using System.Text;
using DynaZip.App.Logic.Archive;
using DynaZip.App.Logic.Formatting;
using DynaZip.App.Logic.Services;
using DynaZip.App.Logic.ViewModels;
using DynaZip.Core.Model;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class SizeTextTests
{
    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(1, "1 byte")]
    [InlineData(1023, "1,023 bytes")]
    [InlineData(1024, "1 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(10 * 1024 * 1024 + 300 * 1024, "10.3 MB")]
    [InlineData(123L * 1024 * 1024 * 1024, "123 GB")]
    public void Sizes_read_like_File_Explorer(long bytes, string expected) =>
        Assert.Equal(expected, SizeText.Format(bytes, CultureInfo.InvariantCulture));

    [Fact]
    public void Durations_and_savings()
    {
        Assert.Equal("5 s", SizeText.Duration(TimeSpan.FromSeconds(4.2)));
        Assert.Equal("3 min 20 s", SizeText.Duration(TimeSpan.FromSeconds(200)));
        Assert.Equal("1 h 5 min", SizeText.Duration(TimeSpan.FromMinutes(65)));
        Assert.Equal("75%", SizeText.Saving(400, 100));
        Assert.Equal("0%", SizeText.Saving(100, 120));
    }

    [Fact]
    public void Progress_tracker_works_out_speed_and_time_left()
    {
        var now = TimeSpan.Zero;
        var tracker = new ProgressTracker(() => now);
        tracker.Report(new OperationProgress("a", 0, 100_000_000, 0, 1));
        now = TimeSpan.FromSeconds(2);
        tracker.Report(new OperationProgress("a", 20_000_000, 100_000_000, 0, 1));

        Assert.Equal(10_000_000, tracker.BytesPerSecond, 3);
        Assert.Equal(TimeSpan.FromSeconds(8), tracker.TimeLeft);
        Assert.StartsWith("20% · ", tracker.Describe(), StringComparison.Ordinal);
        Assert.EndsWith("8 s left", tracker.Describe(), StringComparison.Ordinal);
    }
}

public class ArchiveTreeTests
{
    private static ArchiveEntry File(string name, long size = 10) => new(name, false, size, size / 2, DateTimeOffset.UnixEpoch, false, 0);
    private static ArchiveEntry Dir(string name) => new(name, true, 0, 0, DateTimeOffset.UnixEpoch, false, null);

    [Fact]
    public void Builds_folders_including_ones_without_entries()
    {
        var tree = ArchiveTree.Build([Dir("docs/"), File("docs/a.txt"), File("docs/sub/b.txt", 30), File(@"win\style\c.txt"), File("top.txt")]);

        Assert.Equal(["docs", "win"], tree.Root.Folders.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["top.txt"], tree.Root.Files.Select(f => f.Name));
        var docs = tree.FindFolder("docs/")!;
        Assert.NotNull(docs.DirectoryEntry);
        Assert.Equal(40, docs.Size);
        Assert.Equal(2, docs.FileCount);
        Assert.Equal(3, docs.Entries.Count());
        Assert.Equal("win/style/", tree.FindFolder("win/style")!.Path);
        Assert.Equal(["", "docs/", "docs/sub/"], tree.FindFolder("docs/sub/")!.Lineage.Select(f => f.Path));
        Assert.Null(tree.FindFolder("nope/"));
        Assert.Equal(4, tree.Root.FileCount);
    }
}

/// <summary>Answers the view model's questions from a script, the way a person would.</summary>
internal sealed class ScriptedUser : IUserInteraction
{
    public string? ArchiveToOpen { get; set; }
    public IReadOnlyList<string> FilesToAdd { get; set; } = [];
    public string? NewArchivePath { get; set; }
    public ArchiveSettings? Settings { get; set; } = new(CompressionLevel.Optimal, EncryptionMethod.None, null, null);
    public ExtractSettings? Extract { get; set; }
    public Queue<string?> Passwords { get; } = new();
    public List<PasswordPrompt> PasswordPrompts { get; } = [];
    public string? NewName { get; set; }
    public bool Confirm { get; set; } = true;
    public List<string> Messages { get; } = [];
    public List<OperationIssue> Issues { get; } = [];
    public List<string> Launched { get; } = [];

    public Task<string?> PickArchiveToOpenAsync() => Task.FromResult(ArchiveToOpen);
    public Task<IReadOnlyList<string>> PickFilesToAddAsync() => Task.FromResult(FilesToAdd);
    public Task<string?> PickFolderToAddAsync() => Task.FromResult<string?>(null);
    public Task<string?> PickNewArchivePathAsync(string suggestedName) => Task.FromResult(NewArchivePath);
    public Task<ArchiveSettings?> AskArchiveSettingsAsync(string title, bool allowSplit) => Task.FromResult(Settings);
    public Task<ExtractSettings?> AskExtractSettingsAsync(string suggestedFolder, int itemCount) => Task.FromResult(Extract);

    public Task<string?> AskPasswordAsync(string archiveName, PasswordPrompt prompt)
    {
        PasswordPrompts.Add(prompt);
        return Task.FromResult(Passwords.Count > 0 ? Passwords.Dequeue() : null);
    }

    public Task<string?> AskNewNameAsync(string currentName) => Task.FromResult(NewName);
    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel) => Task.FromResult(Confirm);

    public Task ShowMessageAsync(string title, string message)
    {
        Messages.Add($"{title}: {message}");
        return Task.CompletedTask;
    }

    public Task ShowIssuesAsync(string title, string summary, IReadOnlyList<OperationIssue> issues)
    {
        Messages.Add($"{title}: {summary}");
        Issues.AddRange(issues);
        return Task.CompletedTask;
    }

    public void LaunchFile(string path) => Launched.Add(path);
    public void OpenFolder(string path) { }
}

public class MainViewModelTests
{
    private static string MakeArchive(TempFolder temp, ZipWriterOptions? options = null)
    {
        string path = temp.Combine("photos.zip");
        using var writer = ZipWriter.Create(path, options);
        Add(writer, "readme.txt", "hello");
        Add(writer, "trip/day1.txt", "beach");
        Add(writer, "trip/day2/notes.txt", "mountain");
        writer.Finish();
        return path;
    }

    private static void Add(ZipWriter writer, string name, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        writer.AddFile(name, new MemoryStream(bytes), DateTimeOffset.Now, CompressionLevel.Optimal, bytes.Length);
    }

    private static MainViewModel NewViewModel(ScriptedUser user, TempFolder temp) => new(user, temp.Combine("app-temp"));

    [Fact]
    public async Task Opens_and_browses_folders()
    {
        using var temp = new TempFolder();
        var user = new ScriptedUser { ArchiveToOpen = MakeArchive(temp) };
        using var vm = NewViewModel(user, temp);

        await vm.OpenArchiveCommand.ExecuteAsync(null);

        Assert.True(vm.HasArchive);
        Assert.Equal("photos.zip - DynaZip", vm.Title);
        Assert.Equal(["trip", "readme.txt"], vm.Items.Select(i => i.Name));
        Assert.StartsWith("3 files", vm.StatusText, StringComparison.Ordinal);

        await vm.OpenItemAsync(vm.Items[0]);
        Assert.Equal("trip/", vm.CurrentPath);
        Assert.Equal(["photos.zip", "trip"], vm.Breadcrumbs.Select(c => c.Name));
        Assert.Equal(["day2", "day1.txt"], vm.Items.Select(i => i.Name));
        Assert.True(vm.UpCommand.CanExecute(null));

        vm.NavigateTo(vm.Breadcrumbs[0]);
        Assert.Equal(string.Empty, vm.CurrentPath);
        Assert.False(vm.UpCommand.CanExecute(null));
    }

    [Fact]
    public async Task Extracting_a_selection_is_relative_to_the_folder_shown()
    {
        using var temp = new TempFolder();
        string output = temp.Combine("out");
        var user = new ScriptedUser { ArchiveToOpen = MakeArchive(temp), Extract = new ExtractSettings(output, OverwriteMode.Skip, false) };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);
        await vm.OpenItemAsync(vm.Items.Single(i => i.Name == "trip"));

        vm.UpdateSelection([vm.Items.Single(i => i.Name == "day2")]);
        Assert.True(vm.ExtractSelectedCommand.CanExecute(null));
        await vm.ExtractSelectedCommand.ExecuteAsync(null);

        Assert.Equal("mountain", File.ReadAllText(Path.Combine(output, "day2", "notes.txt")));
        Assert.False(File.Exists(Path.Combine(output, "day1.txt")));
        Assert.Empty(user.Issues);
    }

    [Fact]
    public async Task Asks_again_after_a_wrong_password_and_remembers_the_right_one()
    {
        using var temp = new TempFolder();
        string output = temp.Combine("out");
        var user = new ScriptedUser
        {
            ArchiveToOpen = MakeArchive(temp, new ZipWriterOptions { Encryption = EncryptionMethod.Aes256, Password = "right" }),
            Extract = new ExtractSettings(output, OverwriteMode.Overwrite, false),
        };
        user.Passwords.Enqueue("wrong");
        user.Passwords.Enqueue("right");
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);
        Assert.Contains("Encrypted", vm.StatusText, StringComparison.Ordinal);

        await vm.ExtractAllCommand.ExecuteAsync(null);
        Assert.Equal([PasswordPrompt.Needed, PasswordPrompt.WrongPassword], user.PasswordPrompts);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(output, "readme.txt")));

        await vm.TestCommand.ExecuteAsync(null);
        Assert.Equal(2, user.PasswordPrompts.Count);
        Assert.Contains(user.Messages, m => m.StartsWith("No problems found", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancelling_the_password_prompt_extracts_nothing()
    {
        using var temp = new TempFolder();
        string output = temp.Combine("out");
        var user = new ScriptedUser
        {
            ArchiveToOpen = MakeArchive(temp, new ZipWriterOptions { Encryption = EncryptionMethod.Aes128, Password = "pw" }),
            Extract = new ExtractSettings(output, OverwriteMode.Overwrite, false),
        };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);

        await vm.ExtractAllCommand.ExecuteAsync(null);

        Assert.False(Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any());
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Adds_files_into_the_folder_shown_and_stays_there()
    {
        using var temp = new TempFolder();
        string newFile = temp.WriteFile("disk/day3.txt", Encoding.UTF8.GetBytes("forest"));
        var user = new ScriptedUser { ArchiveToOpen = MakeArchive(temp), FilesToAdd = [newFile] };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);
        await vm.OpenItemAsync(vm.Items.Single(i => i.Name == "trip"));

        await vm.AddFilesCommand.ExecuteAsync(null);

        Assert.Equal("trip/", vm.CurrentPath);
        Assert.Contains(vm.Items, i => i.Name == "day3.txt");
        using var reader = ZipReader.Open(user.ArchiveToOpen!);
        Assert.Contains(reader.Entries, e => e.Name == "trip/day3.txt");
    }

    [Fact]
    public async Task Deletes_and_renames_folders()
    {
        using var temp = new TempFolder();
        var user = new ScriptedUser { ArchiveToOpen = MakeArchive(temp), NewName = "holiday" };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);

        vm.UpdateSelection([vm.Items.Single(i => i.Name == "trip")]);
        await vm.RenameCommand.ExecuteAsync(null);
        Assert.Equal(["holiday", "readme.txt"], vm.Items.Select(i => i.Name));

        vm.UpdateSelection([vm.Items.Single(i => i.Name == "readme.txt")]);
        await vm.DeleteCommand.ExecuteAsync(null);
        Assert.Equal(["holiday"], vm.Items.Select(i => i.Name));

        using var reader = ZipReader.Open(user.ArchiveToOpen!);
        Assert.Equal(["holiday/day1.txt", "holiday/day2/notes.txt"], reader.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Rename_to_a_taken_name_is_refused()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);
        byte[] before = File.ReadAllBytes(path);
        var user = new ScriptedUser { ArchiveToOpen = path, NewName = "TRIP" };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);

        vm.UpdateSelection([vm.Items.Single(i => i.Name == "readme.txt")]);
        await vm.RenameCommand.ExecuteAsync(null);

        Assert.Single(user.Messages);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Dropping_files_with_nothing_open_makes_a_new_archive()
    {
        using var temp = new TempFolder();
        string a = temp.WriteFile("disk/a.txt", Encoding.UTF8.GetBytes("aaa"));
        string folder = Path.GetDirectoryName(temp.WriteFile("disk/folder/b.txt", Encoding.UTF8.GetBytes("bbb")))!;
        var user = new ScriptedUser
        {
            NewArchivePath = temp.Combine("new.zip"),
            Settings = new ArchiveSettings(CompressionLevel.SmallestSize, EncryptionMethod.Aes256, "secret", null),
        };
        using var vm = NewViewModel(user, temp);

        await vm.DropAsync([a, folder]);

        Assert.Equal("new.zip - DynaZip", vm.Title);
        Assert.Equal(["folder", "a.txt"], vm.Items.Select(i => i.Name));
        Assert.All(vm.Items, i => Assert.True(i.IsEncrypted));

        // The password used to make it is remembered for this session.
        await vm.TestCommand.ExecuteAsync(null);
        Assert.Empty(user.PasswordPrompts);
    }

    [Fact]
    public async Task Dropping_an_archive_with_nothing_open_opens_it()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);
        var user = new ScriptedUser();
        using var vm = NewViewModel(user, temp);

        await vm.DropAsync([path]);

        Assert.Equal(path, vm.ArchivePath);
    }

    [Fact]
    public async Task Opening_a_file_extracts_it_to_temp_and_launches_it()
    {
        using var temp = new TempFolder();
        var user = new ScriptedUser { ArchiveToOpen = MakeArchive(temp) };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);

        await vm.OpenItemAsync(vm.Items.Single(i => i.Name == "readme.txt"));

        string launched = Assert.Single(user.Launched);
        Assert.Equal("hello", File.ReadAllText(launched));
        Assert.StartsWith(temp.Combine("app-temp"), launched, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Drag_out_extracts_selected_items()
    {
        using var temp = new TempFolder();
        var user = new ScriptedUser { ArchiveToOpen = MakeArchive(temp) };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);

        var paths = await vm.PrepareDragAsync(vm.Items.ToList());

        Assert.Equal(2, paths.Count);
        Assert.True(Directory.Exists(paths[0]));
        Assert.Equal("mountain", File.ReadAllText(Path.Combine(paths[0], "day2", "notes.txt")));
    }

    [Fact]
    public async Task Split_archives_open_read_only()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("split.zip");
        using (var writer = ZipWriter.CreateSplit(path, 64 * 1024))
        {
            var data = TestData.Random(150_000);
            writer.AddFile("big.bin", new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.NoCompression, data.Length);
            writer.Finish();
        }

        var user = new ScriptedUser { ArchiveToOpen = path };
        using var vm = NewViewModel(user, temp);
        await vm.OpenArchiveCommand.ExecuteAsync(null);

        Assert.True(vm.IsReadOnlyArchive);
        Assert.False(vm.AddFilesCommand.CanExecute(null));
        Assert.True(vm.ExtractAllCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_damaged_file_shows_a_message_instead_of_crashing()
    {
        using var temp = new TempFolder();
        string path = temp.WriteFile("broken.zip", TestData.Random(5000));
        var user = new ScriptedUser { ArchiveToOpen = path };
        using var vm = NewViewModel(user, temp);

        await vm.OpenArchiveCommand.ExecuteAsync(null);

        Assert.False(vm.HasArchive);
        Assert.Single(user.Messages);
    }

    [Theory]
    [InlineData("a.zip", true)]
    [InlineData("a.ZIP", true)]
    [InlineData("a.z01", true)]
    [InlineData("a.zip.001", true)]
    [InlineData("a.txt", false)]
    public void Recognises_archive_files(string name, bool expected) => Assert.Equal(expected, MainViewModel.IsArchiveFile(name));
}
