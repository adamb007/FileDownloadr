using System.Security.Cryptography;
using System.Text;

namespace FileDownloadr.Core.Browser;

/// <summary>
/// Names for the pipes between FileDownloadr's own programs (a second copy of the app, the browser host). Pipe names
/// are shared by every user of the computer, so each user gets their own; the pipes are also opened with
/// <see cref="System.IO.Pipes.PipeOptions.CurrentUserOnly"/>.
/// </summary>
public static class LocalPipes
{
    public static string NameFor(string name) => $"FileDownloadr.{name}.{UserTag}";

    private static string UserTag { get; } = Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{Environment.UserDomainName}\\{Environment.UserName}")))[..16];
}
