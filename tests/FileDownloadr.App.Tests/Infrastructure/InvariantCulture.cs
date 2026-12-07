using System.Globalization;

namespace FileDownloadr.App.Tests.Infrastructure;

/// <summary>Formats numbers the same way whatever the computer's language, until disposed.</summary>
internal sealed class InvariantCulture : IDisposable
{
    private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

    public InvariantCulture() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

    public void Dispose() => CultureInfo.CurrentCulture = _previous;
}
