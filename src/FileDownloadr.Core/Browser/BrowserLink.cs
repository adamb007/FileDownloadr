using System.Collections.Concurrent;
using System.IO.Pipes;

namespace FileDownloadr.Core.Browser;

/// <summary>
/// The app's end of the pipe from the browser host. The host sends each message from the browser as it came, and the
/// app answers each with one <see cref="BrowserReply"/>, in turn, framed as in <see cref="NativeMessaging"/>. Several
/// hosts (one per browser) can be connected at once.
/// </summary>
public sealed class BrowserLinkServer : IDisposable
{
    /// <summary>The app's pipe, named through <see cref="LocalPipes"/>.</summary>
    public const string AppPipe = "Browser";

    private readonly string _pipeName;
    private readonly Func<byte[], CancellationToken, Task<BrowserReply>> _handle;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, bool> _connections = new();
    private Task _listening = Task.CompletedTask;

    private BrowserLinkServer(string name, Func<byte[], CancellationToken, Task<BrowserReply>> handle)
    {
        _pipeName = LocalPipes.NameFor(name);
        _handle = handle;
    }

    /// <summary>Starts answering hosts.</summary>
    /// <param name="handle">
    /// Answers a message (on a background thread). If it throws, the browser is told it failed, so it downloads the file itself.
    /// </param>
    public static BrowserLinkServer Start(string name, Func<byte[], CancellationToken, Task<BrowserReply>> handle)
    {
        var server = new BrowserLinkServer(name, handle);

        // The first pipe is made before returning, so a host can connect as soon as the app has started.
        NamedPipeServerStream? first;
        try
        {
            first = server.CreatePipe();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            first = null;
        }

        server._listening = Task.Run(() => server.ListenAsync(first));
        return server;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            Task.WaitAll([_listening, .. _connections.Keys], TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        _stop.Dispose();
    }

    private NamedPipeServerStream CreatePipe() => new(_pipeName, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task ListenAsync(NamedPipeServerStream? first)
    {
        var stopping = _stop.Token;
        while (!stopping.IsCancellationRequested)
        {
            var pipe = first;
            first = null;
            try
            {
                pipe ??= CreatePipe();
                await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);

                var connection = ServeAsync(pipe);
                pipe = null;
                _connections.TryAdd(connection, true);
                _ = connection.ContinueWith(done => _connections.TryRemove(done, out _), TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The pipe couldn't be made just now; try again shortly rather than spinning.
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            finally
            {
                pipe?.Dispose();
            }
        }

        first?.Dispose(); // Stopped before it was used.
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        var stopping = _stop.Token;
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                while (await NativeMessaging.ReadAsync(pipe, NativeMessaging.MaxIncomingBytes, stopping).ConfigureAwait(false) is { } message)
                {
                    BrowserReply reply;
                    try
                    {
                        reply = await _handle(message, stopping).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                    {
                        reply = BrowserReply.Result(BrowserMessages.Peek(message).Id, BrowserReplyStatus.Failed,
                            "FileDownloadr couldn't take this download.");
                    }

                    await NativeMessaging.WriteAsync(pipe, reply.ToJson(), stopping).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                // The host went away or sent something that isn't a message: drop the connection.
            }
        }
    }
}

/// <summary>The browser host's end of the pipe to the app.</summary>
public sealed class BrowserLinkClient : IDisposable
{
    private readonly NamedPipeClientStream _pipe;

    private BrowserLinkClient(NamedPipeClientStream pipe) => _pipe = pipe;

    /// <summary>Connects to the app, or returns null if it isn't listening within <paramref name="timeout"/>.</summary>
    public static async Task<BrowserLinkClient?> TryConnectAsync(string name, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", LocalPipes.NameFor(name), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waiting.CancelAfter(timeout);
            await pipe.ConnectAsync(waiting.Token).ConfigureAwait(false);
            return new BrowserLinkClient(pipe);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    /// <exception cref="IOException">The app has closed the connection.</exception>
    public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) =>
        NativeMessaging.WriteAsync(_pipe, message, cancellationToken);

    /// <summary>The app's reply to the message sent.</summary>
    /// <exception cref="IOException">The app has closed the connection.</exception>
    /// <exception cref="InvalidDataException">The reply isn't a message, or is longer than a browser takes.</exception>
    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken) =>
        await NativeMessaging.ReadAsync(_pipe, NativeMessaging.MaxOutgoingBytes, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("FileDownloadr closed the connection.");

    public void Dispose() => _pipe.Dispose();
}
