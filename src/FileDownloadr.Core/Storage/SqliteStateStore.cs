using System.Text.Json;
using FileDownloadr.Core.Downloads;
using Microsoft.Data.Sqlite;

namespace FileDownloadr.Core.Storage;

/// <summary>Unfinished downloads, one row each in the <c>downloads</c> table.</summary>
internal sealed class SqliteStateStore(DownloadDatabase database) : IDownloadStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly string[] Columns =
    [
        "id", "url", "headers", "destination_directory", "file_name", "temp_file_path", "max_connections",
        "speed_limit", "total_length", "supports_ranges", "etag", "last_modified", "content_type", "segments",
        "status", "final_path", "error", "created_at", "replace_existing", "stream",
    ];

    private static readonly string ColumnList = string.Join(", ", Columns);

    private static readonly string Insert = $"""
        INSERT INTO downloads ({ColumnList}) VALUES ({string.Join(", ", Columns.Select(c => "$" + c))})
        ON CONFLICT (id) DO
        """;

    private static readonly string Replace =
        "UPDATE SET " + string.Join(", ", Columns.Skip(1).Select(c => $"{c} = excluded.{c}"));

    public Task SaveAsync(DownloadState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        return database.UseAsync(c => WriteAsync(c, state, replace: true, cancellationToken), cancellationToken);
    }

    public Task<DownloadState?> LoadAsync(Guid id, CancellationToken cancellationToken = default) =>
        database.UseAsync(async connection =>
        {
            await using var command = DownloadDatabase.Command(connection, $"SELECT {ColumnList} FROM downloads WHERE id = $id");
            command.Parameters.AddWithValue("$id", id.ToString());
            return (await ReadAsync(command, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        }, cancellationToken);

    public Task<IReadOnlyList<DownloadState>> LoadAllAsync(CancellationToken cancellationToken = default) =>
        database.UseAsync<IReadOnlyList<DownloadState>>(async connection =>
        {
            await using var command = DownloadDatabase.Command(
                connection, $"SELECT {ColumnList} FROM downloads ORDER BY created_at, rowid");
            return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        database.UseAsync(async connection =>
        {
            await using var command = DownloadDatabase.Command(connection, "DELETE FROM downloads WHERE id = $id");
            command.Parameters.AddWithValue("$id", id.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <param name="replace">False to leave a download that's already saved as it is.</param>
    internal static async Task WriteAsync(
        SqliteConnection connection, DownloadState state, bool replace, CancellationToken cancellationToken)
    {
        await using var command = DownloadDatabase.Command(connection, $"{Insert} {(replace ? Replace : "NOTHING")}");
        object?[] values =
        [
            state.Id.ToString(),
            state.Url.OriginalString,
            JsonSerializer.Serialize(state.Headers, JsonOptions),
            state.DestinationDirectory,
            state.FileName,
            state.TempFilePath,
            state.MaxConnections,
            state.SpeedLimit,
            state.TotalLength,
            state.SupportsRanges,
            state.ETag,
            state.LastModified?.UtcTicks,
            state.ContentType,
            JsonSerializer.Serialize(state.Segments, JsonOptions),
            state.Status.ToString(),
            state.FinalPath,
            state.Error,
            state.CreatedAt.UtcTicks,
            state.ReplaceExisting,
            state.Stream is null ? null : JsonSerializer.Serialize(state.Stream, JsonOptions),
        ];
        for (int i = 0; i < Columns.Length; i++)
            command.Parameters.AddWithValue("$" + Columns[i], values[i] ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<DownloadState>> ReadAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var states = new List<DownloadState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (TryRead(reader) is { } state)
                states.Add(state);
        }

        return states;
    }

    /// <summary>A row this version can't make sense of is skipped rather than breaking every other download.</summary>
    private static DownloadState? TryRead(SqliteDataReader row)
    {
        try
        {
            return new DownloadState
            {
                Id = Guid.Parse(row.GetString(0)),
                Url = new Uri(row.GetString(1)),
                Headers = JsonSerializer.Deserialize<Dictionary<string, string>>(row.GetString(2), JsonOptions) ?? [],
                DestinationDirectory = row.GetString(3),
                FileName = row.GetString(4),
                TempFilePath = row.GetString(5),
                MaxConnections = row.GetInt32(6),
                SpeedLimit = row.GetInt64(7),
                TotalLength = row.IsDBNull(8) ? null : row.GetInt64(8),
                SupportsRanges = row.GetBoolean(9),
                ETag = row.IsDBNull(10) ? null : row.GetString(10),
                LastModified = row.IsDBNull(11) ? null : Time(row.GetInt64(11)),
                ContentType = row.IsDBNull(12) ? null : row.GetString(12),
                Segments = JsonSerializer.Deserialize<List<SegmentState>>(row.GetString(13), JsonOptions) ?? [],
                Status = Enum.Parse<DownloadStatus>(row.GetString(14)),
                FinalPath = row.IsDBNull(15) ? null : row.GetString(15),
                Error = row.IsDBNull(16) ? null : row.GetString(16),
                CreatedAt = Time(row.GetInt64(17)),
                ReplaceExisting = row.GetBoolean(18),
                Stream = row.IsDBNull(19) ? null : JsonSerializer.Deserialize<StreamDownload>(row.GetString(19), JsonOptions),
            };
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or InvalidCastException)
        {
            return null;
        }
    }

    internal static DateTimeOffset Time(long utcTicks) => new(utcTicks, TimeSpan.Zero);
}
