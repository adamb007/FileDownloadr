using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FileDownloadr.App.Services;

/// <summary>
/// Keeps to one copy of the app per user, since two would run the same downloads at once. A second copy hands its
/// command-line arguments to the first through a named pipe that only the same user can open, then exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();
    private Task _listening = Task.CompletedTask;

    private SingleInstance(Mutex mutex, string pipeName)
    {
        _mutex = mutex;
        _pipeName = pipeName;
    }

    /// <summary>Becomes the running copy, or returns null if another copy already is.</summary>
    /// <param name="name">Tells apart separate uses, such as tests.</param>
    public static SingleInstance? Claim(string name)
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName(name), out bool isFirst);
        if (isFirst)
            return new SingleInstance(mutex, PipeName(name));

        mutex.Dispose();
        return null;
    }

    /// <summary>Passes arguments to the running copy. Returns false if it couldn't be reached in time.</summary>
    public static async Task<bool> SendAsync(string name, IReadOnlyList<string> args, TimeSpan timeout)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".", PipeName(name), PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var cts = new CancellationTokenSource(timeout);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            await JsonSerializer.SerializeAsync(pipe, args, cancellationToken: cts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Starts taking arguments from later copies. <paramref name="received"/> runs on a background thread.</summary>
    public void Listen(Action<string[]> received) => _listening = Task.Run(() => ListenAsync(received, _stop.Token));

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _listening.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        _stop.Dispose();
        _mutex.Dispose();
    }

    private async Task ListenAsync(Action<string[]> received, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var args = await JsonSerializer.DeserializeAsync<string[]>(pipe, cancellationToken: readTimeout.Token)
                    .ConfigureAwait(false);
                received(args ?? []);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A copy that sent nothing usable; wait for the next one.
            }
        }
    }

    private static string MutexName(string name) => $"FileDownloadr.{name}.{UserTag}";

    private static string PipeName(string name) => $"FileDownloadr.{name}.{UserTag}";

    /// <summary>Pipe names are shared by every user of the computer, so each user gets their own.</summary>
    private static string UserTag { get; } = Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{Environment.UserDomainName}\\{Environment.UserName}")))[..16];
}
