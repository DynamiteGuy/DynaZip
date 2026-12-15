using System.IO.Compression;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class SplitArchiveTests
{
    private const long Volume = 64 * 1024;

    private static IReadOnlyList<string> WriteSplit(string path, long volumeSize, ZipWriterOptions? options, params (string Name, byte[] Data)[] files)
    {
        using var writer = ZipWriter.CreateSplit(path, volumeSize, options);
        writer.AddDirectory("dir", DateTimeOffset.Now);
        foreach (var (name, data) in files)
        {
            writer.AddFile(name, new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.Optimal, data.Length);
        }

        writer.Finish();
        return writer.VolumePaths!;
    }

    [Fact]
    public void Split_set_has_the_expected_parts_and_reads_back()
    {
        using var temp = new TempFolder();
        var random = TestData.Random(300_000);
        var text = TestData.Text(10_000);
        string zip = temp.Combine("set.zip");
        var parts = WriteSplit(zip, Volume, null, ("dir/random.bin", random), ("text.txt", text));

        Assert.True(parts.Count >= 5);
        Assert.Equal(temp.Combine("set.z01"), parts[0]);
        Assert.Equal(zip, parts[^1]);
        Assert.All(parts, p => Assert.True(new FileInfo(p).Length <= Volume));
        Assert.Equal(0x08074B50u, BitConverter.ToUInt32(File.ReadAllBytes(parts[0]), 0));

        using var reader = ZipReader.Open(zip);
        Assert.Equal(random, TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
        Assert.Equal(text, TestData.ReadAll(reader.OpenEntry(reader.Entries[2])));
        Assert.True(ArchiveTester.Test(reader).Succeeded);
    }

    [Fact]
    public void Opening_any_part_finds_the_whole_set()
    {
        using var temp = new TempFolder();
        var data = TestData.Random(200_000);
        var parts = WriteSplit(temp.Combine("set.zip"), Volume, null, ("a.bin", data));

        using var reader = ZipReader.Open(parts[1]);
        Assert.Equal(data, TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
    }

    [Fact]
    public void Encrypted_split_set_round_trips()
    {
        using var temp = new TempFolder();
        var data = TestData.Random(250_000);
        string zip = temp.Combine("secret.zip");
        WriteSplit(zip, Volume, new ZipWriterOptions { Encryption = EncryptionMethod.Aes256, Password = "pw" }, ("a.bin", data));

        using var reader = ZipReader.Open(zip);
        Assert.Equal(data, TestData.ReadAll(reader.OpenEntry(reader.Entries[1], "pw")));
    }

    [Fact]
    public void Many_entries_spread_the_central_directory_across_parts()
    {
        using var temp = new TempFolder();
        var files = Enumerable.Range(0, 3000).Select(i => ($"files/file-number-{i:0000}.txt", new[] { (byte)i })).ToArray();
        string zip = temp.Combine("many.zip");
        var parts = WriteSplit(zip, Volume, null, files);
        Assert.True(parts.Count >= 3);

        using var reader = ZipReader.Open(zip);
        Assert.Equal(3001, reader.Entries.Count);
        Assert.True(ArchiveTester.Test(reader).Succeeded);
    }

    [Fact]
    public void Small_split_needs_one_part_and_uses_the_single_segment_marker()
    {
        using var temp = new TempFolder();
        string zip = temp.Combine("small.zip");
        var parts = WriteSplit(zip, Volume, null, ("a.txt", [1, 2, 3]));

        Assert.Single(parts);
        Assert.Equal(0x30304B50u, BitConverter.ToUInt32(File.ReadAllBytes(zip), 0));
        using var reader = ZipReader.Open(zip);
        Assert.Equal([1, 2, 3], TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
    }

    [Fact]
    public void Missing_middle_part_is_reported()
    {
        using var temp = new TempFolder();
        var parts = WriteSplit(temp.Combine("set.zip"), Volume, null, ("a.bin", TestData.Random(300_000)));
        File.Delete(parts[2]);

        // Parts after the gap are not found, so the set is incomplete.
        Assert.ThrowsAny<Exception>(() =>
        {
            using var reader = ZipReader.Open(temp.Combine("set.zip"));
            TestData.ReadAll(reader.OpenEntry(reader.Entries[1]));
        });
    }

    [Fact]
    public void Numbered_parts_are_joined()
    {
        using var temp = new TempFolder();
        string whole = temp.Combine("plain.zip");
        var data = TestData.Text(20_000);
        using (var writer = ZipWriter.Create(whole))
        {
            writer.AddFile("t.txt", new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.Optimal, data.Length);
            writer.Finish();
        }

        // Cut the archive into plain byte pieces, the way "7z -v" or file splitters do.
        var bytes = File.ReadAllBytes(whole);
        int piece = bytes.Length / 3 + 1;
        for (int i = 0; i * piece < bytes.Length; i++)
        {
            File.WriteAllBytes(temp.Combine($"cut.zip.{i + 1:000}"), bytes.Skip(i * piece).Take(piece).ToArray());
        }

        using var reader = ZipReader.Open(temp.Combine("cut.zip.001"));
        Assert.Equal(data, TestData.ReadAll(reader.OpenEntry(reader.Entries[0])));
    }

    [Fact]
    public void Failed_split_write_leaves_no_parts()
    {
        using var temp = new TempFolder();
        using (var writer = ZipWriter.CreateSplit(temp.Combine("x.zip"), Volume))
        {
            writer.AddFile("a.bin", new MemoryStream(TestData.Random(200_000)), DateTimeOffset.Now, CompressionLevel.Optimal, 200_000);
            // Disposed without Finish, as after an error.
        }

        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void Volume_size_must_be_at_least_64k()
    {
        using var temp = new TempFolder();
        Assert.Throws<ArgumentOutOfRangeException>(() => ZipWriter.CreateSplit(temp.Combine("x.zip"), 1000));
    }
}
