using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Storage;

/// <summary>Persists download state so downloads survive pauses, crashes and restarts.</summary>
public interface IDownloadStateStore
{
    Task SaveAsync(DownloadState state, CancellationToken cancellationToken = default);

    Task<DownloadState?> LoadAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DownloadState>> LoadAllAsync(CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
