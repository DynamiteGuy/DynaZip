using System.Diagnostics;
using System.IO.Compression;
using DynaZip.Core.Operations;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

/// <summary>
/// Checks archives against 7-Zip, an independent implementation. When 7-Zip is missing the tests
/// pass trivially on a developer machine, but CI sets DYNAZIP_REQUIRE_7Z=1 so they can never be
/// silently skipped there.
/// </summary>
public class SevenZipInteropTests
{
    private static readonly string? SevenZip = Find7Zip();

    private static string? Find7Zip()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"), "7z.exe"]
            : ["7z", "7zz"];

        foreach (string candidate in candidates)
        {
            if (Path.IsPathRooted(candidate) && File.Exists(candidate)) return candidate;
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (dir.Length > 0 && File.Exists(Path.Combine(dir, candidate))) return Path.Combine(dir, candidate);
            }
        }

        return null;
    }

    private static bool Available()
    {
        if (SevenZip is not null) return true;
        Assert.True(Environment.GetEnvironmentVariable("DYNAZIP_REQUIRE_7Z") != "1", "7-Zip is required in CI but was not found.");
        return false;
    }

    private static (int ExitCode, string Output) Run(params string[] args)
    {
        var info = new ProcessStartInfo(SevenZip!) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SevenZip_validates_our_archives(bool forceZip64)
    {
        if (!Available()) return;
        using var temp = new TempFolder();
        string zipPath = temp.Combine("ours.zip");
        using (var writer = ZipWriter.Create(zipPath, new ZipWriterOptions { ForceZip64 = forceZip64 }))
        {
            writer.AddDirectory("folder", DateTimeOffset.Now);
            var text = TestData.Text(4000);
            writer.AddFile("folder/text.txt", new MemoryStream(text), DateTimeOffset.Now, CompressionLevel.Optimal, text.Length);
            var random = TestData.Random(300_000);
            writer.AddFile("random.bin", new MemoryStream(random), DateTimeOffset.Now, CompressionLevel.Optimal, random.Length);
            writer.AddFile("Grüße.txt", new MemoryStream([1, 2, 3]), DateTimeOffset.Now, CompressionLevel.Fastest, 3);
            writer.Finish();
        }

        var (exitCode, output) = Run("t", zipPath);
        Assert.True(exitCode == 0, output);
        Assert.Contains("Everything is Ok", output, StringComparison.Ordinal);

        var listing = Run("l", "-ba", zipPath).Output;
        Assert.Contains("Grüße.txt", listing, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-mm=Deflate")]
    [InlineData("-mm=Copy")]
    public void We_read_and_extract_SevenZip_archives(string method)
    {
        if (!Available()) return;
        using var temp = new TempFolder();
        var text = TestData.Text(3000);
        var random = TestData.Random(100_000);
        temp.WriteFile("src/a.txt", text);
        temp.WriteFile("src/sub/b.bin", random);
        temp.WriteFile("src/sub/naïve.txt", [7]);

        string zipPath = temp.Combine("theirs.zip");
        var (exitCode, output) = Run("a", "-tzip", method, zipPath, temp.Combine("src"));
        Assert.True(exitCode == 0, output);

        using var reader = ZipReader.Open(zipPath);
        Assert.True(ArchiveTester.Test(reader).Succeeded);
        var result = ArchiveExtractor.Extract(reader, temp.Combine("out"));
        Assert.True(result.Succeeded, string.Join("; ", result.Issues));
        Assert.Equal(text, File.ReadAllBytes(temp.Combine("out", "src", "a.txt")));
        Assert.Equal(random, File.ReadAllBytes(temp.Combine("out", "src", "sub", "b.bin")));
        Assert.Equal([7], File.ReadAllBytes(temp.Combine("out", "src", "sub", "naïve.txt")));
    }

    [Theory]
    [InlineData(DynaZip.Core.Security.EncryptionMethod.Aes128)]
    [InlineData(DynaZip.Core.Security.EncryptionMethod.Aes192)]
    [InlineData(DynaZip.Core.Security.EncryptionMethod.Aes256)]
    public void SevenZip_decrypts_our_aes_archives(DynaZip.Core.Security.EncryptionMethod method)
    {
        if (!Available()) return;
        using var temp = new TempFolder();
        string zipPath = temp.Combine("aes.zip");
        // ASCII on purpose: for non-ASCII AES passwords 7-Zip on Windows uses the system code
        // page, while DynaZip writes UTF-8 (the same on every machine). 7-Zip also refuses to
        // create ZIP archives with non-ASCII passwords. EncryptionTests covers reading those.
        const string password = "S3cret pass 123!";
        using (var writer = ZipWriter.Create(zipPath, new ZipWriterOptions { Encryption = method, Password = password }))
        {
            var text = TestData.Text(4000);
            writer.AddFile("text.txt", new MemoryStream(text), DateTimeOffset.Now, CompressionLevel.Optimal, text.Length);
            var random = TestData.Random(100_000);
            writer.AddFile("random.bin", new MemoryStream(random), DateTimeOffset.Now, CompressionLevel.Optimal, random.Length);
            writer.Finish();
        }

        var (exitCode, output) = Run("t", "-p" + password, zipPath);
        Assert.True(exitCode == 0, output);
        Assert.Contains("Everything is Ok", output, StringComparison.Ordinal);

        var (badExit, _) = Run("t", "-pwrong", zipPath);
        Assert.NotEqual(0, badExit);
    }

    [Theory]
    [InlineData("AES256")]
    [InlineData("ZipCrypto")]
    public void We_decrypt_SevenZip_archives(string method)
    {
        if (!Available()) return;
        using var temp = new TempFolder();
        var text = TestData.Text(2000);
        temp.WriteFile("src/a.txt", text);
        string zipPath = temp.Combine("enc.zip");
        var (exitCode, output) = Run("a", "-tzip", "-mem=" + method, "-pSecret!", zipPath, temp.Combine("src", "a.txt"));
        Assert.True(exitCode == 0, output);

        using var reader = ZipReader.Open(zipPath);
        Assert.Equal(text, TestData.ReadAll(reader.OpenEntry(reader.Entries[0], "Secret!")));
    }

    [Fact]
    public void SevenZip_validates_updated_archives()
    {
        if (!Available()) return;
        using var temp = new TempFolder();
        string zipPath = temp.Combine("updated.zip");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "corpus", "7zip-zipcrypto.zip"), zipPath);
        string added = temp.WriteFile("disk/new.txt", TestData.Text(500));

        ZipUpdater.Update(zipPath, new ZipUpdate
        {
            Add = [added],
            Rename = new Dictionary<string, string> { ["small.txt"] = "folder/small.txt" },
        });

        var (exitCode, output) = Run("t", "-pdynazip", zipPath);
        Assert.True(exitCode == 0, output);
        Assert.Contains("Everything is Ok", output, StringComparison.Ordinal);
    }

    [Fact]
    public void SevenZip_reads_our_split_sets()
    {
        if (!Available()) return;
        using var temp = new TempFolder();
        string zipPath = temp.Combine("split.zip");
        using (var writer = ZipWriter.CreateSplit(zipPath, 64 * 1024))
        {
            var random = TestData.Random(400_000);
            writer.AddFile("random.bin", new MemoryStream(random), DateTimeOffset.Now, CompressionLevel.Optimal, random.Length);
            var text = TestData.Text(5000);
            writer.AddFile("text.txt", new MemoryStream(text), DateTimeOffset.Now, CompressionLevel.Optimal, text.Length);
            writer.Finish();
        }

        var (exitCode, output) = Run("t", zipPath);
        Assert.True(exitCode == 0, output);
        Assert.Contains("Everything is Ok", output, StringComparison.Ordinal);
    }

    [Fact]
    public void We_read_SevenZip_volume_sets()
    {
        if (!Available()) return;
        using var temp = new TempFolder();
        var random = TestData.Random(300_000);
        temp.WriteFile("src/r.bin", random);
        string zipPath = temp.Combine("vol.zip");
        var (exitCode, output) = Run("a", "-tzip", "-v100k", zipPath, temp.Combine("src", "r.bin"));
        Assert.True(exitCode == 0, output);

        using var reader = ZipReader.Open(zipPath + ".001");
        Assert.Equal(random, TestData.ReadAll(reader.OpenEntry(reader.Entries[0])));
    }
}
