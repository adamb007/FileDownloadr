using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Services;
using FileDownloadr.Core.Browser;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Streams;

namespace FileDownloadr.App.ViewModels;

/// <summary>
/// The Add Download dialog. Adding checks the file on the server first, so problems such as a broken link are
/// shown here, while the user can still fix the link. A stream link (HLS) offered in several qualities shows them,
/// and is added once one is chosen and Add is clicked again.
/// </summary>
public sealed partial class AddDownloadViewModel : ObservableObject
{
    private readonly DownloadManager _manager;
    private readonly IDialogs _dialogs;
    private readonly AppSettings _settings;
    private CancellationTokenSource? _checking;
    private TaskCompletionSource<StreamQuality>? _choosing;
    private BrowserDownload? _fromBrowser;

    public AddDownloadViewModel(DownloadManager manager, IDialogs dialogs, AppSettings settings, string? url)
    {
        _manager = manager;
        _dialogs = dialogs;
        _settings = settings;
        Url = url ?? "";
        Folder = settings.DownloadFolder;
        Connections = settings.Connections;
    }

    /// <summary>
    /// A download handed over by the browser: its link and the name the browser gave it, with its size and page shown.
    /// Its cookies and other headers are sent as long as the link stays on the same site.
    /// </summary>
    public static AddDownloadViewModel FromBrowser(DownloadManager manager, IDialogs dialogs, AppSettings settings, BrowserDownload download)
    {
        var add = new AddDownloadViewModel(manager, dialogs, settings, download.Url.AbsoluteUri)
        {
            FileName = download.FileName ?? VideoName(download) ?? "",
            _fromBrowser = download,
        };

        var site = download.Page ?? (download.Headers.TryGetValue("Referer", out string? referrer) ? new Uri(referrer) : null);
        string?[] details = [download.Size is { } size ? Format.Bytes(size) : null, site is null ? null : $"from {site.Host}"];
        add.Details = details.Any(d => d is not null) ? string.Join(", ", details.OfType<string>()) : null;
        return add;
    }

    /// <summary>
    /// A video from the page's button is named after the page, as its address rarely says what it is (such as
    /// master.m3u8): the title with a file's own extension, or none for a stream (it gets one from its codecs). Slashes
    /// would be read as folders, so they become dashes.
    /// </summary>
    internal static string? VideoName(BrowserDownload download)
    {
        if (download.Source != BrowserDownloadSource.Media || download.PageTitle is not { } title)
            return null;

        string name = title.Replace('/', '-').Replace('\\', '-').Trim();
        string extension = Path.GetExtension(download.Url.AbsolutePath);
        bool isStream = Core.Streams.Hls.HlsLinks.IsPlaylistLink(download.Url) || Core.Streams.Dash.DashLinks.IsManifestLink(download.Url);
        return isStream || extension.Length is 0 or > 6 || name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? name
            : name + extension.ToLowerInvariant();
    }

    /// <summary>What the browser said about a download it handed over, such as "12.3 MB, from example.com".</summary>
    public string? Details { get; private set; }

    /// <summary>Take a stream's best quality without asking, for a download added without showing the dialog.</summary>
    public bool ChooseBestQuality { get; set; }

    /// <summary>Asks the window to close.</summary>
    public event EventHandler? CloseRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FolderHint))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial string Url { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FolderHint))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial string Folder { get; set; }

    /// <summary>Optional; otherwise the name comes from the server or the link.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FolderHint))]
    public partial string FileName { get; set; } = "";

    [ObservableProperty]
    public partial int Connections { get; set; }

    [ObservableProperty]
    public partial bool StartNow { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial bool IsChecking { get; private set; }

    /// <summary>A stream's qualities are shown, waiting for one to be chosen and Add clicked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial bool IsChoosingQuality { get; private set; }

    /// <summary>The qualities a stream is offered in, best first; empty until a stream link has been checked.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<QualityChoice> Qualities { get; private set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial QualityChoice? SelectedQuality { get; set; }

    /// <summary>The link and options can be changed: not while it's being checked or a quality is being chosen for it.</summary>
    public bool CanEdit => !IsChecking && !IsChoosingQuality;

    [ObservableProperty]
    public partial string? Error { get; private set; }

    public static int MaxConnections => DownloadRequest.MaxAllowedConnections;

    /// <summary>
    /// Under the folder, when downloads there are sorted by type: the subfolder this one looks likely to go in, from
    /// its name or link (the server may still name it otherwise). Empty when the file goes in the folder itself.
    /// </summary>
    public string FolderHint
    {
        get
        {
            if (_settings.SubfolderChooser(Folder) is not { } choose)
                return "";
            string? name = !string.IsNullOrWhiteSpace(FileName) ? FileName.Trim()
                : TryParseUrl(Url.Trim(), out var url) ? Uri.UnescapeDataString(url.Segments[^1]) : null;
            return name is not null && choose(name) is { } subfolder
                ? $"Goes in the {subfolder} subfolder (sorted by type)"
                : "Sorted into a subfolder by type, if it has one";
        }
    }

    /// <summary>The download that was added, once it has been.</summary>
    public DownloadItem? Added { get; private set; }

    /// <summary>Returns the text as a link if it's a single http(s) URL, as when copied from a browser.</summary>
    public static string? AsDownloadLink(string? text)
    {
        text = text?.Trim();
        return !string.IsNullOrEmpty(text) && !text.Any(char.IsWhiteSpace) && TryParseUrl(text, out _) ? text : null;
    }

    // Concurrent, because Add is clicked again to choose a stream's quality while the first click is still adding.
    [RelayCommand(CanExecute = nameof(CanAdd), AllowConcurrentExecutions = true)]
    private async Task AddAsync()
    {
        if (_choosing is { } choosing)
        {
            if (SelectedQuality is { } quality)
                choosing.TrySetResult(quality.Variant);
            return;
        }

        if (!TryParseUrl(Url.Trim(), out var url))
        {
            Error = "Enter a link that starts with http:// or https://";
            return;
        }

        Error = null;
        IsChecking = true;
        using var checking = new CancellationTokenSource();
        _checking = checking;
        // The engine asks its questions from a background thread; dialogs and what the window shows belong to this one.
        var ui = SynchronizationContext.Current;
        try
        {
            Added = await _manager.AddAsync(
                new DownloadRequest
                {
                    Url = url,
                    DestinationDirectory = Folder.Trim(),
                    FileName = string.IsNullOrWhiteSpace(FileName) ? null : FileName.Trim(),
                    ChooseSubfolder = _settings.SubfolderChooser(Folder.Trim()),
                    WhenFileExists = WhenFileExists(ui),
                    ChooseStreamQuality = ChooseBestQuality
                        ? (variants, _) => Task.FromResult(variants[0])
                        : (variants, ct) => OnUiAsync(ui, () => ChooseQualityAsync(variants, ct)),
                    Headers = BrowserHeadersFor(url),
                    StreamOutput = _settings.StreamOutput,
                    Subtitles = _settings.Subtitles,
                    MaxConnections = Math.Clamp(Connections, 1, DownloadRequest.MaxAllowedConnections),
                },
                StartNow,
                checking.Token);
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (checking.IsCancellationRequested)
        {
            // The user cancelled; the dialog is closing.
        }
        catch (NotAddedException)
        {
            Error = "Not added, so the file already there is kept. Change the file name to add it alongside.";
        }
        catch (DownloadException ex)
        {
            Error = ex.Message;
        }
        catch (HttpRequestException ex)
        {
            Error = $"Couldn't connect to the server: {ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Error = ex.Message;
        }
        finally
        {
            _checking = null;
            IsChecking = false;
            Qualities = [];
            SelectedQuality = null;
        }
    }

    /// <summary>
    /// The browser's cookies and headers, for a link still on the site the browser gave (a different one mustn't get
    /// that site's cookies); none if the link was changed to another site or didn't come from the browser.
    /// </summary>
    private IReadOnlyDictionary<string, string>? BrowserHeadersFor(Uri url) =>
        _fromBrowser is { } browser && string.Equals(url.IdnHost, browser.Url.IdnHost, StringComparison.OrdinalIgnoreCase)
            && url.Port == browser.Url.Port
            ? browser.Headers
            : null;

    /// <summary>Shows a stream's qualities and waits for one to be chosen (Add clicked) or the dialog to be cancelled.</summary>
    private async Task<StreamQuality> ChooseQualityAsync(IReadOnlyList<StreamQuality> variants, CancellationToken cancellationToken)
    {
        var choosing = new TaskCompletionSource<StreamQuality>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cancelled = cancellationToken.Register(() => choosing.TrySetCanceled(cancellationToken));
        Qualities = QualityChoice.For(variants);
        SelectedQuality = Qualities.FirstOrDefault();
        _choosing = choosing;
        IsChecking = false;
        IsChoosingQuality = true;
        try
        {
            return await choosing.Task;
        }
        finally
        {
            _choosing = null;
            IsChoosingQuality = false;
            IsChecking = true;
        }
    }

    /// <summary>Runs <paramref name="ask"/> on the UI thread (<paramref name="ui"/>), or straight away when there isn't one.</summary>
    private static Task<T> OnUiAsync<T>(SynchronizationContext? ui, Func<Task<T>> ask)
    {
        if (ui is null || SynchronizationContext.Current == ui)
            return ask();

        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(async _ =>
        {
            try
            {
                done.SetResult(await ask());
            }
            catch (Exception ex)
            {
                done.SetException(ex); // Even a cancellation, so its own type (such as NotAddedException) comes through.
            }
        }, null);
        return done.Task;
    }

    /// <summary>What to do if the file's name is already taken in its folder: as the settings say, perhaps asking.</summary>
    private Func<string, CancellationToken, Task<FileExistsAction>>? WhenFileExists(SynchronizationContext? ui) => _settings.IfFileExists switch
    {
        FileExistsPreference.Replace => (_, _) => Task.FromResult(FileExistsAction.Replace),
        FileExistsPreference.Ask => (path, ct) => OnUiAsync(ui, () => AskWhetherToReplaceAsync(path, ct)),
        _ => null,
    };

    private async Task<FileExistsAction> AskWhetherToReplaceAsync(string path, CancellationToken cancellationToken)
    {
        string name = Path.GetFileName(path);
        string folder = Path.GetDirectoryName(path)!;
        string newName = Path.GetFileName(FilePaths.GetAvailablePath(folder, name));
        int answer = await _dialogs.ChooseAsync(
            "File already exists",
            $"“{name}” is already in {folder}.\n\nReplace it with this download, or keep both and save this one as “{newName}”?",
            ["Replace", "Keep both"]);
        cancellationToken.ThrowIfCancellationRequested();
        return answer switch
        {
            0 => FileExistsAction.Replace,
            1 => FileExistsAction.Rename,
            _ => throw new NotAddedException(),
        };
    }

    /// <summary>The user chose not to add a download whose name is already taken.</summary>
    private sealed class NotAddedException : OperationCanceledException;

    private bool CanAdd() => IsChoosingQuality
        ? SelectedQuality is not null
        : !IsChecking && !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(Folder);

    [RelayCommand]
    private void Cancel()
    {
        _checking?.Cancel();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await _dialogs.PickFolderAsync("Save downloads to", Folder) is { } folder)
            Folder = folder;
    }

    private static bool TryParseUrl(string text, out Uri url) =>
        Uri.TryCreate(text, UriKind.Absolute, out url!) && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);
}
