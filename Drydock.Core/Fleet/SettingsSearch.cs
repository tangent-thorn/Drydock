namespace Drydock.Core.Fleet;

/// <summary>The settings window's search: a row shows when every word of the query is in its section title, label or help line.</summary>
public static class SettingsSearch
{
    /// <summary>True when the query is empty or each of its words appears, ignoring case, in at least one of the texts.</summary>
    public static bool Matches(string? query, params string?[] texts)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        foreach (var word in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var found = false;
            foreach (var text in texts)
            {
                if (text is not null && text.Contains(word, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        return true;
    }
}
