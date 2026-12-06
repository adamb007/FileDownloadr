using System.Text.Json;
using System.Text.Json.Serialization;
using FileDownloadr.Core.Downloads;
using Microsoft.Data.Sqlite;

namespace FileDownloadr.Core.Storage;

/// <summary>
/// Brings in the JSON files earlier versions used: one file per unfinished download in a folder, and
/// <c>history.json</c> for finished ones. Runs once, inside the transaction that creates the database; the files
/// are deleted after it commits. A file that can't be read is left where it is.
/// </summary>
internal static class LegacyImport
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <returns>The files that were imported.</returns>
    public static async Task<IReadOnlyList<string>> ImportAsync(
        SqliteConnection connection, LegacyFiles files, CancellationToken cancellationToken)
    {
        var imported = new List<string>();
        if (Directory.Exists(files.StateDirectory))
        {
            foreach (string path in Directory.EnumerateFiles(files.StateDirectory, "*.json"))
            {
                if (await ReadAsync<DownloadState>(path, cancellationToken).ConfigureAwait(false) is not { } state)
                    continue;
                await SqliteStateStore.WriteAsync(connection, state, replace: false, cancellationToken).ConfigureAwait(false);
                imported.Add(path);
            }
        }

        if (File.Exists(files.HistoryPath)
            && await ReadAsync<List<CompletedDownload>>(files.HistoryPath, cancellationToken).ConfigureAwait(false) is { } history)
        {
            foreach (var download in history)
            {
                await SqliteDownloadHistory.WriteAsync(connection, download, replace: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            imported.Add(files.HistoryPath);
        }

        return imported;
    }

    /// <summary>Deletes the imported files, and the old state folder if that leaves it empty. Best effort.</summary>
    public static void DeleteImported(IReadOnlyList<string> imported, LegacyFiles? files)
    {
        try
        {
            foreach (string path in imported)
                File.Delete(path);
            if (files is not null && Directory.Exists(files.StateDirectory)
                && !Directory.EnumerateFileSystemEntries(files.StateDirectory).Any())
            {
                Directory.Delete(files.StateDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Harmless: the database is created now, so these files are never read again.
        }
    }

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
