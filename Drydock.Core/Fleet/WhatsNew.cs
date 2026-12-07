namespace Drydock.Core.Fleet;

/// <summary>One release in CHANGELOG.md: its heading and its bullets, each joined back into one line.</summary>
public sealed record ChangelogSection(string Heading, Version? Version, IReadOnlyList<string> Items);

/// <summary>The What's new page: CHANGELOG.md as sections, and whether the player has seen the running version's.</summary>
public static class WhatsNew
{
    /// <summary>
    /// Each "## X.Y.Z" starts a section and each "- " line an item; indented lines without "- " continue the item above.
    /// The title and intro before the first heading are dropped. Newest version first; a heading that is not a version
    /// keeps its file order after those. Never throws.
    /// </summary>
    public static IReadOnlyList<ChangelogSection> Parse(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return [];

        var sections = new List<(string Heading, Version? Version, List<string> Items)>();
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                var heading = line[3..].Trim();
                sections.Add((heading, ParseVersion(heading), []));
                continue;
            }
            if (sections.Count == 0 || trimmed.Length == 0) continue;

            var items = sections[^1].Items;
            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                items.Add(trimmed[2..].Trim());
            else if (items.Count > 0 && line.Length > 0 && char.IsWhiteSpace(line[0]))
                items[^1] = items[^1] + " " + trimmed;
        }

        // OrderBy is stable, so headings that are not versions stay in file order behind the versions
        return sections
            .Select((s, i) => (s, i))
            .OrderBy(x => x.s.Version is null ? 1 : 0)
            .ThenByDescending(x => x.s.Version)
            .ThenBy(x => x.i)
            .Select(x => new ChangelogSection(x.s.Heading, x.s.Version, x.s.Items))
            .ToList();
    }

    /// <summary>True until the player has opened What's new on this version; a missing or unreadable mark counts as unseen.</summary>
    public static bool HasUnseen(string? lastSeen, Version current)
    {
        var seen = ParseVersion(lastSeen);
        return seen is null || Three(seen) < Three(current);
    }

    // the assembly version carries a fourth part the changelog never uses
    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    private static Version? ParseVersion(string? text) =>
        Version.TryParse(text?.Trim(), out var v) ? v : null;
}
