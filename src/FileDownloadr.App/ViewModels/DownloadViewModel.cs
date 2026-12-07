using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Services;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;

namespace FileDownloadr.App.ViewModels;

/// <summary>One row of the download list. Everything shown is worked out from the latest <see cref="DownloadItem"/>.</summary>
public sealed class DownloadViewModel : ObservableObject
{
    private readonly SpeedLimitMenu _speedLimit;

    public DownloadViewModel(DownloadItem item, MainWindowViewModel owner)
    {
        Id = item.Id;
        Item = item;
        PauseCommand = new AsyncRelayCommand(() => owner.PauseAsync(this), () => CanPause);
        ResumeCommand = new AsyncRelayCommand(() => owner.ResumeAsync(this), () => CanResume);
        RemoveCommand = new AsyncRelayCommand(() => owner.RemoveAsync(this));
        OpenFileCommand = new AsyncRelayCommand(() => owner.OpenFileAsync(this), () => IsCompleted);
        OpenFolderCommand = new AsyncRelayCommand(() => owner.OpenFolderAsync(this));
        CopyLinkCommand = new AsyncRelayCommand(() => owner.CopyLinkAsync(this));
        StopRecordingCommand = new AsyncRelayCommand(() => owner.StopRecordingAsync(this), () => CanStopRecording);
        _speedLimit = new SpeedLimitMenu(
            limit => owner.SetSpeedLimitAsync(this, limit),
            current => owner.AskForCustomSpeedLimitAsync(this, current));
        _speedLimit.Show(item.SpeedLimit);
    }

    public Guid Id { get; }

    public DownloadItem Item { get; private set; }

    public IAsyncRelayCommand PauseCommand { get; }

    public IAsyncRelayCommand ResumeCommand { get; }

    public IAsyncRelayCommand RemoveCommand { get; }

    public IAsyncRelayCommand OpenFileCommand { get; }

    public IAsyncRelayCommand OpenFolderCommand { get; }

    public IAsyncRelayCommand CopyLinkCommand { get; }

    /// <summary>Stops recording a live stream and saves what has been recorded.</summary>
    public IAsyncRelayCommand StopRecordingCommand { get; }

    /// <summary>This download's own speed limit: the presets and "Custom…", with the current one ticked.</summary>
    public IReadOnlyList<MenuChoice> SpeedLimitChoices => _speedLimit.Choices;

    public DownloadStatus Status => Item.Status;

    /// <summary>The finished file's actual name (it may have been numbered), otherwise the planned one.</summary>
    public string Name => Item.FinalPath is { } path ? Path.GetFileName(path) : Item.FileName;

    /// <summary>The line under the name: what went wrong, where the file comes from, or where it was saved.</summary>
    public string Detail => Item switch
    {
        { Status: DownloadStatus.Failed, Error: { } error } => error,
        { Status: DownloadStatus.Completed, FinalPath: { } path } => Path.GetDirectoryName(path) ?? path,
        { Status: DownloadStatus.Paused, WasInterrupted: true } => "Interrupted when the app closed unexpectedly. Resume to carry on.",
        { Stream: { } stream } => StreamDetail(stream),
        { Status: DownloadStatus.Paused or DownloadStatus.Queued, SupportsResume: false, DownloadedBytes: > 0 } =>
            "This server doesn't support resuming, so it will start again from the beginning.",
        _ => Item.Url.Host,
    };

    public string StatusText => Item.Status switch
    {
        DownloadStatus.Queued => "Queued",
        DownloadStatus.Downloading when Item.Stream?.Stage == StreamStage.Joining => "Joining",
        DownloadStatus.Downloading when Item.Stream?.Stage == StreamStage.Recording => "Recording",
        DownloadStatus.Downloading => "Downloading",
        DownloadStatus.Paused => Item.WasInterrupted ? "Interrupted" : "Paused",
        DownloadStatus.Completed => "Done",
        DownloadStatus.Failed => "Failed",
        _ => Item.Status.ToString(),
    };

    public double Progress => IsCompleted ? 100 : (Item.Fraction ?? 0) * 100;

    /// <summary>The size is unknown, so the bar can only show that something is happening.</summary>
    public bool IsIndeterminate => IsDownloading && Item.TotalBytes is null;

    public string PercentText => Item switch
    {
        { Status: DownloadStatus.Completed } => "100%",
        { DownloadedBytes: 0, Status: not DownloadStatus.Downloading } => "", // Not started.
        { Fraction: double fraction } => (fraction * 100).ToString("0.0", CultureInfo.CurrentCulture) + "%",
        _ => "",
    };

    public string SizeText => Item switch
    {
        { Status: DownloadStatus.Completed } => Format.Bytes(Item.TotalBytes ?? Item.DownloadedBytes),
        { Stream.Stage: StreamStage.Joining } => Format.Bytes(Item.DownloadedBytes),
        { Stream: not null, TotalBytes: long estimate, DownloadedBytes: > 0 } =>
            $"{Format.Bytes(Item.DownloadedBytes)} of ~{Format.Bytes(estimate)}", // About: worked out from the pieces so far.
        { TotalBytes: long total, DownloadedBytes: > 0 } => $"{Format.Bytes(Item.DownloadedBytes)} of {Format.Bytes(total)}",
        { TotalBytes: long total } => Format.Bytes(total),
        { DownloadedBytes: > 0 } => Format.Bytes(Item.DownloadedBytes),
        _ => "Unknown",
    };

    public string SpeedText => IsDownloading && !IsJoining ? Format.Speed(Item.BytesPerSecond) : "";

    public string LimitText => Item.SpeedLimit > 0 && !IsCompleted ? "Limit " + Format.Speed(Item.SpeedLimit) : "";

    public string TimeLeftText => IsDownloading && Item.EstimatedTimeRemaining is TimeSpan left ? Format.Duration(left) : "";

    /// <summary>When it finished, e.g. "Today, 14:32".</summary>
    public string FinishedText => Item.CompletedAt is { } at ? Format.When(at, DateTimeOffset.Now) : "";

    public string ToolTip => Item.Error is { } error ? $"{Item.Url}\n{error}" : Item.Url.ToString();

    public bool IsDownloading => Item.Status == DownloadStatus.Downloading;

    public bool IsCompleted => Item.Status == DownloadStatus.Completed;

    public bool IsFailed => Item.Status == DownloadStatus.Failed;

    public bool IsInactive => Item.Status is DownloadStatus.Paused or DownloadStatus.Queued;

    /// <summary>A live stream that is still being (or will carry on being) recorded.</summary>
    public bool IsLive => Item.Stream is { IsLive: true } && !IsCompleted;

    public bool IsJoining => IsDownloading && Item.Stream?.Stage == StreamStage.Joining;

    public bool CanStopRecording => IsLive && Item.Stream is { RecordingStopped: false };

    public bool CanPause => Item.Status is DownloadStatus.Queued or DownloadStatus.Downloading;

    public bool CanResume => Item.Status is DownloadStatus.Paused or DownloadStatus.Failed;

    public void Update(DownloadItem item)
    {
        var previous = Item;
        Item = item;
        OnPropertyChanged(string.Empty); // Every property derives from Item.

        if (item.SpeedLimit != previous.SpeedLimit)
            _speedLimit.Show(item.SpeedLimit);

        if (item.Status != previous.Status)
        {
            PauseCommand.NotifyCanExecuteChanged();
            ResumeCommand.NotifyCanExecuteChanged();
            OpenFileCommand.NotifyCanExecuteChanged();
        }

        if (item.Status != previous.Status || item.Stream?.IsLive != previous.Stream?.IsLive
            || item.Stream?.RecordingStopped != previous.Stream?.RecordingStopped)
        {
            StopRecordingCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>What a stream is doing, or where it comes from: "Stream · 720p · example.com".</summary>
    private string StreamDetail(StreamDetails stream)
    {
        string? quality = Format.StreamQuality(stream.Height, stream.FrameRate, stream.AudioOnly);
        string withQuality = quality is null ? "" : $" ({quality})";
        return (Item.Status, stream) switch
        {
            (DownloadStatus.Downloading, { Stage: StreamStage.Joining, Output: StreamOutput.Original }) => "Joining the pieces as they were sent",
            (DownloadStatus.Downloading, { Stage: StreamStage.Joining }) => "Joining the pieces into one file",
            (DownloadStatus.Downloading, { RecordingStopped: true }) => "Stopping the recording, to save what has been recorded",
            (DownloadStatus.Downloading, { Stage: StreamStage.Recording }) => $"Recording live{withQuality}. Stop recording to save it.",
            (DownloadStatus.Paused, { IsLive: true, RecordingStopped: true }) => "Recording stopped. Resume to save what was recorded.",
            (DownloadStatus.Queued, { IsLive: true, RecordingStopped: true }) => "Recording stopped: waiting to save what was recorded",
            (DownloadStatus.Paused, { IsLive: true }) =>
                "Live stream, paused: what is broadcast meanwhile is missed. Resume to carry on, or stop recording to save it.",
            _ => quality is null ? $"Stream · {Item.Url.Host}" : $"Stream · {quality} · {Item.Url.Host}",
        };
    }
}
