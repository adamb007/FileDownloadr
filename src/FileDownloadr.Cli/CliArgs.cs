using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Cli;

internal sealed class CliArgs
{
    public Uri? Url { get; private set; }

    public string? OutputDirectory { get; private set; }

    public string? FileName { get; private set; }

    public int Connections { get; private set; } = DownloadRequest.DefaultConnections;

    public bool List { get; private set; }

    public bool Cancel { get; private set; }

    /// <summary>Returns false with a null error when help was requested.</summary>
    public static bool TryParse(string[] args, out CliArgs result, out string? error)
    {
        result = new CliArgs();
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;

            switch (arg)
            {
                case "-h" or "--help" or "/?":
                    return false;
                case "--cancel":
                    result.Cancel = true;
                    break;
                case "--list":
                    result.List = true;
                    break;
                case "-o" or "--output":
                    result.OutputDirectory = Next();
                    if (result.OutputDirectory is null)
                        return Fail(out error, "--output needs a folder.");
                    break;
                case "-n" or "--name":
                    result.FileName = Next();
                    if (result.FileName is null)
                        return Fail(out error, "--name needs a file name.");
                    break;
                case "-c" or "--connections":
                    if (!int.TryParse(Next(), out int connections) || connections is < 1 or > DownloadRequest.MaxAllowedConnections)
                        return Fail(out error, $"--connections must be between 1 and {DownloadRequest.MaxAllowedConnections}.");
                    result.Connections = connections;
                    break;
                default:
                    if (result.Url is not null)
                        return Fail(out error, $"Unexpected argument: {arg}");
                    if (!Uri.TryCreate(arg, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                        return Fail(out error, $"Not a valid http(s) URL: {arg}");
                    result.Url = url;
                    break;
            }
        }

        if (result.List && result.Cancel)
            return Fail(out error, "Use either --list or --cancel, not both.");
        if (result.Cancel && result.Url is null)
            return Fail(out error, "--cancel needs the URL of the download to cancel.");
        if (!result.List && result.Url is null)
            return Fail(out error, args.Length == 0 ? null : "Please give a URL to download.");

        return true;
    }

    private static bool Fail(out string? error, string? message)
    {
        error = message;
        return false;
    }
}
