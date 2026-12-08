using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileDownloadr.Core.Browser;

/// <summary>How a download reached the app from the browser.</summary>
public enum BrowserDownloadSource
{
    /// <summary>A download the browser started, taken over by the extension.</summary>
    Download,

    /// <summary>A link the user asked to download (from the page's menu).</summary>
    Link,

    /// <summary>A video or audio on a page (the button beside it).</summary>
    Media,
}

public enum BrowserReplyStatus
{
    /// <summary>The app has it; the browser does nothing more.</summary>
    Accepted,

    /// <summary>The app doesn't want it (switched off, or a site it ignores); the browser downloads it itself.</summary>
    Declined,

    /// <summary>Something went wrong; the browser downloads it itself.</summary>
    Failed,
}

/// <summary>
/// The messages between the browser extension and the app (passed on unchanged by the browser host). Each is a JSON
/// object with a <c>type</c> and an <c>id</c> the reply repeats:
/// <list type="bullet">
/// <item><c>hello</c>: answered by the host itself with <c>protocol</c> and <c>version</c>, without starting the app.</item>
/// <item><c>download</c>: a <see cref="BrowserDownload"/>, answered with a <c>result</c> carrying a <see cref="BrowserReplyStatus"/>
/// and perhaps a <c>message</c>.</item>
/// </list>
/// Anything the app doesn't understand is answered with a failed <c>result</c>, so an extension newer than the app falls back
/// to the browser. Everything from the browser is checked here as untrusted: any program of the same user can open the pipe.
/// </summary>
public static class BrowserMessages
{
    /// <summary>Raised when a message changes in a way older extensions or apps can't follow.</summary>
    public const int Protocol = 1;

    public const string HelloType = "hello";
    public const string DownloadType = "download";
    public const string ResultType = "result";

    internal const int MaxIdLength = 128;

    internal static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>A message's type and id, read without trusting the rest: null where it isn't a JSON object, or they aren't short strings.</summary>
    public static (string? Type, string? Id) Peek(ReadOnlyMemory<byte> message)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (null, null);
            return (ShortString(document.RootElement, "type"), ShortString(document.RootElement, "id"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? ShortString(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: <= MaxIdLength } text
            ? text
            : null;
}

/// <summary>A download handed over by the browser, checked: a web link, and only headers that are safe to send again.</summary>
public sealed record BrowserDownload
{
    private const int MaxHeaders = 64;
    private const int MaxTextLength = 1024;

    /// <summary>Headers the engine sets itself, or that only make sense for the browser's own connection.</summary>
    private static readonly HashSet<string> NotPassedOn = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authorization", "Transfer-Encoding", "TE",
        "Trailer", "Upgrade", "Expect", "Content-Length", "Content-Type", "Accept-Encoding", "Range", "If-Range",
        "If-Match", "If-None-Match", "If-Modified-Since", "If-Unmodified-Since",
    };

    public required Uri Url { get; init; }

    /// <summary>To send with every request: the browser's headers that are safe to repeat, <c>Cookie</c> and <c>Referer</c>.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>The name the browser would have saved it as.</summary>
    public string? FileName { get; init; }

    public long? Size { get; init; }

    public string? MimeType { get; init; }

    /// <summary>The page it came from.</summary>
    public Uri? Page { get; init; }

    public string? PageTitle { get; init; }

    public BrowserDownloadSource Source { get; init; }

    /// <summary>Keys held when the download was started, for the bypass key (<see cref="BrowserRules.BypassKey"/>).</summary>
    public BrowserKeys Keys { get; init; }

    /// <summary>Reads a <c>download</c> message.</summary>
    /// <exception cref="InvalidDataException">It isn't one, or its link isn't a web link.</exception>
    public static BrowserDownload Parse(ReadOnlyMemory<byte> message)
    {
        Sent? sent;
        try
        {
            sent = JsonSerializer.Deserialize<Sent>(message.Span, BrowserMessages.Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The download's details couldn't be read.", ex);
        }

        if (sent is null || sent.Type != BrowserMessages.DownloadType)
            throw new InvalidDataException("This isn't a download.");
        var url = WebLink(sent.Url) ?? throw new InvalidDataException("The download's link isn't a web link.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in sent.Headers ?? [])
        {
            if (headers.Count < MaxHeaders && IsToken(name) && !NotPassedOn.Contains(name) && value is not null && IsValue(value))
                headers[name] = value.Trim();
        }

        // The extension reads cookies separately (the request's own header may not show them), so they come first.
        if (sent.Cookies is not null)
        {
            headers.Remove("Cookie");
            if (Cookies(sent.Cookies) is { } cookies)
                headers["Cookie"] = cookies;
        }

        if (sent.Referrer is not null)
        {
            headers.Remove("Referer");
            if (WebLink(sent.Referrer) is { } referrer)
                headers["Referer"] = referrer.AbsoluteUri;
        }

        return new BrowserDownload
        {
            Url = url,
            Headers = headers,
            FileName = Text(sent.FileName),
            Size = sent.FileSize is >= 0 ? sent.FileSize : null,
            MimeType = sent.MimeType is { Length: <= 255 } mime && IsValue(mime) ? mime.Trim() : null,
            Page = WebLink(sent.PageUrl),
            PageTitle = Text(sent.PageTitle),
            Source = sent.Source ?? BrowserDownloadSource.Download,
            Keys = HeldKeys(sent.Keys),
        };
    }

    private static BrowserKeys HeldKeys(string?[]? keys) => (keys ?? []).Aggregate(BrowserKeys.None, (held, key) => held | key switch
    {
        "alt" => BrowserKeys.Alt,
        "ctrl" => BrowserKeys.Ctrl,
        "shift" => BrowserKeys.Shift,
        _ => BrowserKeys.None, // Such as a key a newer extension knows about.
    });

    private static Uri? WebLink(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;

    private static string? Text(string? text)
    {
        string? trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > MaxTextLength ? trimmed[..MaxTextLength] : trimmed;
    }

    /// <summary>Keeps the cookies that can be sent; one that can't (such as with characters outside ASCII) is left out alone.</summary>
    private static string? Cookies(string cookies)
    {
        var kept = cookies.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => pair.IndexOf('=') > 0 && IsValue(pair));
        string joined = string.Join("; ", kept);
        return joined.Length == 0 ? null : joined;
    }

    /// <summary>A header name (RFC 9110 token).</summary>
    private static bool IsToken(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    /// <summary>A header value the engine can send: printable ASCII and tabs, so it can't add a line of its own.</summary>
    private static bool IsValue(string value) => value.All(c => c == '\t' || c is >= ' ' and <= '~');

    private sealed record Sent(
        string? Type,
        string? Url,
        string? Referrer,
        string? Cookies,
        Dictionary<string, string?>? Headers,
        string? FileName,
        long? FileSize,
        string? MimeType,
        string? PageUrl,
        string? PageTitle,
        BrowserDownloadSource? Source,
        string?[]? Keys);
}

/// <summary>The app's (or the host's) answer to a message.</summary>
public sealed record BrowserReply
{
    public required string Type { get; init; }

    public string? Id { get; init; }

    public BrowserReplyStatus? Status { get; init; }

    /// <summary>Why it was declined or failed, for the extension to show.</summary>
    public string? Message { get; init; }

    public int? Protocol { get; init; }

    public string? Version { get; init; }

    public static BrowserReply Result(string? id, BrowserReplyStatus status, string? message = null) =>
        new() { Type = BrowserMessages.ResultType, Id = id, Status = status, Message = message };

    public static BrowserReply Hello(string? id, string version) =>
        new() { Type = BrowserMessages.HelloType, Id = id, Protocol = BrowserMessages.Protocol, Version = version };

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, BrowserMessages.Json);

    /// <exception cref="InvalidDataException">It isn't a reply.</exception>
    public static BrowserReply Parse(ReadOnlyMemory<byte> message)
    {
        try
        {
            return JsonSerializer.Deserialize<BrowserReply>(message.Span, BrowserMessages.Json)
                ?? throw new InvalidDataException("The reply is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The reply couldn't be read.", ex);
        }
    }
}
