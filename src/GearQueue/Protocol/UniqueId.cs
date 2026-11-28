namespace GearQueue.Protocol;

/// <summary>
/// Encodes the user unique ID and the optional batch key into the single gearman unique ID: <c>uniqueId|batchKey</c>.
/// '|' inside either part is escaped as %7C and '%' as %25, so decoding always returns the original values.
/// </summary>
internal static class UniqueId
{
    private const char Delimiter = '|';

    internal static string Create(string uniqueId, string? batchKey)
    {
        if (string.IsNullOrWhiteSpace(batchKey))
        {
            return Escape(uniqueId);
        }
        
        return $"{Escape(uniqueId)}{Delimiter}{Escape(batchKey)}";
    }

    internal static (string UniqueId, string? BatchKey) Decode(string uniqueId)
    {
        // The unique id is always included, if it contains a delimiter then the second part is the batch key
        var delimiterIndex = uniqueId.IndexOf(Delimiter);

        if (delimiterIndex >= 0)
        {
            return (Unescape(uniqueId[..delimiterIndex]), Unescape(uniqueId[(delimiterIndex + 1)..]));
        }

        return (Unescape(uniqueId), null);
    }

    // '%' is escaped first so that an escaped delimiter can never be confused with literal text
    private static string Escape(string value) =>
        value.Contains('%') || value.Contains(Delimiter)
            ? value.Replace("%", "%25").Replace("|", "%7C")
            : value;

    private static string Unescape(string value) =>
        value.Contains('%')
            ? value.Replace("%7C", "|").Replace("%25", "%")
            : value;
}
