using System.Text.Json;

namespace FileDownloadr.Core.Storage;

/// <summary>A finished download, kept in the list until the user removes it.</summary>
public sealed record CompletedDownload
{
    public required Guid Id { get; init; }

    public required Uri Url { get; init; }

    public required string FileName { get; init; }

    public required string DestinationDirectory { get; init; }

    /// <summary>Where the file was saved; it may have been given a numbered name.</summary>
    public required string FinalPath { get; init; }

    public long Size { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset CompletedAt { get; init; }
}

/// <summary>The list of finished downloads.</summary>
public interface IDownloadHistory
{
    /// <summary>Every finished download, oldest first.</summary>
    Task<IReadOnlyList<CompletedDownload>> LoadAsync(CancellationToken cancellationToken = default);

    Task AddAsync(CompletedDownload download, CancellationToken cancellationToken = default);

    /// <summary>Forgets these downloads. The files themselves are not touched.</summary>
    Task RemoveAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps finished downloads in one JSON file, rewritten atomically on each change. Fine for a few thousand
/// entries; the SQLite store replaces it later.
/// </summary>
public sealed class JsonDownloadHistory(string path) : IDownloadHistory
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _path = Path.GetFullPath(path);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<CompletedDownload>? _downloads;

    public async Task<IReadOnlyList<CompletedDownload>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return [.. await GetAsync(cancellationToken).ConfigureAwait(false)];
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task AddAsync(CompletedDownload download, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var downloads = await GetAsync(cancellationToken).ConfigureAwait(false);
            List<CompletedDownload> updated = [.. downloads.Where(d => d.Id != download.Id), download];
            await WriteAsync(updated, cancellationToken).ConfigureAwait(false);
            _downloads = updated;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task RemoveAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var downloads = await GetAsync(cancellationToken).ConfigureAwait(false);
            List<CompletedDownload> updated = [.. downloads.Where(d => !ids.Contains(d.Id))];
            if (updated.Count == downloads.Count)
                return;
            await WriteAsync(updated, cancellationToken).ConfigureAwait(false);
            _downloads = updated;
        }
        finally
        {
            _lock.Release();
        }
    }

    // Only called while holding the lock.
    private async Task<List<CompletedDownload>> GetAsync(CancellationToken cancellationToken)
    {
        if (_downloads is not null)
            return _downloads;

        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var loaded = await JsonSerializer.DeserializeAsync<List<CompletedDownload>>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            _downloads = [.. (loaded ?? []).Where(d => d is not null).OrderBy(d => d.CompletedAt)];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _downloads = [];
        }
        catch (JsonException)
        {
            // A damaged list shouldn't stop the app. Keep a copy, since the next change overwrites it.
            try
            {
                File.Copy(_path, _path + ".damaged", overwrite: true);
            }
            catch (Exception copyFailed) when (copyFailed is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }

            _downloads = [];
        }

        return _downloads;
    }

    private async Task WriteAsync(List<CompletedDownload> downloads, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, downloads, JsonOptions, cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, _path, overwrite: true);
    }
}
