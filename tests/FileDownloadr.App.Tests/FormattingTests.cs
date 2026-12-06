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

    [Theory]
    [InlineData(-1, "Today, 14:00")]
    [InlineData(-15, "Today, 00:00")]
    [InlineData(-16, "Yesterday, 23:00")]
    [InlineData(-24 * 3, "3 Dec 2026, 15:00")]
    public void When(int hoursAgo, string expected)
    {
        using var _ = new InvariantCulture();
        var now = new DateTimeOffset(new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Local));
        Assert.Equal(expected, Format.When(now.AddHours(hoursAgo), now));
    }

    [Theory]
    [InlineData(0, 500, "KB/s")] // Unlimited: a reasonable starting point.
    [InlineData(300_000, 293, "KB/s")]
    [InlineData(2 * 1024 * 1024, 2, "MB/s")]
    [InlineData(2_621_440, 2.5, "MB/s")]
    [InlineData(1_000_000, 977, "KB/s")]
    public void TheCustomSpeedLimitDialog_StartsFromTheCurrentLimit(long current, double amount, string unit)
    {
        var custom = new CustomSpeedLimitViewModel("all downloads", current);

        Assert.Equal((decimal)amount, custom.Amount);
        Assert.Equal(unit, custom.Unit);
    }

    [Theory]
    [InlineData(750, "KB/s", 768_000L)]
    [InlineData(1.5, "MB/s", 1_572_864L)]
    [InlineData(1, "KB/s", 1024L)]
    [InlineData(0, "KB/s", null)]
    [InlineData(0.5, "KB/s", null)] // Less than 1 KB/s.
    [InlineData(200_000, "MB/s", null)]
    public void TheCustomSpeedLimitDialog_WorksOutTheLimit(double amount, string unit, long? expected)
    {
        var custom = new CustomSpeedLimitViewModel("x", 0) { Amount = (decimal)amount, Unit = unit };

        Assert.Equal(expected, custom.BytesPerSecond);
        Assert.Equal(expected is not null, custom.IsValid);
    }

    [Fact]
    public void TheCustomSpeedLimitDialog_WithNoNumber_HasNoLimit()
    {
        var custom = new CustomSpeedLimitViewModel("x", 0) { Amount = null };
        Assert.False(custom.IsValid);
    }

    private sealed class InvariantCulture : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

        public InvariantCulture() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}
