using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Services;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Queue;

namespace FileDownloadr.App.ViewModels;

/// <summary>
/// The Add Download dialog. Adding checks the file on the server first, so problems such as a broken link are
/// shown here, while the user can still fix the link.
/// </summary>
public sealed partial class AddDownloadViewModel : ObservableObject
{
    private readonly DownloadManager _manager;
    private readonly IDialogs _dialogs;
    private readonly AppSettings _settings;
    private CancellationTokenSource? _checking;

    public AddDownloadViewModel(DownloadManager manager, IDialogs dialogs, AppSettings settings, string? url)
    {
        _manager = manager;
        _dialogs = dialogs;
        _settings = settings;
        Url = url ?? "";
        Folder = settings.DownloadFolder;
        Connections = settings.Connections;
    }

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
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial bool IsChecking { get; private set; }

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

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddAsync()
    {
        if (!TryParseUrl(Url.Trim(), out var url))
        {
            Error = "Enter a link that starts with http:// or https://";
            return;
        }

        Error = null;
        IsChecking = true;
        using var checking = new CancellationTokenSource();
        _checking = checking;
        try
        {
            Added = await _manager.AddAsync(
                new DownloadRequest
                {
                    Url = url,
                    DestinationDirectory = Folder.Trim(),
                    FileName = string.IsNullOrWhiteSpace(FileName) ? null : FileName.Trim(),
                    ChooseSubfolder = _settings.SubfolderChooser(Folder.Trim()),
                    WhenFileExists = WhenFileExists(),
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
        }
    }

    /// <summary>What to do if the file's name is already taken in its folder: as the settings say, perhaps asking.</summary>
    private Func<string, CancellationToken, Task<FileExistsAction>>? WhenFileExists() => _settings.IfFileExists switch
    {
        FileExistsPreference.Replace => (_, _) => Task.FromResult(FileExistsAction.Replace),
        FileExistsPreference.Ask => AskWhetherToReplaceAsync,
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

    private bool CanAdd() => !IsChecking && !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(Folder);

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
