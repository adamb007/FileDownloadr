using System.Net;
using System.Net.Http.Headers;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Http;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Http;

public class HttpRequestsTests
{
    private static readonly Uri Url = new("https://example.com/a.bin");

    [Fact]
    public void Create_AlwaysAsksForUncompressedBytes_EvenIfTheCallerPassedAcceptEncoding()
    {
        using var request = HttpRequests.Create(Url, new Dictionary<string, string>
        {
            ["Accept-Encoding"] = "gzip, br",
            ["Cookie"] = "a=b",
        });

        Assert.Equal(["identity"], request.Headers.GetValues("Accept-Encoding"));
        Assert.Equal(["a=b"], request.Headers.GetValues("Cookie"));
    }

    [Fact]
    public void AddIfRange_UsesAStrongETag()
    {
        using var request = HttpRequests.Create(Url, null);

        HttpRequests.AddIfRange(request, "\"v1\"", FakeFileServer.DefaultLastModified);

        Assert.Equal("\"v1\"", request.Headers.IfRange?.EntityTag?.ToString());
    }

    [Fact]
    public void AddIfRange_FallsBackToLastModifiedForWeakETags()
    {
        using var request = HttpRequests.Create(Url, null);

        HttpRequests.AddIfRange(request, "W/\"v1\"", FakeFileServer.DefaultLastModified);

        Assert.Null(request.Headers.IfRange?.EntityTag);
        Assert.Equal(FakeFileServer.DefaultLastModified, request.Headers.IfRange?.Date);
    }

    [Fact]
    public void AddIfRange_AddsNothingWithoutValidators()
    {
        using var request = HttpRequests.Create(Url, null);

        HttpRequests.AddIfRange(request, null, null);

        Assert.Null(request.Headers.IfRange);
    }

    [Theory]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(410, false)]
    [InlineData(501, false)]
    public void ToException_ClassifiesStatusCodes(int code, bool transient)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)code);

        var ex = HttpRequests.ToException(response);

        Assert.Equal(transient, ex.IsTransient);
        Assert.Equal(code, ex.StatusCode);
    }

    [Fact]
    public void ToException_ReadsRetryAfter()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));

        Assert.Equal(TimeSpan.FromSeconds(7), HttpRequests.ToException(response).RetryAfter);
    }
}

public sealed class ResourceProbeTests : IDisposable
{
    private static readonly Uri Url = new("https://files.example.test/a.bin");
    private readonly FakeFileServer _server = new(TestData.RandomBytes(5000));
    private readonly HttpClient _http;

    public ResourceProbeTests() => _http = new HttpClient(_server, disposeHandler: false);

    public void Dispose()
    {
        _http.Dispose();
        _server.Dispose();
    }

    [Fact]
    public async Task RangeCapableServer_ReportsLengthAndValidators()
    {
        _server.ContentType = "application/zip";

        var info = await ResourceProbe.ProbeAsync(_http, Url, null);

        Assert.Equal(5000, info.Length);
        Assert.True(info.SupportsRanges);
        Assert.Equal("\"v1\"", info.ETag);
        Assert.Equal(FakeFileServer.DefaultLastModified, info.LastModified);
        Assert.Equal("application/zip", info.ContentType);
        Assert.Equal(Url, info.FinalUrl);

        var probe = Assert.Single(_server.Requests);
        Assert.Equal(0, probe.RangeFrom);
        Assert.Equal(0, probe.RangeTo);
        Assert.Equal("identity", probe.Headers["Accept-Encoding"]);
        Assert.Equal(0, _server.BytesServed); // The probe never reads the body.
    }

    [Fact]
    public async Task ServerIgnoringRanges_IsReportedAsNotResumable()
    {
        _server.SupportsRanges = false;

        var info = await ResourceProbe.ProbeAsync(_http, Url, null);

        Assert.Equal(5000, info.Length);
        Assert.False(info.SupportsRanges);
    }

    [Fact]
    public async Task UnknownLength_IsNull()
    {
        _server.SupportsRanges = false;
        _server.SendContentLength = false;

        var info = await ResourceProbe.ProbeAsync(_http, Url, null);

        Assert.Null(info.Length);
        Assert.False(info.SupportsRanges);
    }

    [Fact]
    public async Task EmptyFile_HasLengthZero()
    {
        _server.Replace([], "\"empty\"");

        var info = await ResourceProbe.ProbeAsync(_http, Url, null);

        Assert.Equal(0, info.Length);
        Assert.False(info.SupportsRanges);
    }

    [Fact]
    public async Task NotFound_ThrowsANonTransientError()
    {
        _server.Faults = _ => new Fault.Status(HttpStatusCode.NotFound);

        var ex = await Assert.ThrowsAsync<DownloadException>(() => ResourceProbe.ProbeAsync(_http, Url, null));

        Assert.False(ex.IsTransient);
        Assert.Equal(404, ex.StatusCode);
        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task ServiceUnavailable_ThrowsATransientErrorWithRetryAfter()
    {
        _server.Faults = _ => new Fault.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(3));

        var ex = await Assert.ThrowsAsync<DownloadException>(() => ResourceProbe.ProbeAsync(_http, Url, null));

        Assert.True(ex.IsTransient);
        Assert.Equal(TimeSpan.FromSeconds(3), ex.RetryAfter);
    }
}

public class DownloadModelsTests
{
    [Theory]
    [InlineData(500, 1000L, 0.5)]
    [InlineData(1000, 1000L, 1.0)]
    [InlineData(1500, 1000L, 1.0)]
    public void Fraction_IsDownloadedOverTotal(long downloaded, long total, double expected)
    {
        Assert.Equal(expected, new DownloadProgress(Guid.Empty, downloaded, total, 0, 0).Fraction);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public void Fraction_IsUnknownWithoutATotal(long? total)
    {
        Assert.Null(new DownloadProgress(Guid.Empty, 10, total, 0, 0).Fraction);
    }

    [Fact]
    public void EstimatedTimeRemaining_UsesTheCurrentSpeed()
    {
        var progress = new DownloadProgress(Guid.Empty, 500, 1000, 100, 1);

        Assert.Equal(TimeSpan.FromSeconds(5), progress.EstimatedTimeRemaining);
    }

    [Fact]
    public void EstimatedTimeRemaining_IsUnknownWhenStalledOrSizeUnknown()
    {
        Assert.Null(new DownloadProgress(Guid.Empty, 500, 1000, 0.5, 1).EstimatedTimeRemaining);
        Assert.Null(new DownloadProgress(Guid.Empty, 500, null, 100, 1).EstimatedTimeRemaining);
    }

    [Fact]
    public void EngineOptions_RejectBuffersLargerThanHalfAMinimumSegment()
    {
        using var http = new HttpClient();
        using var dir = new TestDirectory();
        var options = new DownloadEngineOptions { BufferSize = 64 * 1024, MinSegmentSize = 100 * 1024 };

        Assert.Throws<ArgumentException>(() =>
            new DownloadEngine(http, new FileDownloadr.Core.Storage.DownloadDatabase(dir.Combine("downloads.db")).States, dir.FullPath, options));
    }
}
