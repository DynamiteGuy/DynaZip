using System.IO.Compression;
using DynaZip.Core.Operations;
using DynaZip.Core.Safety;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class ArchiveOperationsTests
{
    [Fact]
    public void Folder_round_trips_through_create_and_extract()
    {
        using var temp = new TempFolder();
        var text = TestData.Text(3000);
        var random = TestData.Random(50_000);
        temp.WriteFile("src/a.txt", text);
        temp.WriteFile("src/sub/b.bin", random);
        temp.WriteFile("src/sub/deeper/c.txt", [1]);
        Directory.CreateDirectory(temp.Combine("src", "empty"));
        var stamp = new DateTime(2023, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(temp.Combine("src", "a.txt"), stamp);

        string zipPath = temp.Combine("out.zip");
        using (var writer = ZipWriter.Create(zipPath))
        {
            var created = ArchiveCreator.Create(writer, [temp.Combine("src")], new CreateOptions { ArchivePath = zipPath });
            Assert.Equal(3, created.FilesAdded);
            Assert.Equal(4, created.DirectoriesAdded);
            Assert.Empty(created.Issues);
        }

        using var reader = ZipReader.Open(zipPath);
        var result = ArchiveExtractor.Extract(reader, temp.Combine("out"));
        Assert.True(result.Succeeded, string.Join("; ", result.Issues));
        Assert.Equal(text, File.ReadAllBytes(temp.Combine("out", "src", "a.txt")));
        Assert.Equal(random, File.ReadAllBytes(temp.Combine("out", "src", "sub", "b.bin")));
        Assert.True(Directory.Exists(temp.Combine("out", "src", "empty")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(temp.Combine("out", "src", "a.txt")));
        Assert.Empty(Directory.GetFiles(temp.Combine("out"), "*.dynazip-partial", SearchOption.AllDirectories));
    }

    [Fact]
    public void Archive_is_not_added_to_itself()
    {
        using var temp = new TempFolder();
        temp.WriteFile("a.txt", [1]);
        string zipPath = temp.Combine("self.zip");
        using (var writer = ZipWriter.Create(zipPath))
        {
            ArchiveCreator.Create(writer, [temp.Path], new CreateOptions { ArchivePath = zipPath });
        }

        using var reader = ZipReader.Open(zipPath);
        Assert.DoesNotContain(reader.Entries, e => e.Name.EndsWith("self.zip", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/abs/evil.txt")]
    [InlineData("C:/evil.txt")]
    public void Zip_slip_entries_are_refused_and_nothing_escapes(string hostileName)
    {
        using var temp = new TempFolder();
        string zipPath = temp.Combine("slip.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using (var s = archive.CreateEntry(hostileName).Open()) s.Write([66]);
            using (var s = archive.CreateEntry("good.txt").Open()) s.Write([1]);
        }

        string destination = temp.Combine("dest", "inner");
        using var reader = ZipReader.Open(zipPath);
        var result = ArchiveExtractor.Extract(reader, destination);

        Assert.Equal(1, result.FilesWritten);
        Assert.Single(result.Issues);
        Assert.True(File.Exists(Path.Combine(destination, "good.txt")));
        Assert.Empty(Directory.GetFiles(temp.Path, "evil.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public void Existing_files_are_skipped_unless_overwrite_is_set()
    {
        using var temp = new TempFolder();
        string zipPath = temp.Combine("a.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        using (var s = archive.CreateEntry("note.txt").Open())
        {
            s.Write("new"u8);
        }

        temp.WriteFile("dest/note.txt", "old"u8.ToArray());
        using var reader = ZipReader.Open(zipPath);

        var skipped = ArchiveExtractor.Extract(reader, temp.Combine("dest"));
        Assert.Equal(0, skipped.FilesWritten);
        Assert.Equal("old", File.ReadAllText(temp.Combine("dest", "note.txt")));

        var replaced = ArchiveExtractor.Extract(reader, temp.Combine("dest"), new ExtractOptions { Overwrite = OverwriteMode.Overwrite });
        Assert.Equal(1, replaced.FilesWritten);
        Assert.Equal("new", File.ReadAllText(temp.Combine("dest", "note.txt")));
    }

    [Fact]
    public void Compression_ratio_limit_blocks_bombs()
    {
        using var temp = new TempFolder();
        string zipPath = temp.Combine("bomb.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        using (var s = archive.CreateEntry("zeros.bin", CompressionLevel.SmallestSize).Open())
        {
            s.Write(new byte[2_000_000]);
        }

        using var reader = ZipReader.Open(zipPath);
        var result = ArchiveExtractor.Extract(reader, temp.Combine("dest"), new ExtractOptions { Limits = new ExtractionLimits(50, long.MaxValue) });
        Assert.Equal(0, result.FilesWritten);
        Assert.Contains("zip bomb", result.Issues.Single().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Damaged_entry_leaves_no_partial_file()
    {
        using var temp = new TempFolder();
        using var stream = new MemoryStream();
        using (var writer = new ZipWriter(stream, leaveOpen: true))
        {
            var data = TestData.Text(1000);
            writer.AddFile("bad.txt", new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.NoCompression, data.Length);
            writer.Finish();
        }

        var bytes = stream.ToArray();
        bytes[300] ^= 0x55;
        using var reader = ZipReader.Open(new MemoryStream(bytes));
        var result = ArchiveExtractor.Extract(reader, temp.Combine("dest"));
        Assert.Equal(0, result.FilesWritten);
        Assert.Empty(Directory.GetFiles(temp.Combine("dest")));
    }
}
