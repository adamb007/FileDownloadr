using System.Globalization;
using FileDownloadr.App.Services;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Tests;

public class FormattingTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024L * 1024 * 1024 * 5, "5.0 GB")]
    public void Bytes(long bytes, string expected)
    {
        using var _ = new InvariantCulture();
        Assert.Equal(expected, Format.Bytes(bytes));
    }

    [Theory]
    [InlineData(0.2, "1 s")]
    [InlineData(45, "45 s")]
    [InlineData(185, "3 min 05 s")]
    [InlineData(7620, "2 h 07 min")]
    [InlineData(300_000, "3 days")]
    public void Duration(double seconds, string expected)
    {
        using var _ = new InvariantCulture();
        Assert.Equal(expected, Format.Duration(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData("https://example.com/file.zip", "https://example.com/file.zip")]
    [InlineData("  http://example.com/a b  ", null)]
    [InlineData("\thttp://example.com/x?y=1\r\n", "http://example.com/x?y=1")]
    [InlineData("example.com/file.zip", null)]
    [InlineData("", null)]
    public void AsDownloadLink(string text, string? expected)
    {
        Assert.Equal(expected, AddDownloadViewModel.AsDownloadLink(text));
    }

    [Fact]
    public void SpeedLimitOptions_FindThePresetOrDescribeTheValue()
    {
        Assert.Same(SpeedLimitOption.Unlimited, SpeedLimitOption.For(0));
        Assert.Equal("2 MB/s", SpeedLimitOption.For(2 * 1024 * 1024).Label);
        Assert.Equal(Format.Speed(300_000), SpeedLimitOption.For(300_000).Label);
    }

    private sealed class InvariantCulture : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

        public InvariantCulture() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}
