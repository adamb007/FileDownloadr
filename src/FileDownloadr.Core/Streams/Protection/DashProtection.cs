using System.Xml;

namespace FileDownloadr.Core.Streams.Protection;

/// <summary>The DASH rules: any <c>ContentProtection</c> element (or other DRM signalling) in the manifest.</summary>
internal static class DashProtection
{
    private const string XLinkNamespace = "http://www.w3.org/1999/xlink";

    public static ProtectionCheck Check(string manifest)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

        try
        {
            using var reader = XmlReader.Create(new StringReader(manifest), settings);
            bool sawRoot = false;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                    continue;

                if (!sawRoot)
                {
                    if (reader.LocalName != "MPD")
                        return ProtectionCheck.Uncertain("This isn't a DASH manifest.");
                    sawRoot = true;
                }

                if (Is(reader.LocalName, "ContentProtection"))
                {
                    string? scheme = reader.GetAttribute("schemeIdUri");
                    return ProtectionCheck.Protected(
                        $"The manifest has a ContentProtection element{DrmSystems.Describe(scheme)}" +
                        (scheme is null ? "." : $" (schemeIdUri \"{scheme}\")."));
                }

                if (Is(reader.LocalName, "pssh"))
                    return ProtectionCheck.Protected("The manifest carries DRM initialisation data (pssh).");

                if (CheckAttributes(reader) is { } found)
                    return found;
            }

            return sawRoot ? ProtectionCheck.Clear : ProtectionCheck.Uncertain("The manifest is empty.");
        }
        catch (XmlException ex)
        {
            return ProtectionCheck.Uncertain($"The manifest couldn't be read: {ex.Message}");
        }
    }

    private static ProtectionCheck? CheckAttributes(XmlReader reader)
    {
        if (!reader.MoveToFirstAttribute())
            return null;
        try
        {
            do
            {
                if (Is(reader.LocalName, "default_KID"))
                    return ProtectionCheck.Protected("The manifest gives an encryption key ID (default_KID).");
                if (reader.NamespaceURI == XLinkNamespace && reader.LocalName == "href")
                    return ProtectionCheck.Uncertain("Part of the manifest is loaded from elsewhere (xlink), so it can't all be checked.");
            }
            while (reader.MoveToNextAttribute());
            return null;
        }
        finally
        {
            reader.MoveToElement();
        }
    }

    private static bool Is(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
}
