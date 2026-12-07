namespace FileDownloadr.Core.Streams.Hls;

/// <summary>HLS attribute lists, shared by the protection check and the playlist reader so both read keys alike.</summary>
internal static class HlsAttributes
{
    /// <summary>
    /// Reads an attribute list (<c>NAME=value,NAME="quoted, value"</c>). Fails on anything malformed or repeated, as
    /// a reader could otherwise disagree with a player about what the key is. Names are matched whatever their case.
    /// </summary>
    public static bool TryParse(string text, out Dictionary<string, string> attributes)
    {
        attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < text.Length)
        {
            int equals = text.IndexOf('=', i);
            if (equals < 0)
                return text[i..].Trim().Length == 0;
            string name = text[i..equals].Trim();
            if (name.Length == 0 || name.Contains(',') || name.Contains('"'))
                return false;

            i = equals + 1;
            while (i < text.Length && text[i] is ' ' or '\t')
                i++;

            string value;
            if (i < text.Length && text[i] == '"')
            {
                int close = text.IndexOf('"', i + 1);
                if (close < 0)
                    return false;
                value = text[(i + 1)..close];
                i = close + 1;
                while (i < text.Length && text[i] is ' ' or '\t')
                    i++;
                if (i < text.Length)
                {
                    if (text[i] != ',')
                        return false;
                    i++;
                }
            }
            else
            {
                int comma = text.IndexOf(',', i);
                int end = comma < 0 ? text.Length : comma;
                value = text[i..end].Trim();
                if (value.Contains('"'))
                    return false;
                i = comma < 0 ? text.Length : comma + 1;
            }

            if (!attributes.TryAdd(name, value))
                return false;
        }

        return true;
    }
}
