using System.Text.Json;
using System.Text.Json.Serialization;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Storage;

/// <summary>Stores each download as a JSON file. Writes are atomic (write to a temp file, then rename).</summary>
public sealed class JsonFileStateStore : IDownloadStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _directory;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JsonFileStateStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public async Task SaveAsync(DownloadState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        string path = PathFor(state.Id);
        string temp = path + ".tmp";

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<DownloadState?> LoadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        string path = PathFor(id);
        return File.Exists(path) ? await ReadAsync(path, cancellationToken).ConfigureAwait(false) : null;
    }

    public async Task<IReadOnlyList<DownloadState>> LoadAllAsync(CancellationToken cancellationToken = default)
    {
        var states = new List<DownloadState>();
        foreach (string path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            if (await ReadAsync(path, cancellationToken).ConfigureAwait(false) is { } state)
                states.Add(state);
        }

        return states.OrderBy(s => s.CreatedAt).ToList();
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            File.Delete(PathFor(id));
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private string PathFor(Guid id) => Path.Combine(_directory, $"{id:N}.json");

    private static async Task<DownloadState?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<DownloadState>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null; // Corrupt or in-use files are skipped rather than breaking every other download.
        }
    }
}
