namespace FileDownloadr.Core.Browser;

/// <summary>
/// The browser host's work, between the browser (its standard input and output) and the app: it answers <c>hello</c>
/// itself, so the extension can tell the app is installed without starting it, and passes every other message to the
/// app as it came, starting the app if it isn't running, then the app's reply back. When the app can't be reached the
/// reply says it failed, so the browser downloads the file itself.
/// </summary>
/// <param name="pipeName">The app's pipe (<see cref="BrowserLinkServer.AppPipe"/>; tests use their own).</param>
/// <param name="startApp">Starts the app; false if it couldn't be.</param>
/// <param name="version">The app's version, which is the host's: they're installed together.</param>
public sealed class BrowserHostRelay(string pipeName, Func<bool> startApp, string version)
{
    private BrowserLinkClient? _app;

    /// <summary>How long a running app has to answer the pipe.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the app has to start.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the app has to reply. It replies once it has the download, not once the user has decided.</summary>
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Runs until the browser closes the connection.</summary>
    /// <exception cref="InvalidDataException">The browser sent something that isn't a message (the host then ends).</exception>
    public async Task RunAsync(Stream fromBrowser, Stream toBrowser, CancellationToken cancellationToken)
    {
        try
        {
            while (await NativeMessaging.ReadAsync(fromBrowser, NativeMessaging.MaxIncomingBytes, cancellationToken)
                .ConfigureAwait(false) is { } message)
            {
                var (type, id) = BrowserMessages.Peek(message);
                byte[] reply = type switch
                {
                    null => Failed(id, "That isn't a message FileDownloadr understands."),
                    BrowserMessages.HelloType => BrowserReply.Hello(id, version).ToJson(),
                    _ => await ForwardAsync(message, id, cancellationToken).ConfigureAwait(false),
                };
                await NativeMessaging.WriteAsync(toBrowser, reply, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Disconnect();
        }
    }

    private async Task<byte[]> ForwardAsync(byte[] message, string? id, CancellationToken cancellationToken)
    {
        // A connection kept from an earlier message may have closed since (the app was restarted). A message that
        // couldn't be sent can't have arrived, so it's sent once more on a new connection.
        for (int attempt = 0; ; attempt++)
        {
            _app ??= await ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (_app is null)
                return Failed(id, "FileDownloadr couldn't be started.");

            try
            {
                await _app.SendAsync(message, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (IOException)
            {
                Disconnect();
                if (attempt > 0)
                    return Failed(id, "FileDownloadr couldn't be reached.");
            }
        }

        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waiting.CancelAfter(ReplyTimeout);
            return await _app.ReceiveAsync(waiting.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // It may or may not have the download; sending it again could add it twice.
            Disconnect();
            return Failed(id, "FileDownloadr didn't answer.");
        }
    }

    private async Task<BrowserLinkClient?> ConnectAsync(CancellationToken cancellationToken)
    {
        if (await BrowserLinkClient.TryConnectAsync(pipeName, ConnectTimeout, cancellationToken).ConfigureAwait(false) is { } running)
            return running;
        if (!startApp())
            return null;
        return await BrowserLinkClient.TryConnectAsync(pipeName, StartTimeout, cancellationToken).ConfigureAwait(false);
    }

    private void Disconnect()
    {
        _app?.Dispose();
        _app = null;
    }

    private static byte[] Failed(string? id, string message) =>
        BrowserReply.Result(id, BrowserReplyStatus.Failed, message).ToJson();
}
