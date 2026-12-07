using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Streams;

/// <summary>What the content-protection check found.</summary>
public enum ProtectionStatus
{
    /// <summary>No protection found, and everything needed to tell was there. The only result that allows a download.</summary>
    Clear,

    /// <summary>DRM found.</summary>
    Protected,

    /// <summary>The check couldn't tell (unreadable, unexpected or incomplete). Refused exactly like <see cref="Protected"/>.</summary>
    Uncertain,
}

/// <summary>The result of the content-protection check, with the reason for anything but <see cref="ProtectionStatus.Clear"/>.</summary>
public sealed record ProtectionCheck(ProtectionStatus Status, string Reason)
{
    public static ProtectionCheck Clear { get; } = new(ProtectionStatus.Clear, "No content protection found.");

    /// <summary>True only when no protection was found; anything else must be refused.</summary>
    public bool IsAllowed => Status == ProtectionStatus.Clear;

    internal static ProtectionCheck Protected(string reason) => new(ProtectionStatus.Protected, reason);

    internal static ProtectionCheck Uncertain(string reason) => new(ProtectionStatus.Uncertain, reason);
}

/// <summary>A stream was refused because it is, or may be, DRM-protected. Never retried, and there is no way around it.</summary>
public sealed class ContentProtectedException(ProtectionCheck check) : DownloadException(MessageFor(check))
{
    public const string ProtectedMessage = "This stream is DRM-protected and can't be downloaded.";
    public const string UncertainMessage = "This stream may be DRM-protected, so it can't be downloaded.";

    /// <summary>What the check found, including the reason (for logs and details, not instead of the message).</summary>
    public ProtectionCheck Check { get; } = check;

    private static string MessageFor(ProtectionCheck check) =>
        check.Status == ProtectionStatus.Protected ? ProtectedMessage : UncertainMessage;
}
