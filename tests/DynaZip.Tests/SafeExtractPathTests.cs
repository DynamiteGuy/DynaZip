using DynaZip.Core.Safety;

namespace DynaZip.Tests;

public class SafeExtractPathTests
{
    private static readonly string Dest = Path.Combine(Path.GetTempPath(), "dynazip-dest");

    [Theory]
    [InlineData("readme.txt", "readme.txt")]
    [InlineData("docs/guide.pdf", "docs/guide.pdf")]
    [InlineData("docs\\win\\style.txt", "docs/win/style.txt")]
    [InlineData("./a/./b.txt", "a/b.txt")]
    [InlineData("a//b.txt", "a/b.txt")]
    [InlineData("folder/", "folder")]
    [InlineData("trailing.", "trailing")]
    [InlineData("console.txt", "console.txt")]
    public void Accepts_safe_names(string entry, string expected)
    {
        Assert.True(SafeExtractPath.TryGetSegments(entry, out var segments, out var reason), reason);
        Assert.Equal(expected, string.Join('/', segments));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../evil.exe")]
    [InlineData("a/../../evil.exe")]
    [InlineData("..\\evil.exe")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\server\\share\\x")]
    [InlineData("C:/Windows/evil.dll")]
    [InlineData("c:evil.dll")]
    [InlineData("file.txt:hidden")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("LPT1.log")]
    [InlineData("...")]
    [InlineData(". .")]
    [InlineData("bad\0name")]
    [InlineData("tab\tname")]
    [InlineData("what?.txt")]
    public void Rejects_unsafe_names(string entry)
    {
        Assert.False(SafeExtractPath.TryGetSegments(entry, out _, out var reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void Resolve_stays_inside_destination()
    {
        Assert.True(SafeExtractPath.TryResolve(Dest, "sub/file.txt", out var full, out _));
        Assert.StartsWith(Path.GetFullPath(Dest) + Path.DirectorySeparatorChar, full);
        Assert.EndsWith(Path.Combine("sub", "file.txt"), full);
    }

    [Fact]
    public void Resolve_rejects_traversal()
    {
        Assert.False(SafeExtractPath.TryResolve(Dest, "../outside.txt", out var full, out _));
        Assert.Equal(string.Empty, full);
    }
}

public class ExtractionLimitsTests
{
    [Theory]
    [InlineData(1000, 10, true)]
    [InlineData(10_000, 10, true)]
    [InlineData(10_001, 10, false)]
    [InlineData(0, 0, true)]
    [InlineData(500, 0, true)]
    [InlineData(5000, 0, false)]
    public void Ratio_cap(long uncompressed, long compressed, bool allowed) =>
        Assert.Equal(allowed, ExtractionLimits.Default.IsRatioAllowed(uncompressed, compressed));
}
