using System.IO.Compression;
using DynaZip.Core.Model;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class ZipRoundTripTests
{
    private static readonly DateTimeOffset Stamp = new(2024, 6, 15, 14, 30, 22, TimeSpan.Zero);

    private static MemoryStream Write(Action<ZipWriter> build, ZipWriterOptions? options = null)
    {
        var stream = new MemoryStream();
        using (var writer = new ZipWriter(stream, leaveOpen: true, options))
        {
            build(writer);
            writer.Finish();
        }

        stream.Position = 0;
        return stream;
    }

    private static void AddBytes(ZipWriter writer, string name, byte[] data, CompressionLevel level = CompressionLevel.Optimal) =>
        writer.AddFile(name, new MemoryStream(data), Stamp, level, data.Length);

    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.SmallestSize)]
    [InlineData(CompressionLevel.NoCompression)]
    public void Own_writer_and_reader_round_trip(CompressionLevel level)
    {
        var text = TestData.Text(5000);
        var random = TestData.Random(200_000);
        using var zip = Write(w =>
        {
            w.AddDirectory("docs", Stamp);
            AddBytes(w, "docs/text.txt", text, level);
            AddBytes(w, "random.bin", random, level);
            AddBytes(w, "empty.txt", [], level);
        });

        using var reader = ZipReader.Open(zip);
        Assert.Equal(["docs/", "docs/text.txt", "random.bin", "empty.txt"], reader.Entries.Select(e => e.Name));
        Assert.True(reader.Entries[0].IsDirectory);
        Assert.Equal(text, TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
        Assert.Equal(random, TestData.ReadAll(reader.OpenEntry(reader.Entries[2])));
        Assert.Empty(TestData.ReadAll(reader.OpenEntry(reader.Entries[3])));
        Assert.All(reader.Entries, e => Assert.Equal(Stamp, e.LastModified));
    }

    [Fact]
    public void Text_compresses_and_random_data_falls_back_to_store()
    {
        var text = TestData.Text(5000);
        var random = TestData.Random(100_000);
        using var zip = Write(w =>
        {
            AddBytes(w, "text.txt", text);
            AddBytes(w, "random.bin", random);
        });

        using var reader = ZipReader.Open(zip);
        Assert.True(reader.Entries[0].CompressedSize < text.Length / 4);
        Assert.Equal("Deflate", reader.GetMethodName(reader.Entries[0]));
        Assert.Equal(random.Length, reader.Entries[1].CompressedSize);
        Assert.Equal("Store", reader.GetMethodName(reader.Entries[1]));
        Assert.Equal(random, TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
    }

    [Fact]
    public void Dotnet_reads_our_archives()
    {
        var text = TestData.Text(1000);
        using var zip = Write(w =>
        {
            w.AddDirectory("folder", Stamp);
            AddBytes(w, "folder/a.txt", text);
            AddBytes(w, "Grüße/naïve café.txt", [1, 2, 3]);
        });

        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        Assert.Equal(["folder/", "folder/a.txt", "Grüße/naïve café.txt"], archive.Entries.Select(e => e.FullName));
        using var entry = archive.GetEntry("folder/a.txt")!.Open();
        Assert.Equal(text, TestData.ReadAll(entry));
    }

    [Fact]
    public void We_read_dotnet_archives()
    {
        var text = TestData.Text(2000);
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var s = archive.CreateEntry("one/two.txt", CompressionLevel.Optimal).Open()) s.Write(text);
            using (var s = archive.CreateEntry("stored.bin", CompressionLevel.NoCompression).Open()) s.Write([9, 8, 7]);
            archive.CreateEntry("one/empty-folder/");
            using (var s = archive.CreateEntry("日本語.txt").Open()) s.Write([42]);
        }

        stream.Position = 0;
        using var reader = ZipReader.Open(stream);
        Assert.Equal(["one/two.txt", "stored.bin", "one/empty-folder/", "日本語.txt"], reader.Entries.Select(e => e.Name));
        Assert.Equal(text, TestData.ReadAll(reader.OpenEntry(reader.Entries[0])));
        Assert.Equal([9, 8, 7], TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
        Assert.True(reader.Entries[2].IsDirectory);
        Assert.Equal([42], TestData.ReadAll(reader.OpenEntry(reader.Entries[3])));
    }

    [Fact]
    public void Forced_zip64_is_readable_by_us_and_dotnet()
    {
        var text = TestData.Text(500);
        using var zip = Write(w =>
        {
            w.AddDirectory("d", Stamp);
            AddBytes(w, "d/a.txt", text);
            AddBytes(w, "b.bin", TestData.Random(1000));
        }, new ZipWriterOptions { ForceZip64 = true });

        using (var reader = ZipReader.Open(zip, leaveOpen: true))
        {
            Assert.Equal(3, reader.Entries.Count);
            Assert.Equal(text, TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
        }

        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        using var entry = archive.GetEntry("d/a.txt")!.Open();
        Assert.Equal(text, TestData.ReadAll(entry));
    }

    [Fact]
    public void More_than_65535_entries_uses_zip64_end_records()
    {
        const int count = 70_000;
        using var zip = Write(w =>
        {
            for (int i = 0; i < count; i++) AddBytes(w, $"f/{i}.txt", [(byte)i], CompressionLevel.NoCompression);
        });

        using (var reader = ZipReader.Open(zip, leaveOpen: true))
        {
            Assert.Equal(count, reader.Entries.Count);
            Assert.Equal([unchecked((byte)(count - 1))], TestData.ReadAll(reader.OpenEntry(reader.Entries[^1])));
        }

        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        Assert.Equal(count, archive.Entries.Count);
    }

    [Fact]
    public void Ascii_names_do_not_set_the_utf8_flag_but_unicode_names_do()
    {
        using var zip = Write(w =>
        {
            AddBytes(w, "plain.txt", [1]);
            AddBytes(w, "über.txt", [2]);
        });

        var bytes = zip.ToArray();
        // General purpose flags sit at offset 6 of each local header.
        Assert.Equal(0, bytes[6] | (bytes[7] << 8));
        int second = IndexOf(bytes, [0x50, 0x4B, 0x03, 0x04], 4);
        Assert.Equal(0x0800, bytes[second + 6] | (bytes[second + 7] << 8));
    }

    [Fact]
    public void Duplicate_names_are_rejected()
    {
        using var stream = new MemoryStream();
        using var writer = new ZipWriter(stream, leaveOpen: true);
        AddBytes(writer, "a.txt", [1]);
        Assert.Throws<ArgumentException>(() => AddBytes(writer, "A.TXT", [2]));
    }

    [Fact]
    public void Archive_comment_and_prepended_data_are_handled()
    {
        using var zip = Write(w => AddBytes(w, "a.txt", [1, 2, 3]), new ZipWriterOptions { Comment = "Made by DynaZip" });

        // Simulate a self-extractor stub in front of the archive: offsets are now off by the stub length.
        var withStub = new MemoryStream();
        withStub.Write(TestData.Random(5000));
        zip.CopyTo(withStub);
        withStub.Position = 0;

        using var reader = ZipReader.Open(withStub);
        Assert.Equal("Made by DynaZip", reader.Comment);
        Assert.Equal([1, 2, 3], TestData.ReadAll(reader.OpenEntry(reader.Entries[0])));
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        for (int i = start; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        }

        return -1;
    }
}
