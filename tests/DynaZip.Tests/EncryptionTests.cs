using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class EncryptionTests
{
    private const string Password = "correct horse battery staple";

    private static MemoryStream WriteEncrypted(EncryptionMethod method, string password, params (string Name, byte[] Data)[] files)
    {
        var stream = new MemoryStream();
        using (var writer = new ZipWriter(stream, leaveOpen: true, new ZipWriterOptions { Encryption = method, Password = password }))
        {
            writer.AddDirectory("folder", DateTimeOffset.Now);
            foreach (var (name, data) in files)
            {
                writer.AddFile(name, new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.Optimal, data.Length);
            }

            writer.Finish();
        }

        stream.Position = 0;
        return stream;
    }

    [Theory]
    [InlineData(EncryptionMethod.Aes128)]
    [InlineData(EncryptionMethod.Aes192)]
    [InlineData(EncryptionMethod.Aes256)]
    public void Aes_round_trips(EncryptionMethod method)
    {
        var text = TestData.Text(3000);
        var random = TestData.Random(70_000);
        using var zip = WriteEncrypted(method, Password, ("folder/text.txt", text), ("random.bin", random), ("empty.txt", []));

        using var reader = ZipReader.Open(zip);
        Assert.False(reader.Entries[0].IsEncrypted);
        Assert.All(reader.Entries.Skip(1), e => Assert.True(e.IsEncrypted));
        Assert.Equal($"AES-{method.ToString()[3..]}", reader.GetEncryptionName(reader.Entries[1]));
        Assert.Equal(text, TestData.ReadAll(reader.OpenEntry(reader.Entries[1], Password)));
        Assert.Equal(random, TestData.ReadAll(reader.OpenEntry(reader.Entries[2], Password)));
        Assert.Empty(TestData.ReadAll(reader.OpenEntry(reader.Entries[3], Password)));
        Assert.True(reader.Entries[1].CompressedSize < text.Length / 3, "Text should still compress under encryption.");
        Assert.Equal("Store", reader.GetMethodName(reader.Entries[2]));
    }

    [Fact]
    public void Ae2_entries_store_no_crc()
    {
        using var zip = WriteEncrypted(EncryptionMethod.Aes256, Password, ("a.txt", TestData.Text(100)));
        using var reader = ZipReader.Open(zip);
        Assert.Equal(0u, reader.Entries[1].Crc32);
    }

    [Fact]
    public void Missing_and_wrong_passwords_are_reported_as_such()
    {
        using var zip = WriteEncrypted(EncryptionMethod.Aes256, Password, ("a.txt", TestData.Text(100)));
        using var reader = ZipReader.Open(zip);

        var missing = Assert.Throws<ArchivePasswordException>(() => reader.OpenEntry(reader.Entries[1]));
        Assert.Equal(PasswordProblem.Required, missing.Problem);

        var wrong = Assert.Throws<ArchivePasswordException>(() => reader.OpenEntry(reader.Entries[1], "not it"));
        Assert.Equal(PasswordProblem.Incorrect, wrong.Problem);
    }

    [Fact]
    public void Tampered_ciphertext_fails_authentication()
    {
        using var zip = WriteEncrypted(EncryptionMethod.Aes256, Password, ("a.txt", TestData.Text(2000)));
        var bytes = zip.ToArray();
        int local = IndexOf(bytes, "PK\u0003\u0004"u8.ToArray(), 4);
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(local + 26));
        int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(local + 28));
        int data = local + 30 + nameLength + extraLength;
        bytes[data + 16 + 2 + 40] ^= 0x01; // past the salt and verifier, inside the ciphertext

        using var reader = ZipReader.Open(new MemoryStream(bytes));
        var ex = Assert.ThrowsAny<InvalidDataException>(() => TestData.ReadAll(reader.OpenEntry(reader.Entries[1], Password)));

        // The flipped bit usually breaks Deflate first; either way the entry is rejected. With
        // Store there is no decompressor in the way, so the HMAC must catch it.
        Assert.False(string.IsNullOrEmpty(ex.Message));
    }

    [Fact]
    public void Tampered_stored_ciphertext_fails_authentication()
    {
        var stream = new MemoryStream();
        using (var writer = new ZipWriter(stream, leaveOpen: true, new ZipWriterOptions { Encryption = EncryptionMethod.Aes256, Password = Password }))
        {
            var data = TestData.Text(500);
            writer.AddFile("a.txt", new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.NoCompression, data.Length);
            writer.Finish();
        }

        var bytes = stream.ToArray();
        int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(28));
        int data0 = 30 + "a.txt".Length + extraLength;
        bytes[data0 + 16 + 2 + 100] ^= 0x01;

        using var reader = ZipReader.Open(new MemoryStream(bytes));
        var ex = Assert.Throws<InvalidDataException>(() => TestData.ReadAll(reader.OpenEntry(reader.Entries[0], Password)));
        Assert.Contains("authentication", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_entry_gets_its_own_salt()
    {
        var same = TestData.Text(50);
        using var zip = WriteEncrypted(EncryptionMethod.Aes256, Password, ("a.txt", same), ("b.txt", same));
        var bytes = zip.ToArray();
        int first = IndexOf(bytes, "PK\u0003\u0004"u8.ToArray(), 4);
        int second = IndexOf(bytes, "PK\u0003\u0004"u8.ToArray(), first + 4);
        byte[] SaltAt(int header) => bytes.AsSpan(header + 30 + 5 + BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(header + 28)), 16).ToArray();
        Assert.NotEqual(SaltAt(first), SaltAt(second));
    }

    [Fact]
    public void Extractor_reports_wrong_password_and_leaves_nothing_behind()
    {
        using var temp = new TempFolder();
        using var zip = WriteEncrypted(EncryptionMethod.Aes256, Password, ("a.txt", TestData.Text(100)));
        using var reader = ZipReader.Open(zip);

        var result = ArchiveExtractor.Extract(reader, temp.Combine("out"), new ExtractOptions { Password = "nope" });
        Assert.Equal(0, result.FilesWritten);
        Assert.Contains("Wrong password", result.Issues.Single().Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(temp.Combine("out"), "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(1252)]
    [InlineData(437)]
    [InlineData(65001)]
    public void Reads_aes_passwords_encoded_in_a_code_page(int codePage)
    {
        // Other tools encode non-ASCII AES passwords in the Windows ANSI or OEM code page.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        const string password = "Pässwörd 123";
        var data = Encoding.ASCII.GetBytes("code page test");
        using var stream = new MemoryStream();
        using (var writer = new ZipWriter(stream, leaveOpen: true, new ZipWriterOptions
        {
            Encryption = EncryptionMethod.Aes256,
            Password = password,
            PasswordEncoding = Encoding.GetEncoding(codePage),
        }))
        {
            writer.AddFile("a.txt", new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.Optimal, data.Length);
            writer.Finish();
        }

        stream.Position = 0;
        using var reader = ZipReader.Open(stream);
        using var entry = reader.OpenEntry(reader.Entries[0], password);
        using var copy = new MemoryStream();
        entry.CopyTo(copy);
        Assert.Equal(data, copy.ToArray());
        Assert.Throws<ArchivePasswordException>(() => reader.OpenEntry(reader.Entries[0], "Passwörd 123").ReadByte());
    }

    [Fact]
    public void Writer_requires_a_password_for_encryption()
    {
        Assert.Throws<ArgumentException>(() => new ZipWriter(new MemoryStream(), options: new ZipWriterOptions { Encryption = EncryptionMethod.Aes256 }));
    }

    [Fact]
    public void Aes_keys_follow_pbkdf2_hmac_sha1_with_1000_iterations()
    {
        // Independent check of the derivation layout: AES key, then HMAC key, then a 2-byte verifier.
        byte[] salt = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        byte[] expected = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes("pässword"), salt, 1000, HashAlgorithmName.SHA1, 66);
        var (aesKey, macKey, verifier) = DynaZip.Formats.Zip.Crypto.WinZipAes.DeriveKeys("pässword", salt, 3);
        Assert.Equal(expected[..32], aesKey);
        Assert.Equal(expected[32..64], macKey);
        Assert.Equal(expected[64..], verifier);
    }

    // Archives made by 7-Zip 23.01 with password "dynazip" (tests/corpus). They pin down our AES
    // counter mode and ZipCrypto against an independent implementation, with or without 7-Zip installed.
    [Theory]
    [InlineData("7zip-aes128.zip", "AES-128")]
    [InlineData("7zip-aes256.zip", "AES-256")]
    [InlineData("7zip-zipcrypto.zip", "ZipCrypto")]
    [InlineData("7zip-zipcrypto-store.zip", "ZipCrypto")]
    public void Reads_archives_encrypted_by_7zip(string file, string encryption)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "corpus", file);
        using var reader = ZipReader.Open(path);
        var lines = reader.Entries.Single(e => e.Name == "lines.txt");
        var small = reader.Entries.Single(e => e.Name == "small.txt");
        Assert.Equal(encryption, reader.GetEncryptionName(lines));

        string text = Encoding.UTF8.GetString(TestData.ReadAll(reader.OpenEntry(lines, "dynazip")));
        Assert.StartsWith("DynaZip corpus line 1\n", text, StringComparison.Ordinal);
        Assert.EndsWith("DynaZip corpus line 3000\n", text, StringComparison.Ordinal);
        Assert.Equal("hello from 7-Zip\n", Encoding.UTF8.GetString(TestData.ReadAll(reader.OpenEntry(small, "dynazip"))));

        Assert.Throws<ArchivePasswordException>(() => TestData.ReadAll(reader.OpenEntry(lines, "wrong password")));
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
