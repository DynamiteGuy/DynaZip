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
}
