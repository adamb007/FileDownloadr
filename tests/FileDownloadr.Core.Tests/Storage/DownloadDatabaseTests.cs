using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams.Dash;
using FileDownloadr.Core.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace FileDownloadr.Core.Tests.Storage;

public sealed class DownloadDatabaseTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string DatabasePath => _dir.Combine("data", "downloads.db");

    /// <summary>A fresh database object over the same file, as a restarted app would have.</summary>
    private DownloadDatabase Open(LegacyFiles? importFrom = null) => new(DatabasePath, importFrom);

    // ---- Unfinished downloads ----------------------------------------------------------------

    [Fact]
    public async Task SaveThenLoad_RoundTripsEveryField()
    {
        var state = Sample(DateTimeOffset.UtcNow);
        state.SpeedLimit = 250_000;
        state.FinalPath = _dir.Combine("downloads", "a (1).zip");
        state.ReplaceExisting = true;

        await Open().States.SaveAsync(state);
        var loaded = await Open().States.LoadAsync(state.Id);

        Assert.NotNull(loaded);
        Assert.Equal(state.Id, loaded.Id);
        Assert.Equal(state.Url, loaded.Url);
        Assert.Equal(state.Headers, loaded.Headers);
        Assert.Equal(state.DestinationDirectory, loaded.DestinationDirectory);
        Assert.Equal(state.FileName, loaded.FileName);
        Assert.Equal(state.TempFilePath, loaded.TempFilePath);
        Assert.Equal(state.MaxConnections, loaded.MaxConnections);
        Assert.Equal(state.SpeedLimit, loaded.SpeedLimit);
        Assert.Equal(state.TotalLength, loaded.TotalLength);
        Assert.Equal(state.SupportsRanges, loaded.SupportsRanges);
        Assert.Equal(state.ETag, loaded.ETag);
        Assert.Equal(state.LastModified, loaded.LastModified);
        Assert.Equal(state.ContentType, loaded.ContentType);
        Assert.Equal(state.Status, loaded.Status);
        Assert.Equal(state.FinalPath, loaded.FinalPath);
        Assert.Equal(state.Error, loaded.Error);
        Assert.Equal(state.CreatedAt, loaded.CreatedAt);
        Assert.True(loaded.ReplaceExisting);
        Assert.Null(loaded.Stream);
        Assert.Equal(
            state.Segments.Select(s => (s.Start, s.End, s.Downloaded)),
            loaded.Segments.Select(s => (s.Start, s.End, s.Downloaded)));
    }

    [Fact]
    public async Task EmptyValues_RoundTrip()
    {
        var state = new DownloadState
        {
            Url = new Uri("https://example.com/stream"),
            DestinationDirectory = _dir.Combine("downloads"),
            FileName = "stream",
            TempFilePath = _dir.Combine("temp", "stream.part"),
        };

        await Open().States.SaveAsync(state);
        var loaded = (await Open().States.LoadAsync(state.Id))!;

        Assert.Empty(loaded.Headers);
        Assert.Empty(loaded.Segments);
        Assert.Null(loaded.TotalLength);
        Assert.Null(loaded.ETag);
        Assert.Null(loaded.LastModified);
        Assert.Null(loaded.ContentType);
        Assert.Null(loaded.FinalPath);
        Assert.Null(loaded.Error);
        Assert.False(loaded.SupportsRanges);
    }

    [Fact]
    public async Task Save_OverwritesThePreviousVersion()
    {
        var store = Open().States;
        var state = Sample(DateTimeOffset.UtcNow);
        await store.SaveAsync(state);

        state.Status = DownloadStatus.Failed;
        state.Segments[0].Downloaded = 100;
        await store.SaveAsync(state);

        var loaded = Assert.Single(await store.LoadAllAsync());
        Assert.Equal(DownloadStatus.Failed, loaded.Status);
        Assert.Equal(100, loaded.Segments[0].Downloaded);
    }

    [Fact]
    public async Task Load_UnknownId_ReturnsNull()
    {
        Assert.Null(await Open().States.LoadAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Delete_RemovesTheDownload()
    {
        var store = Open().States;
        var state = Sample(DateTimeOffset.UtcNow);
        var other = Sample(DateTimeOffset.UtcNow);
        await store.SaveAsync(state);
        await store.SaveAsync(other);

        await store.DeleteAsync(state.Id);

        Assert.Null(await store.LoadAsync(state.Id));
        Assert.Equal([other.Id], (await store.LoadAllAsync()).Select(s => s.Id));
    }

    [Fact]
    public async Task LoadAll_ReturnsOldestFirst_KeepingThatOrderWhenSaved()
    {
        var store = Open().States;
        var now = DateTimeOffset.UtcNow;
        var newer = Sample(now);
        var older = Sample(now.AddMinutes(-5));
        var sameTimeA = Sample(now.AddMinutes(1));
        var sameTimeB = Sample(now.AddMinutes(1));
        foreach (var state in new[] { newer, older, sameTimeA, sameTimeB })
            await store.SaveAsync(state);
        await store.SaveAsync(sameTimeA); // Saving again doesn't move it behind B.

        var all = await Open().States.LoadAllAsync();

        Assert.Equal([older.Id, newer.Id, sameTimeA.Id, sameTimeB.Id], all.Select(s => s.Id));
    }

    [Fact]
    public async Task ARowThisVersionCantRead_IsSkipped()
    {
        var store = Open().States;
        var good = Sample(DateTimeOffset.UtcNow);
        var bad = Sample(DateTimeOffset.UtcNow);
        await store.SaveAsync(good);
        await store.SaveAsync(bad);
        await ExecuteAsync($"UPDATE downloads SET status = 'Teleporting' WHERE id = '{bad.Id}'");

        Assert.Equal([good.Id], (await store.LoadAllAsync()).Select(s => s.Id));
        Assert.Null(await store.LoadAsync(bad.Id));
    }

    // ---- Finished downloads ------------------------------------------------------------------

    [Fact]
    public async Task WithNothingFinished_TheHistoryIsEmpty()
    {
        Assert.Empty(await Open().History.LoadAsync());
    }

    [Fact]
    public async Task FinishedDownloads_AreKept_OldestFirst()
    {
        var start = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.FromHours(1));
        var history = Open().History;
        var later = Completed("b.zip", start.AddMinutes(5));
        var earlier = Completed("a.zip", start);

        await history.AddAsync(later);
        await history.AddAsync(earlier);

        Assert.Equal([earlier, later], await Open().History.LoadAsync());
    }

    [Fact]
    public async Task AddingTheSameDownloadAgain_ReplacesIt()
    {
        var history = Open().History;
        var first = Completed("a.zip", DateTimeOffset.UtcNow);

        await history.AddAsync(first);
        await history.AddAsync(first with { Size = 99 });

        Assert.Equal(99, Assert.Single(await Open().History.LoadAsync()).Size);
    }

    [Fact]
    public async Task RemovedDownloads_AreForgotten()
    {
        var history = Open().History;
        var a = Completed("a.zip", DateTimeOffset.UtcNow);
        var b = Completed("b.zip", DateTimeOffset.UtcNow.AddSeconds(1));
        var c = Completed("c.zip", DateTimeOffset.UtcNow.AddSeconds(2));
        foreach (var download in new[] { a, b, c })
            await history.AddAsync(download);

        await history.RemoveAsync([a.Id, c.Id, Guid.NewGuid()]);
        await history.RemoveAsync([]);

        Assert.Equal([b], await Open().History.LoadAsync());
    }

    [Fact]
    public async Task UnfinishedAndFinishedDownloads_AreKeptApart()
    {
        var database = Open();
        var state = Sample(DateTimeOffset.UtcNow);
        var done = Completed("done.zip", DateTimeOffset.UtcNow) with { Id = state.Id };

        await database.States.SaveAsync(state);
        await database.History.AddAsync(done);
        await database.States.DeleteAsync(state.Id);

        Assert.Empty(await database.States.LoadAllAsync());
        Assert.Equal([done], await database.History.LoadAsync());
    }

    // ---- The file ----------------------------------------------------------------------------

    [Fact]
    public async Task TheFile_IsNotHeldOpenBetweenOperations()
    {
        await Open().States.SaveAsync(Sample(DateTimeOffset.UtcNow));

        File.Delete(DatabasePath);

        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public async Task ManySavesAtOnce_FromSeveralDatabaseObjects_AllArrive()
    {
        var databases = Enumerable.Range(0, 4).Select(_ => Open()).ToList();
        var states = Enumerable.Range(0, 40).Select(i => Sample(DateTimeOffset.UtcNow.AddSeconds(i))).ToList();

        await Task.WhenAll(states.Select((s, i) => Task.Run(() => databases[i % databases.Count].States.SaveAsync(s))));

        Assert.Equal(states.Select(s => s.Id), (await Open().States.LoadAllAsync()).Select(s => s.Id));
    }

    [Fact]
    public async Task WhenTheFileCantBeWritten_SavingFails_AsAnIOException_AndReadingStillWorks()
    {
        var saved = Sample(DateTimeOffset.UtcNow);
        await Open().States.SaveAsync(saved);
        File.SetAttributes(DatabasePath, FileAttributes.ReadOnly);
        try
        {
            var database = Open();

            await Assert.ThrowsAsync<IOException>(() => database.States.SaveAsync(Sample(DateTimeOffset.UtcNow)));
            await Assert.ThrowsAsync<IOException>(() => database.History.AddAsync(Completed("a.zip", DateTimeOffset.UtcNow)));
            Assert.Equal([saved.Id], (await database.States.LoadAllAsync()).Select(s => s.Id));
        }
        finally
        {
            File.SetAttributes(DatabasePath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task ADamagedFile_IsKeptAside_AndTheListStartsAgain()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        byte[] junk = TestData.RandomBytes(8192);
        await File.WriteAllBytesAsync(DatabasePath, junk);

        Assert.Empty(await Open().States.LoadAllAsync());
        Assert.Equal(junk, await File.ReadAllBytesAsync(DatabasePath + ".damaged"));

        var state = Sample(DateTimeOffset.UtcNow);
        await Open().States.SaveAsync(state);
        Assert.NotNull(await Open().States.LoadAsync(state.Id));
    }

    [Fact]
    public async Task ADatabaseFromANewerVersion_IsLeftAlone()
    {
        await Open().States.SaveAsync(Sample(DateTimeOffset.UtcNow));
        await ExecuteAsync($"PRAGMA user_version = {DownloadDatabase.SchemaVersion + 1}");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Open().States.LoadAllAsync());

        Assert.Contains("newer version", error.Message);
        Assert.False(File.Exists(DatabasePath + ".damaged"));
    }

    [Fact]
    public async Task ADatabaseFromVersion1_IsUpgraded_KeepingItsDownloads()
    {
        var finished = Completed("done.iso", DateTimeOffset.UtcNow);
        var state = Sample(DateTimeOffset.UtcNow);
        await Open().States.SaveAsync(state);
        await Open().History.AddAsync(finished);
        await ExecuteAsync("ALTER TABLE downloads DROP COLUMN stream; ALTER TABLE downloads DROP COLUMN replace_existing; PRAGMA user_version = 1"); // As version 1 left it.

        var loaded = Assert.Single(await Open().States.LoadAllAsync());

        Assert.Equal((state.Id, state.FileName, false), (loaded.Id, loaded.FileName, loaded.ReplaceExisting));
        Assert.Equal(finished.Id, Assert.Single(await Open().History.LoadAsync()).Id);
        Assert.Equal(DownloadDatabase.SchemaVersion, await ScalarAsync("PRAGMA user_version"));
        loaded.ReplaceExisting = true;
        await Open().States.SaveAsync(loaded);
        Assert.True((await Open().States.LoadAsync(state.Id))!.ReplaceExisting);
    }

    [Fact]
    public async Task ADatabaseFromVersion2_IsUpgraded_AndCanThenHoldStreams()
    {
        var state = Sample(DateTimeOffset.UtcNow);
        state.ReplaceExisting = true;
        await Open().States.SaveAsync(state);
        await ExecuteAsync("ALTER TABLE downloads DROP COLUMN stream; PRAGMA user_version = 2"); // As version 2 left it.

        var loaded = Assert.Single(await Open().States.LoadAllAsync());

        Assert.Equal((state.Id, true), (loaded.Id, loaded.ReplaceExisting));
        Assert.Null(loaded.Stream);
        Assert.Equal(DownloadDatabase.SchemaVersion, await ScalarAsync("PRAGMA user_version"));
        loaded.Stream = new StreamDownload { Playlist = new Uri("https://media.example.test/a.m3u8") };
        await Open().States.SaveAsync(loaded);
        Assert.Equal(loaded.Stream.Playlist, (await Open().States.LoadAsync(state.Id))!.Stream!.Playlist);
    }

    [Fact]
    public async Task AStreamDownload_RoundTripsWhatItNeedsToCarryOn()
    {
        var state = Sample(DateTimeOffset.UtcNow);
        state.Segments = [];
        state.Stream = new StreamDownload
        {
            Playlist = new Uri("https://media.example.test/show/720p/index.m3u8?token=a%20b"),
            AudioPlaylist = new Uri("https://audio.example.test/en.m3u8"),
            Height = 720,
            FrameRate = 59.94,
            IsLive = true,
            StopRecording = true,
            SavedBytes = 123_456_789_012,
            SegmentsDone = 40,
            SegmentsKnown = 41,
        };

        await Open().States.SaveAsync(state);
        var loaded = (await Open().States.LoadAsync(state.Id))!.Stream;

        Assert.NotNull(loaded);
        Assert.Equal(state.Stream.Playlist, loaded.Playlist);
        Assert.Equal(state.Stream.Playlist.OriginalString, loaded.Playlist.OriginalString);
        Assert.Equal(state.Stream.AudioPlaylist, loaded.AudioPlaylist);
        Assert.Equal((720, 59.94, false, true, true), (loaded.Height, loaded.FrameRate, loaded.AudioOnly, loaded.IsLive, loaded.StopRecording));
        Assert.Equal((123_456_789_012L, 40, 41), (loaded.SavedBytes, loaded.SegmentsDone, loaded.SegmentsKnown));
        Assert.Equal(123_456_789_012L, (await Open().States.LoadAsync(state.Id))!.DownloadedBytes);
        Assert.Equal(StreamFormat.Hls, loaded.Format);
        Assert.Null(loaded.Representation);
    }

    [Fact]
    public async Task ADashStreamDownload_RoundTripsTheRepresentationsChosen()
    {
        var state = Sample(DateTimeOffset.UtcNow);
        state.Segments = [];
        state.Stream = new StreamDownload
        {
            Format = StreamFormat.Dash,
            Playlist = new Uri("https://media.example.test/show/manifest.mpd?token=a%20b"),
            Representation = new DashRepresentationKey
            {
                Id = "video=2400000",
                ContentType = DashContentType.Video,
                AdaptationSetPosition = 1,
                Width = 1280,
                Height = 720,
                Bandwidth = 2_400_000,
                Codecs = "avc1.64001f",
            },
            AudioRepresentation = new DashRepresentationKey { ContentType = DashContentType.Audio, Language = "en", Bandwidth = 128_000, Codecs = "mp4a.40.2" },
            Height = 720,
            IsLive = true,
        };

        await Open().States.SaveAsync(state);
        var loaded = (await Open().States.LoadAsync(state.Id))!.Stream!;

        Assert.Equal(StreamFormat.Dash, loaded.Format);
        Assert.Equal(state.Stream.Playlist.OriginalString, loaded.Playlist.OriginalString);
        Assert.Null(loaded.AudioPlaylist);
        Assert.Equal(state.Stream.Representation, loaded.Representation);
        Assert.Equal(state.Stream.AudioRepresentation, loaded.AudioRepresentation);
        Assert.Null(loaded.AudioRepresentation!.Id);
        Assert.True(loaded.IsLive);
    }

    [Fact]
    public async Task AStreamSavedBeforeDash_LoadsAsHls()
    {
        var state = Sample(DateTimeOffset.UtcNow);
        state.Segments = [];
        state.Stream = new StreamDownload { Playlist = new Uri("https://media.example.test/a.m3u8") };
        await Open().States.SaveAsync(state);
        await ExecuteAsync("""UPDATE downloads SET stream = '{"playlist":"https://media.example.test/a.m3u8","height":720,"isLive":false}'""");

        var loaded = (await Open().States.LoadAsync(state.Id))!.Stream!;

        Assert.Equal((StreamFormat.Hls, 720, null), (loaded.Format, loaded.Height, loaded.Representation));
    }

    // ---- Importing the JSON files of earlier versions -----------------------------------------

    [Fact]
    public async Task TheOldJsonFiles_AreImportedOnce_ThenDeleted()
    {
        var legacy = new LegacyFiles(_dir.Combine("State"), _dir.Combine("history.json"));
        Directory.CreateDirectory(legacy.StateDirectory);
        string paused = Path.Combine(legacy.StateDirectory, "0f8fad5bd9cb469fa16570867728950e.json");
        string damaged = Path.Combine(legacy.StateDirectory, "7c9e6679742540de944be07fc1f90ae7.json");
        await File.WriteAllTextAsync(paused, LegacyState);
        await File.WriteAllTextAsync(damaged, "{ not json");
        await File.WriteAllTextAsync(legacy.HistoryPath, LegacyHistory);

        var database = Open(legacy);
        var state = Assert.Single(await database.States.LoadAllAsync());
        var finished = Assert.Single(await database.History.LoadAsync());

        Assert.Equal(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), state.Id);
        Assert.Equal(new Uri("https://example.com/files/big.iso"), state.Url);
        Assert.Equal("session=abc", state.Headers["Cookie"]);
        Assert.Equal(DownloadStatus.Paused, state.Status);
        Assert.Equal(500_000, state.SpeedLimit);
        Assert.Equal("\"abc\"", state.ETag);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), state.LastModified);
        Assert.Equal([(0L, 999L, 400L), (1000L, 1999L, 1000L)], state.Segments.Select(s => (s.Start, s.End, s.Downloaded)));
        Assert.Equal(1400, state.DownloadedBytes);

        Assert.Equal("setup.msi", finished.FileName);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 21, 30, 0, TimeSpan.Zero), finished.CompletedAt);

        Assert.False(File.Exists(paused));
        Assert.False(File.Exists(legacy.HistoryPath));
        Assert.True(File.Exists(damaged)); // Couldn't be read, so it's left for someone to look at.

        // Only the first time: files that turn up later are ignored.
        await File.WriteAllTextAsync(paused, LegacyState);
        await database.States.DeleteAsync(state.Id);
        Assert.Empty(await Open(legacy).States.LoadAllAsync());
    }

    [Fact]
    public async Task WithNoOldFiles_NothingIsImportedOrCreated()
    {
        var legacy = new LegacyFiles(_dir.Combine("State"), _dir.Combine("history.json"));

        Assert.Empty(await Open(legacy).States.LoadAllAsync());

        Assert.False(Directory.Exists(legacy.StateDirectory));
        Assert.False(File.Exists(legacy.HistoryPath));
    }

    // As saved by the JSON files of version d188c95.
    private const string LegacyState = """
        {
          "id": "0f8fad5b-d9cb-469f-a165-70867728950e",
          "url": "https://example.com/files/big.iso",
          "headers": { "Cookie": "session=abc" },
          "destinationDirectory": "C:\\Users\\someone\\Downloads",
          "fileName": "big.iso",
          "tempFilePath": "C:\\Users\\someone\\AppData\\Local\\FileDownloadr\\Temp\\0f8fad5b.part",
          "maxConnections": 8,
          "speedLimit": 500000,
          "totalLength": 2000,
          "supportsRanges": true,
          "eTag": "\"abc\"",
          "lastModified": "2026-12-01T10:00:00+00:00",
          "contentType": "application/octet-stream",
          "segments": [
            { "start": 0, "end": 999, "downloaded": 400 },
            { "start": 1000, "end": 1999, "downloaded": 1000 }
          ],
          "status": "Paused",
          "finalPath": null,
          "error": null,
          "createdAt": "2026-12-06T20:00:00+00:00"
        }
        """;

    private const string LegacyHistory = """
        [
          {
            "id": "a8098c1a-f86e-41ab-9a2f-c6e2b8b1f00d",
            "url": "https://example.com/setup.msi",
            "fileName": "setup.msi",
            "destinationDirectory": "C:\\Users\\someone\\Downloads",
            "finalPath": "C:\\Users\\someone\\Downloads\\setup.msi",
            "size": 1234,
            "createdAt": "2026-12-06T21:29:00+00:00",
            "completedAt": "2026-12-06T21:30:00+00:00"
          }
        ]
        """;

    // ---- Helpers -----------------------------------------------------------------------------

    private async Task ExecuteAsync(string sql)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false };
        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false };
        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private DownloadState Sample(DateTimeOffset createdAt) => new()
    {
        Url = new Uri("https://example.com/files/a.zip?x=1"),
        Headers = new() { ["Cookie"] = "session=abc", ["Referer"] = "https://example.com/" },
        DestinationDirectory = _dir.Combine("downloads"),
        FileName = "a.zip",
        TempFilePath = _dir.Combine("temp", "a.part"),
        MaxConnections = 4,
        TotalLength = 3000,
        SupportsRanges = true,
        ETag = "\"abc123\"",
        LastModified = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
        ContentType = "application/zip",
        Status = DownloadStatus.Paused,
        Error = "Something went wrong",
        CreatedAt = createdAt,
        Segments =
        [
            new SegmentState { Start = 0, End = 999, Downloaded = 500 },
            new SegmentState { Start = 1000, End = 2999, Downloaded = 1200 },
        ],
    };

    private static CompletedDownload Completed(string name, DateTimeOffset completedAt) => new()
    {
        Id = Guid.NewGuid(),
        Url = new Uri("https://example.com/files/" + name),
        FileName = name,
        DestinationDirectory = Path.Combine(Path.GetTempPath(), "downloads"),
        FinalPath = Path.Combine(Path.GetTempPath(), "downloads", name),
        Size = 1234,
        CreatedAt = completedAt.AddMinutes(-1),
        CompletedAt = completedAt,
    };
}
