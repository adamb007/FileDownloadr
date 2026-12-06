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

/// <summary>The list of finished downloads. Failures to read or write it are reported as <see cref="IOException"/>.</summary>
public interface IDownloadHistory
{
    /// <summary>Every finished download, oldest first.</summary>
    Task<IReadOnlyList<CompletedDownload>> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Adds a finished download, replacing any earlier entry with the same id.</summary>
    Task AddAsync(CompletedDownload download, CancellationToken cancellationToken = default);

    /// <summary>Forgets these downloads. The files themselves are not touched.</summary>
    Task RemoveAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}
