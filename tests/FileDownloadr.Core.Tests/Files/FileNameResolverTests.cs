using FileDownloadr.Core.Files;
using FileDownloadr.Core.Http;

namespace FileDownloadr.Core.Tests.Files;

public class FileNameResolverTests
{
    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("résumé final.pdf", "résumé final.pdf")]
    [InlineData("\"quoted.txt\"", "quoted.txt")]
    [InlineData("  padded.txt  ", "padded.txt")]
    [InlineData("..\\..\\evil.exe", "evil.exe")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Windows\\System32\\x.dll", "x.dll")]
    [InlineData("/absolute/path.bin", "path.bin")]
    [InlineData("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt")]
    [InlineData("tab\there\u0001.txt", "tab_here_.txt")]
    [InlineData("name. . ", "name")]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("Lpt1.tar.gz", "_Lpt1.tar.gz")]
    [InlineData("NUL", "_NUL")]
    [InlineData("CONSOLE.txt", "CONSOLE.txt")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("..", "")]
    [InlineData("...", "")]
    [InlineData("/", "")]
    [InlineData("folder/", "")]
    public void Sanitize_MakesNamesSafe(string input, string expected)
    {
        Assert.Equal(expected, FileNameResolver.Sanitize(input));
    }

    [Fact]
    public void Sanitize_Null_IsEmpty()
    {
        Assert.Equal("", FileNameResolver.Sanitize(null));
    }

    [Fact]
    public void Sanitize_TruncatesLongNamesButKeepsTheExtension()
    {
        string name = FileNameResolver.Sanitize(new string('a', 300) + ".txt");

        Assert.Equal(200, name.Length);
        Assert.EndsWith("a.txt", name);
    }

    [Fact]
    public void Sanitize_TruncatesLongNamesWithAnImplausiblyLongExtension()
    {
        string name = FileNameResolver.Sanitize("a." + new string('b', 300));

        Assert.Equal(200, name.Length);
        Assert.StartsWith("a.bbb", name);
    }

    [Fact]
    public void Resolve_ExplicitNameWins()
    {
        var info = Info("https://example.com/files/a.zip", disposition: "b.zip");

        Assert.Equal("c.zip", FileNameResolver.Resolve(info, "c.zip"));
    }

    [Fact]
    public void Resolve_ExplicitNameIsSanitised()
    {
        var info = Info("https://example.com/files/a.zip");

        Assert.Equal("c.zip", FileNameResolver.Resolve(info, "..\\..\\c.zip"));
    }

    [Fact]
    public void Resolve_ContentDispositionBeatsTheUrl()
    {
        var info = Info("https://example.com/get/a.zip", disposition: "\"Report 2026.pdf\"");

        Assert.Equal("Report 2026.pdf", FileNameResolver.Resolve(info));
    }

    [Fact]
    public void Resolve_UnusableContentDispositionFallsBackToTheUrl()
    {
        var info = Info("https://example.com/get/a.zip", disposition: "..");

        Assert.Equal("a.zip", FileNameResolver.Resolve(info));
    }

    [Fact]
    public void Resolve_UsesTheDecodedLastUrlSegment()
    {
        var info = Info("https://example.com/files/setup%20v2.exe?token=abc#frag");

        Assert.Equal("setup v2.exe", FileNameResolver.Resolve(info));
    }

    [Fact]
    public void Resolve_EncodedTraversalInTheUrlCannotEscape()
    {
        var info = Info("https://example.com/files/..%2F..%2Fevil.exe");

        Assert.Equal("evil.exe", FileNameResolver.Resolve(info));
    }

    [Fact]
    public void Resolve_FallsBackToDownloadWhenTheUrlHasNoName()
    {
        Assert.Equal("download", FileNameResolver.Resolve(Info("https://example.com/")));
    }

    [Theory]
    [InlineData("https://example.com/", "application/pdf", "download.pdf")]
    [InlineData("https://example.com/get", "application/zip", "get.zip")]
    [InlineData("https://example.com/get", "IMAGE/JPEG", "get.jpg")]
    [InlineData("https://example.com/video", "video/mp4", "video.mp4")]
    [InlineData("https://example.com/a.bin", "application/pdf", "a.bin")]  // Existing extension kept.
    [InlineData("https://example.com/get", "application/x-unknown", "get")]
    [InlineData("https://example.com/get", null, "get")]
    public void Resolve_AddsAnExtensionFromTheContentTypeOnlyWhenMissing(string url, string? contentType, string expected)
    {
        Assert.Equal(expected, FileNameResolver.Resolve(Info(url, contentType: contentType)));
    }

    private static ResourceInfo Info(string url, string? disposition = null, string? contentType = null) =>
        new(new Uri(url), 100, true, null, null, contentType, disposition);
}
