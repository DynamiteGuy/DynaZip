using System.Buffers.Binary;
using System.IO.Compression;
using DynaZip.Core.Operations;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class ZipCorruptionTests
{
    private static byte[] MakeArchive(byte[] content, CompressionLevel level = CompressionLevel.Optimal, bool zip64 = false, bool encrypt = false)
    {
        using var stream = new MemoryStream();
        var options = new ZipWriterOptions
        {
            ForceZip64 = zip64,
            Encryption = encrypt ? DynaZip.Core.Security.EncryptionMethod.Aes256 : DynaZip.Core.Security.EncryptionMethod.None,
            Password = encrypt ? "pw" : null,
        };
        using (var writer = new ZipWriter(stream, leaveOpen: true, options))
        {
            writer.AddDirectory("dir", DateTimeOffset.Now);
            writer.AddFile("data.txt", new MemoryStream(content), DateTimeOffset.Now, level, content.Length);
            writer.Finish();
        }

        return stream.ToArray();
    }

    [Fact]
    public void Flipped_byte_in_data_is_caught_by_crc()
    {
        var bytes = MakeArchive(TestData.Text(2000), CompressionLevel.NoCompression);
        bytes[250] ^= 0xFF;

        using var reader = ZipReader.Open(new MemoryStream(bytes));
        var ex = Assert.Throws<InvalidDataException>(() => TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
        Assert.Contains("CRC", ex.Message, StringComparison.Ordinal);

        var result = ArchiveTester.Test(reader);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Entry_that_lies_about_its_size_is_stopped()
    {
        var content = new byte[100_000];
        var bytes = MakeArchive(content);

        // Shrink the declared uncompressed size in the central directory to 10 bytes.
        int central = LastIndexOf(bytes, [0x50, 0x4B, 0x01, 0x02]);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), 10);

        using var reader = ZipReader.Open(new MemoryStream(bytes));
        var ex = Assert.Throws<InvalidDataException>(() => TestData.ReadAll(reader.OpenEntry(reader.Entries[1])));
        Assert.Contains("more data than its declared size", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Truncated_archive_is_rejected()
    {
        var bytes = MakeArchive(TestData.Text(500));
        Assert.Throws<InvalidDataException>(() => ZipReader.Open(new MemoryStream(bytes[..^30])));
    }

    [Fact]
    public void Non_zip_file_is_rejected()
    {
        Assert.Throws<InvalidDataException>(() => ZipReader.Open(new MemoryStream(TestData.Random(4096))));
        Assert.Throws<InvalidDataException>(() => ZipReader.Open(new MemoryStream(new byte[5])));
    }

    [Fact]
    public void Hostile_entry_count_does_not_allocate_wildly()
    {
        var bytes = MakeArchive([1, 2, 3]);
        int eocd = LastIndexOf(bytes, [0x50, 0x4B, 0x05, 0x06]);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(eocd + 10), 60000);
        Assert.Throws<InvalidDataException>(() => ZipReader.Open(new MemoryStream(bytes)));
    }

    [Theory]
    [InlineData(false, CompressionLevel.Optimal, false)]
    [InlineData(true, CompressionLevel.Optimal, false)]
    [InlineData(false, CompressionLevel.NoCompression, false)]
    [InlineData(false, CompressionLevel.Optimal, true)]
    [InlineData(true, CompressionLevel.NoCompression, true)]
    public void Random_damage_never_crashes_the_reader(bool zip64, CompressionLevel level, bool encrypt)
    {
        // A fuzz pass: any failure must surface as InvalidDataException or NotSupportedException.
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("DYNAZIP_FUZZ_ROUNDS"), out int r) ? r : 5000;
        var original = MakeArchive(TestData.Text(300), level, zip64, encrypt);
        var random = new Random(1234);
        for (int round = 0; round < rounds; round++)
        {
            var bytes = (byte[])original.Clone();
            int flips = random.Next(1, 6);
            for (int i = 0; i < flips; i++) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);

            try
            {
                using var reader = ZipReader.Open(new MemoryStream(bytes));
                ArchiveTester.Test(reader, encrypt ? "pw" : null);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
            }
        }
    }

    private static int LastIndexOf(byte[] haystack, byte[] needle)
    {
        for (int i = haystack.Length - needle.Length; i >= 0; i--)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        }

        return -1;
    }
}
