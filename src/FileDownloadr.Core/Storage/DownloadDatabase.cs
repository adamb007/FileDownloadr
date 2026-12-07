using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace FileDownloadr.Core.Storage;

/// <summary>The JSON files earlier versions kept downloads in, imported when the database is first created.</summary>
public sealed record LegacyFiles(string StateDirectory, string HistoryPath);

/// <summary>
/// One SQLite file holding unfinished downloads (<see cref="States"/>) and finished ones (<see cref="History"/>).
/// Each operation opens its own connection and closes it straight after, so nothing needs disposing and the
/// file is never held open. Operations on the same file are taken one at a time within the process; another
/// process using the file at the same moment (the app and the command-line tool) waits for SQLite's lock.
/// SQLite errors are reported as <see cref="IOException"/>, like file errors.
/// </summary>
public sealed class DownloadDatabase
{
    /// <summary>The schema this version reads and writes, kept in SQLite's <c>user_version</c>.</summary>
    public const int SchemaVersion = 3;

    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly LegacyFiles? _importFrom;
    private readonly string _connectionString;
    private bool _ready;

    /// <param name="path">The database file; created, with its folder, on first use.</param>
    /// <param name="importFrom">JSON files to bring in when the database is created, then delete.</param>
    public DownloadDatabase(string path, LegacyFiles? importFrom = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        _importFrom = importFrom;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // Close the file with each connection, so it can be moved or deleted.
        }.ToString();
        States = new SqliteStateStore(this);
        History = new SqliteDownloadHistory(this);
    }

    public string Path { get; }

    /// <summary>Unfinished downloads, for <see cref="Downloads.DownloadEngine"/>.</summary>
    public IDownloadStateStore States { get; }

    /// <summary>Finished downloads, for <see cref="Queue.DownloadManager"/>.</summary>
    public IDownloadHistory History { get; }

    internal async Task UseAsync(Func<SqliteConnection, Task> work, CancellationToken cancellationToken) =>
        await UseAsync<object?>(async connection =>
        {
            await work(connection).ConfigureAwait(false);
            return null;
        }, cancellationToken).ConfigureAwait(false);

    internal async Task<T> UseAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(Path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_ready)
            {
                await PrepareAsync(cancellationToken).ConfigureAwait(false);
                _ready = true;
            }

            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            return await work(connection).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw new IOException($"The download list couldn't be read or saved ({ex.Message}).", ex);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static SqliteCommand Command(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Creates or upgrades the schema. A file that isn't a usable database is kept aside and replaced.</summary>
    private async Task PrepareAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        try
        {
            await MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
        {
            File.Move(Path, Path + ".damaged", overwrite: true);
            File.Delete(Path + "-journal"); // Belongs to the damaged file; it must not be applied to the new one.
            await MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task MigrateAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> imported = [];
        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        {
            // An immediate (write) transaction, so two processes starting at once can't both create the schema.
            await using var transaction = connection.BeginTransaction(deferred: false);
            long version;
            await using (var read = Command(connection, "PRAGMA user_version"))
                version = (long)(await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            if (version == SchemaVersion)
                return;
            if (version > SchemaVersion)
            {
                throw new InvalidOperationException(
                    $"The download list at {Path} was saved by a newer version of FileDownloadr.");
            }

            if (version == 0)
            {
                await using (var create = Command(connection, Schema))
                    await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                if (_importFrom is not null)
                    imported = await LegacyImport.ImportAsync(connection, _importFrom, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Bring an earlier version's database up to date, one step at a time.
                foreach (string step in Upgrades.Skip((int)version - 1))
                {
                    await using var upgrade = Command(connection, step);
                    await upgrade.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await using (var setVersion = Command(connection, $"PRAGMA user_version = {SchemaVersion}"))
                await setVersion.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        LegacyImport.DeleteImported(imported, _importFrom);
    }

    /// <summary>
    /// Upgrades[n] takes a database from version n + 1 to n + 2; <see cref="Schema"/> creates the latest version
    /// directly. One is added with each schema change.
    /// </summary>
    private static readonly string[] Upgrades =
    [
        "ALTER TABLE downloads ADD COLUMN replace_existing INTEGER NOT NULL DEFAULT 0", // 1 → 2
        "ALTER TABLE downloads ADD COLUMN stream TEXT", // 2 → 3
    ];

    // Times are UTC ticks; ids are GUIDs in their usual text form. Rows are listed oldest first, with the rowid
    // breaking ties (updates keep a row's rowid).
    private const string Schema = """
        CREATE TABLE downloads (
            id                    TEXT    NOT NULL PRIMARY KEY,
            url                   TEXT    NOT NULL,
            headers               TEXT    NOT NULL, -- JSON object
            destination_directory TEXT    NOT NULL,
            file_name             TEXT    NOT NULL,
            temp_file_path        TEXT    NOT NULL,
            max_connections       INTEGER NOT NULL,
            speed_limit           INTEGER NOT NULL,
            total_length          INTEGER,
            supports_ranges       INTEGER NOT NULL,
            etag                  TEXT,
            last_modified         INTEGER,
            content_type          TEXT,
            segments              TEXT    NOT NULL, -- JSON array of { start, end, downloaded }
            status                TEXT    NOT NULL,
            final_path            TEXT,
            error                 TEXT,
            created_at            INTEGER NOT NULL,
            replace_existing      INTEGER NOT NULL DEFAULT 0,
            stream                TEXT              -- JSON object, for a stream (HLS) download
        );

        CREATE TABLE history (
            id                    TEXT    NOT NULL PRIMARY KEY,
            url                   TEXT    NOT NULL,
            file_name             TEXT    NOT NULL,
            destination_directory TEXT    NOT NULL,
            final_path            TEXT    NOT NULL,
            size                  INTEGER NOT NULL,
            created_at            INTEGER NOT NULL,
            completed_at          INTEGER NOT NULL
        );

        CREATE INDEX history_by_completed_at ON history (completed_at);
        """;
}
