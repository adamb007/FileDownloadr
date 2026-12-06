using Microsoft.Data.Sqlite;

namespace FileDownloadr.Core.Storage;

/// <summary>Finished downloads, one row each in the <c>history</c> table.</summary>
internal sealed class SqliteDownloadHistory(DownloadDatabase database) : IDownloadHistory
{
    private const string Columns =
        "id, url, file_name, destination_directory, final_path, size, created_at, completed_at";

    public Task<IReadOnlyList<CompletedDownload>> LoadAsync(CancellationToken cancellationToken = default) =>
        database.UseAsync<IReadOnlyList<CompletedDownload>>(async connection =>
        {
            await using var command = DownloadDatabase.Command(
                connection, $"SELECT {Columns} FROM history ORDER BY completed_at, rowid");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var downloads = new List<CompletedDownload>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (TryRead(reader) is { } download)
                    downloads.Add(download);
            }

            return downloads;
        }, cancellationToken);

    public Task AddAsync(CompletedDownload download, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        return database.UseAsync(c => WriteAsync(c, download, replace: true, cancellationToken), cancellationToken);
    }

    public Task RemoveAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
            return Task.CompletedTask;

        return database.UseAsync(async connection =>
        {
            await using var transaction = connection.BeginTransaction();
            await using var command = DownloadDatabase.Command(connection, "DELETE FROM history WHERE id = $id");
            var id = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var each in ids)
            {
                id.Value = each.ToString();
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <param name="replace">False to leave a download that's already listed as it is.</param>
    internal static async Task WriteAsync(
        SqliteConnection connection, CompletedDownload download, bool replace, CancellationToken cancellationToken)
    {
        string onConflict = replace
            ? """
              UPDATE SET url = excluded.url, file_name = excluded.file_name,
                  destination_directory = excluded.destination_directory, final_path = excluded.final_path,
                  size = excluded.size, created_at = excluded.created_at, completed_at = excluded.completed_at
              """
            : "NOTHING";
        await using var command = DownloadDatabase.Command(connection, $"""
            INSERT INTO history ({Columns})
            VALUES ($id, $url, $file_name, $destination_directory, $final_path, $size, $created_at, $completed_at)
            ON CONFLICT (id) DO {onConflict}
            """);
        command.Parameters.AddWithValue("$id", download.Id.ToString());
        command.Parameters.AddWithValue("$url", download.Url.OriginalString);
        command.Parameters.AddWithValue("$file_name", download.FileName);
        command.Parameters.AddWithValue("$destination_directory", download.DestinationDirectory);
        command.Parameters.AddWithValue("$final_path", download.FinalPath);
        command.Parameters.AddWithValue("$size", download.Size);
        command.Parameters.AddWithValue("$created_at", download.CreatedAt.UtcTicks);
        command.Parameters.AddWithValue("$completed_at", download.CompletedAt.UtcTicks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static CompletedDownload? TryRead(SqliteDataReader row)
    {
        try
        {
            return new CompletedDownload
            {
                Id = Guid.Parse(row.GetString(0)),
                Url = new Uri(row.GetString(1)),
                FileName = row.GetString(2),
                DestinationDirectory = row.GetString(3),
                FinalPath = row.GetString(4),
                Size = row.GetInt64(5),
                CreatedAt = SqliteStateStore.Time(row.GetInt64(6)),
                CompletedAt = SqliteStateStore.Time(row.GetInt64(7)),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException)
        {
            return null;
        }
    }
}
