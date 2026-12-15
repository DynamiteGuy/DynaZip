using System.IO.Compression;
using System.Text;
using DynaZip.Core.Security;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class ZipUpdaterTests
{
    private static string MakeArchive(TempFolder temp, ZipWriterOptions? options = null)
    {
        string path = temp.Combine("test.zip");
        using var writer = ZipWriter.Create(path, options);
        writer.AddDirectory("docs", DateTimeOffset.Now);
        Add(writer, "docs/a.txt", "alpha");
        Add(writer, "docs/sub/b.txt", "bravo");
        Add(writer, "top.txt", "top");
        // A folder with no entry of its own.
        Add(writer, "implicit/c.txt", "charlie");
        writer.Finish();
        return path;
    }

    private static void Add(ZipWriter writer, string name, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        writer.AddFile(name, new MemoryStream(bytes), new DateTimeOffset(2024, 5, 6, 7, 8, 10, TimeSpan.Zero), CompressionLevel.Optimal, bytes.Length);
    }

    private static Dictionary<string, string> ReadAll(string path, string? password = null)
    {
        using var reader = ZipReader.Open(path);
        return reader.Entries.ToDictionary(
            e => e.Name,
            e => e.IsDirectory ? "<dir>" : Encoding.UTF8.GetString(TestData.ReadAll(reader.OpenEntry(e, password))));
    }

    [Fact]
    public void An_open_archive_does_not_block_other_programs()
    {
        // Another program (a backup or disc-burning tool) must be able to open the archive for
        // writing, move it and delete it while DynaZip is showing it.
        using var temp = new TempFolder();
        string path = MakeArchive(temp);
        string moved = temp.Combine("moved.zip");

        using var reader = ZipReader.Open(path);
        using (var other = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.True(other.Length > 0);
        }

        File.Move(path, moved);
        File.Delete(moved);
        Assert.False(File.Exists(moved));
    }

    [Fact]
    public void Deletes_files_and_whole_folders()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);

        var result = ZipUpdater.Update(path, new ZipUpdate { Delete = ["top.txt", "docs/", "implicit/"] });

        Assert.Equal(0, result.EntriesKept);
        Assert.Equal(5, result.EntriesRemoved);
        Assert.Empty(ReadAll(path));
    }

    [Fact]
    public void Renames_files_and_folders()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);

        ZipUpdater.Update(path, new ZipUpdate
        {
            Rename = new Dictionary<string, string> { ["top.txt"] = "renamed.txt", ["docs/"] = "papers/", ["implicit/"] = "explicit/" },
        });

        var entries = ReadAll(path);
        Assert.Equal(["explicit/c.txt", "papers/", "papers/a.txt", "papers/sub/b.txt", "renamed.txt"], entries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("bravo", entries["papers/sub/b.txt"]);
        Assert.Equal("top", entries["renamed.txt"]);
    }

    [Fact]
    public void Rename_onto_an_existing_name_is_refused_and_leaves_the_archive_alone()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);
        byte[] before = File.ReadAllBytes(path);

        Assert.Throws<InvalidOperationException>(() =>
            ZipUpdater.Update(path, new ZipUpdate { Rename = new Dictionary<string, string> { ["top.txt"] = "docs/a.txt" } }));

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".dynazip-update"));
    }

    [Fact]
    public void Adds_into_a_folder_and_replaces_same_named_entries()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);
        string newA = temp.WriteFile("disk/a.txt", Encoding.UTF8.GetBytes("new alpha"));
        string newD = temp.WriteFile("disk/d.txt", Encoding.UTF8.GetBytes("delta"));

        var result = ZipUpdater.Update(path, new ZipUpdate { Add = [newA, newD], AddPrefix = "docs" });

        Assert.Equal(2, result.FilesAdded);
        var entries = ReadAll(path);
        Assert.Equal("new alpha", entries["docs/a.txt"]);
        Assert.Equal("delta", entries["docs/d.txt"]);
        Assert.Equal("bravo", entries["docs/sub/b.txt"]);
        Assert.Equal(6, entries.Count);
    }

    [Fact]
    public void Encrypted_entries_are_copied_without_their_password()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp, new ZipWriterOptions { Encryption = EncryptionMethod.Aes256, Password = "old secret" });
        string plain = temp.WriteFile("disk/plain.txt", Encoding.UTF8.GetBytes("not secret"));

        ZipUpdater.Update(path, new ZipUpdate { Add = [plain], Rename = new Dictionary<string, string> { ["top.txt"] = "top2.txt" } });

        using var reader = ZipReader.Open(path);
        var top = reader.Entries.Single(e => e.Name == "top2.txt");
        Assert.True(top.IsEncrypted);
        Assert.Equal("AES-256", reader.GetEncryptionName(top));
        Assert.Equal("top", Encoding.UTF8.GetString(TestData.ReadAll(reader.OpenEntry(top, "old secret"))));
        Assert.Throws<ArchivePasswordException>(() => reader.OpenEntry(top, "wrong").ReadByte());

        var added = reader.Entries.Single(e => e.Name == "plain.txt");
        Assert.False(added.IsEncrypted);
        Assert.Equal("not secret", Encoding.UTF8.GetString(TestData.ReadAll(reader.OpenEntry(added))));
    }

    [Fact]
    public void New_files_can_be_encrypted_while_old_ones_stay_as_they_were()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);
        string secret = temp.WriteFile("disk/secret.txt", Encoding.UTF8.GetBytes("hidden"));

        ZipUpdater.Update(path, new ZipUpdate { Add = [secret], Encryption = EncryptionMethod.Aes128, Password = "pw" });

        using var reader = ZipReader.Open(path);
        Assert.True(reader.Entries.Single(e => e.Name == "secret.txt").IsEncrypted);
        Assert.False(reader.Entries.Single(e => e.Name == "top.txt").IsEncrypted);
    }

    [Theory]
    [InlineData("7zip-zipcrypto.zip")]
    [InlineData("7zip-zipcrypto-store.zip")]
    [InlineData("7zip-aes128.zip")]
    [InlineData("7zip-aes256.zip")]
    public void Entries_from_other_tools_survive_a_copy(string corpusFile)
    {
        using var temp = new TempFolder();
        string path = temp.Combine("copy.zip");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "corpus", corpusFile), path);
        var before = ReadAll(path, "dynazip");

        ZipUpdater.Update(path, new ZipUpdate { Rename = new Dictionary<string, string> { ["small.txt"] = "moved/small.txt" } });

        var after = ReadAll(path, "dynazip");
        Assert.Equal(before["lines.txt"], after["lines.txt"]);
        Assert.Equal(before["small.txt"], after["moved/small.txt"]);
    }

    [Fact]
    public void Cancelling_keeps_the_original()
    {
        using var temp = new TempFolder();
        string path = MakeArchive(temp);
        byte[] before = File.ReadAllBytes(path);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ZipUpdater.Update(path, new ZipUpdate { Delete = ["top.txt"] }, cancellationToken: cts.Token));

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".dynazip-update"));
    }

    [Fact]
    public void Split_archives_are_refused()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("split.zip");
        using (var writer = ZipWriter.CreateSplit(path, 64 * 1024))
        {
            var data = TestData.Random(200_000);
            writer.AddFile("big.bin", new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.NoCompression, data.Length);
            writer.Finish();
        }

        Assert.Throws<NotSupportedException>(() => ZipUpdater.Update(path, new ZipUpdate { Delete = ["big.bin"] }));
    }
}
