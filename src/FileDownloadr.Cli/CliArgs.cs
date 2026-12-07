using System.Globalization;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Cli;

internal sealed class CliArgs
{
    public Uri? Url { get; private set; }

    public string? OutputDirectory { get; private set; }

    public string? FileName { get; private set; }

    public int Connections { get; private set; } = DownloadRequest.DefaultConnections;

    /// <summary>Speed limit in bytes per second; 0 means unlimited.</summary>
    public long SpeedLimit { get; private set; }

    public bool List { get; private set; }

    public bool Cancel { get; private set; }

    /// <summary>For live streams: stop recording after this many seconds.</summary>
    public int? RecordSeconds { get; private set; }

    /// <summary>For streams: the tallest picture wanted, such as 720.</summary>
    public int? MaxHeight { get; private set; }

    /// <summary>For streams: save the pieces joined as they are, in the stream's own format, instead of remuxing them.</summary>
    public bool KeepFormat { get; private set; }

    /// <summary>For streams: save the subtitles beside the file, as sent or as SubRip.</summary>
    public FileDownloadr.Core.Streams.Subtitles.SubtitleOutput Subtitles { get; private set; }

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
                case "--keep-format":
                    result.KeepFormat = true;
                    break;
                case "--subtitles":
                    result.Subtitles = FileDownloadr.Core.Streams.Subtitles.SubtitleOutput.AsSent;
                    break;
                case "--subtitles-srt":
                    result.Subtitles = FileDownloadr.Core.Streams.Subtitles.SubtitleOutput.Srt;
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
                case "--record-seconds":
                    if (!int.TryParse(Next(), out int seconds) || seconds < 1)
                        return Fail(out error, "--record-seconds needs a number of seconds such as 30.");
                    result.RecordSeconds = seconds;
                    break;
                case "--max-height":
                    if (!int.TryParse(Next(), out int height) || height < 1)
                        return Fail(out error, "--max-height needs a picture height such as 720.");
                    result.MaxHeight = height;
                    break;
                case "-l" or "--limit":
                    if (!TryParseSpeed(Next(), out long limit))
                        return Fail(out error, "--limit needs a speed such as 500K or 2M (bytes per second).");
                    result.SpeedLimit = limit;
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

    /// <summary>
    /// Parses a speed in bytes per second such as 500K, 2M or 1.5MB/s (K, M and G are powers of 1024).
    /// </summary>
    internal static bool TryParseSpeed(string? text, out long bytesPerSecond)
    {
        bytesPerSecond = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        text = text.Trim();
        if (text.EndsWith("/s", StringComparison.OrdinalIgnoreCase))
            text = text[..^2];
        if (text.EndsWith('B') || text.EndsWith('b'))
            text = text[..^1];

        double multiplier = 1;
        if (text.Length > 0 && char.ToUpperInvariant(text[^1]) is 'K' or 'M' or 'G')
        {
            multiplier = char.ToUpperInvariant(text[^1]) switch { 'K' => 1024d, 'M' => 1024d * 1024, _ => 1024d * 1024 * 1024 };
            text = text[..^1];
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || value <= 0 || value * multiplier >= long.MaxValue)
            return false;
        bytesPerSecond = Math.Max(1, (long)(value * multiplier));
        return true;
    }

    private static bool Fail(out string? error, string? message)
    {
        error = message;
        return false;
    }
}
