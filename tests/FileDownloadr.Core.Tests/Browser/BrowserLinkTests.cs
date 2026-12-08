using System.IO.Pipes;
using System.Text;
using FileDownloadr.Core.Browser;

namespace FileDownloadr.Core.Tests.Browser;

public class BrowserLinkTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _pipe = "Tests." + Guid.NewGuid().ToString("N");

    private static byte[] Download(string id) =>
        BrowserMessageTests.Json(new { type = "download", id, url = $"https://example.com/{id}.zip" });

    /// <summary>The app: accepts everything, saying which copy it is.</summary>
    private BrowserLinkServer App(string copy = "app", List<byte[]>? received = null) =>
        BrowserLinkServer.Start(_pipe, (message, _) =>
        {
            if (received is not null)
            {
                lock (received)
                    received.Add(message);
            }

            return Task.FromResult(BrowserReply.Result(BrowserMessages.Peek(message).Id, BrowserReplyStatus.Accepted, copy));
        });

    private BrowserHostRelay Relay(Func<bool>? startApp = null) => new(_pipe, startApp ?? (() => false), "1.2.3")
    {
        ConnectTimeout = TimeSpan.FromMilliseconds(300),
        StartTimeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>Runs the host over the messages, as a browser that sends them all and then closes, and returns its replies.</summary>
    private static async Task<List<BrowserReply>> RunAsync(BrowserHostRelay relay, params byte[][] messages)
    {
        var fromBrowser = new MemoryStream();
        foreach (byte[] message in messages)
            await NativeMessaging.WriteAsync(fromBrowser, message, default);
        fromBrowser.Position = 0;

        var toBrowser = new MemoryStream();
        await relay.RunAsync(fromBrowser, toBrowser, default).WaitAsync(Patience);

        toBrowser.Position = 0;
        var replies = new List<BrowserReply>();
        while (await NativeMessaging.ReadAsync(toBrowser, NativeMessaging.MaxOutgoingBytes, default) is { } reply)
            replies.Add(BrowserReply.Parse(reply));
        return replies;
    }

    [Fact]
    public async Task Hello_IsAnsweredByTheHost_WithoutStartingTheApp()
    {
        int starts = 0;
        var replies = await RunAsync(Relay(() => ++starts > 0), Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"id\":\"h1\"}"));

        Assert.Equal([BrowserReply.Hello("h1", "1.2.3")], replies);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task AHost_CanConnectAsSoonAsTheAppHasStarted()
    {
        using var app = App();
        using var client = await BrowserLinkClient.TryConnectAsync(_pipe, TimeSpan.FromMilliseconds(50), default);
        Assert.NotNull(client);
    }

    [Fact]
    public async Task Downloads_ArePassedToTheRunningApp_AsTheyCame_AndItsRepliesBack()
    {
        var received = new List<byte[]>();
        using var app = App(received: received);
        byte[] unknown = Encoding.UTF8.GetBytes("{\"type\":\"later\",\"id\":\"u\",\"x\":[1]}");

        var replies = await RunAsync(Relay(), Download("1"), unknown, Download("2"));

        Assert.Equal(["1", "u", "2"], replies.Select(r => r.Id));
        Assert.All(replies, r => Assert.Equal(BrowserReplyStatus.Accepted, r.Status));
        Assert.Equal([Download("1"), unknown, Download("2")], received);
    }

    [Fact]
    public async Task WhenTheAppIsntRunning_ItIsStarted_Once_AndGetsTheDownloads()
    {
        BrowserLinkServer? app = null;
        int starts = 0;
        try
        {
            var replies = await RunAsync(Relay(() =>
            {
                starts++;
                app = App();
                return true;
            }), Download("1"), Download("2"));

            Assert.Equal(1, starts);
            Assert.Equal([BrowserReplyStatus.Accepted, BrowserReplyStatus.Accepted], replies.Select(r => r.Status));
        }
        finally
        {
            app?.Dispose();
        }
    }

    [Fact]
    public async Task WhenTheAppCantBeStarted_TheBrowserIsToldItFailed()
    {
        var replies = await RunAsync(Relay(() => false), Download("1"));

        Assert.Equal([BrowserReply.Result("1", BrowserReplyStatus.Failed, "FileDownloadr couldn't be started.")], replies);
    }

    [Fact]
    public async Task WhenTheAppDoesntStartInTime_TheBrowserIsToldItFailed()
    {
        var relay = new BrowserHostRelay(_pipe, () => true, "1")
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            StartTimeout = TimeSpan.FromMilliseconds(300),
        };

        var replies = await RunAsync(relay, Download("1"));

        Assert.Equal(BrowserReplyStatus.Failed, Assert.Single(replies).Status);
    }

    [Fact]
    public async Task AMessageTheHostCantRead_IsAnsweredAsFailed_WithoutTheApp()
    {
        int starts = 0;
        var replies = await RunAsync(Relay(() => ++starts > 0), Encoding.UTF8.GetBytes("not json"), Encoding.UTF8.GetBytes("{\"id\":\"x\"}"));

        Assert.Equal([null, "x"], replies.Select(r => r.Id));
        Assert.All(replies, r => Assert.Equal(BrowserReplyStatus.Failed, r.Status));
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task WhenTheAppThrows_TheBrowserIsToldItFailed_AndTheNextOneStillGoesThrough()
    {
        using var app = BrowserLinkServer.Start(_pipe, (message, _) => BrowserMessages.Peek(message).Id == "1"
            ? throw new InvalidOperationException("Broken")
            : Task.FromResult(BrowserReply.Result(BrowserMessages.Peek(message).Id, BrowserReplyStatus.Accepted)));

        var replies = await RunAsync(Relay(), Download("1"), Download("2"));

        Assert.Equal([("1", BrowserReplyStatus.Failed), ("2", BrowserReplyStatus.Accepted)], replies.Select(r => (r.Id, r.Status!.Value)));
    }

    [Fact]
    public async Task WhenTheAppDoesntAnswerInTime_TheBrowserIsToldItFailed()
    {
        using var app = BrowserLinkServer.Start(_pipe, async (message, stopping) =>
        {
            await Task.Delay(Timeout.Infinite, stopping);
            return BrowserReply.Result(null, BrowserReplyStatus.Accepted);
        });
        var relay = new BrowserHostRelay(_pipe, () => false, "1") { ReplyTimeout = TimeSpan.FromMilliseconds(300) };

        var replies = await RunAsync(relay, Download("1"));

        Assert.Equal([BrowserReply.Result("1", BrowserReplyStatus.Failed, "FileDownloadr didn't answer.")], replies);
    }

    [Fact]
    public async Task AfterTheAppRestarts_TheNextDownloadGoesToTheNewCopy()
    {
        // A browser that keeps the host open between downloads.
        using var toHost = new AnonymousPipeServerStream(PipeDirection.Out);
        using var hostIn = new AnonymousPipeClientStream(PipeDirection.In, toHost.ClientSafePipeHandle);
        using var fromHost = new AnonymousPipeServerStream(PipeDirection.In);
        using var hostOut = new AnonymousPipeClientStream(PipeDirection.Out, fromHost.ClientSafePipeHandle);
        int starts = 0;
        var running = Relay(() => { starts++; return false; }).RunAsync(hostIn, hostOut, default);

        async Task<BrowserReply> SendAsync(byte[] message)
        {
            await NativeMessaging.WriteAsync(toHost, message, default);
            byte[] reply = (await NativeMessaging.ReadAsync(fromHost, NativeMessaging.MaxOutgoingBytes, default).WaitAsync(Patience))!;
            return BrowserReply.Parse(reply);
        }

        using (App("first"))
            Assert.Equal("first", (await SendAsync(Download("1"))).Message);

        using (App("second"))
            Assert.Equal("second", (await SendAsync(Download("2"))).Message);

        Assert.Equal(0, starts);
        toHost.Dispose();
        await running.WaitAsync(Patience);
    }

    [Fact]
    public async Task TwoBrowsers_AreAnsweredAtTheSameTime()
    {
        // The app only answers once it has both, so this finishes only if they're served side by side.
        var both = new CountdownEvent(2);
        using var app = BrowserLinkServer.Start(_pipe, async (message, stopping) =>
        {
            both.Signal();
            await Task.Run(() => both.Wait(stopping), stopping);
            return BrowserReply.Result(BrowserMessages.Peek(message).Id, BrowserReplyStatus.Accepted);
        });

        var replies = await Task.WhenAll(RunAsync(Relay(), Download("chrome")), RunAsync(Relay(), Download("firefox")));

        Assert.Equal(["chrome", "firefox"], replies.Select(r => Assert.Single(r).Id));
    }

    [Fact]
    public async Task AHostSendingSomethingThatIsntAMessage_IsDropped_AndOthersAreStillServed()
    {
        using var app = App();
        await using (var rogue = new NamedPipeClientStream(".", LocalPipes.NameFor(_pipe), PipeDirection.InOut, PipeOptions.CurrentUserOnly))
        {
            await rogue.ConnectAsync((int)Patience.TotalMilliseconds);
            await rogue.WriteAsync(new byte[] { 255, 255, 255, 255 }); // A length far too long.
            Assert.Equal(0, await rogue.ReadAsync(new byte[1]).AsTask().WaitAsync(Patience)); // Closed by the app.
        }

        Assert.Equal(BrowserReplyStatus.Accepted, Assert.Single(await RunAsync(Relay(), Download("1"))).Status);
    }

    [Fact]
    public async Task ABrowserSendingSomethingThatIsntAMessage_EndsTheHost()
    {
        var fromBrowser = new MemoryStream([0, 0, 0, 2]); // 32 MiB
        await Assert.ThrowsAsync<InvalidDataException>(() => Relay().RunAsync(fromBrowser, new MemoryStream(), default));
    }
}
