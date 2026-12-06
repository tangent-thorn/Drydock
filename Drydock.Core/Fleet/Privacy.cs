using System.Text;
using Drydock.Core.Sources;

namespace Drydock.Core.Fleet;

/// <summary>
/// Privacy mode's stand-ins ("Character 1", "World A", "FC 1", "Submarine 1") for every name in the reads. The numbers
/// follow stable ids (content id, FC id, hull id) and the real names, never the order a file lists them in, so a name
/// keeps its stand-in across refreshes, recomputes and pages. Only what is shown goes through it: the reads the next
/// recompute starts from and the saved ticks keep the real names.
/// </summary>
public sealed class NameMask
{
    private readonly Dictionary<string, string> characters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> worlds = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, string> companies = [];
    // tags of fleets whose FC id is unknown, both here and through their character
    private readonly Dictionary<string, string> tags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ulong> fcByCharacter = new(StringComparer.Ordinal);
    // submarine names are only unique within a character, and Drydock matches them that way
    private readonly Dictionary<(string Character, string Submarine), string> submarines = [];
    private readonly Dictionary<string, string> realKeys = new(StringComparer.Ordinal);

    /// <summary>For a world a saved tick names but no read carries: such a tick can only match by name.</summary>
    public const string UnknownWorld = "World ?";

    private NameMask() { }

    public static NameMask Of(SourceInputs raw)
    {
        var m = new NameMask();
        var ar = raw.AutoRetainer?.Characters ?? [];
        var fleets = raw.Fleet?.Fleets ?? [];
        var loot = raw.Loot?.Rows ?? [];

        // a name on two worlds takes its lowest content id; an unknown id (0) goes after the known ones
        var arNames = ar.GroupBy(c => c.Name, StringComparer.Ordinal)
            .Select(g => (Name: g.Key, Cid: g.Min(c => c.Cid == 0 ? ulong.MaxValue : c.Cid)))
            .OrderBy(x => x.Cid).ThenBy(x => x.Name, StringComparer.Ordinal)
            .Select(x => x.Name)
            .ToList();
        var known = arNames.ToHashSet(StringComparer.Ordinal);
        var others = fleets.Select(f => f.CharacterName).Concat(loot.Select(r => r.CharacterName))
            .Where(n => n.Length > 0 && !known.Contains(n))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        Number(m.characters, arNames.Concat(others), i => "Character " + i);

        Number(m.worlds,
            ar.Select(c => c.World).Concat(fleets.Select(f => f.World)).Where(w => w.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            i => "World " + Letters(i));

        foreach (var c in ar)
        {
            if (c.Fcid != 0) m.fcByCharacter.TryAdd(c.Name, c.Fcid);
        }
        var ids = ar.Select(c => c.Fcid)
            .Concat(raw.AutoRetainer?.Companies?.Keys ?? Enumerable.Empty<ulong>())
            .Concat(fleets.Select(f => f.FcId))
            .Where(id => id != 0)
            .Distinct()
            .Order()
            .ToList();
        for (var i = 0; i < ids.Count; i++) m.companies[ids[i]] = "FC " + (i + 1);
        var looseTags = fleets.Where(f => f.FcId == 0 && f.Tag.Length > 0 && !m.fcByCharacter.ContainsKey(f.CharacterName))
            .Select(f => f.Tag)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        for (var i = 0; i < looseTags.Count; i++) m.tags[looseTags[i]] = "FC " + (ids.Count + i + 1);

        // Submarine Tracker's hulls by their hull id, then names only AutoRetainer still remembers
        foreach (var name in m.characters.Keys)
        {
            var hulls = fleets.Where(f => f.CharacterName == name).SelectMany(f => f.Submarines)
                .OrderBy(s => s.SubmarineId == 0).ThenBy(s => s.SubmarineId).ThenBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => s.Name);
            var remembered = ar.Where(c => c.Name == name).SelectMany(c => c.AdditionalSubmarineNames).Order(StringComparer.Ordinal);
            var n = 0;
            foreach (var sub in hulls.Concat(remembered))
            {
                if (sub.Length > 0 && m.submarines.TryAdd((name, sub), "Submarine " + (n + 1))) n++;
            }
        }

        foreach (var c in ar)
            m.realKeys.TryAdd(CharacterFilter.Key(m.Character(c.Name), m.World(c.World)), CharacterFilter.Key(c.Name, c.World));
        return m;
    }

    private static void Number(Dictionary<string, string> map, IEnumerable<string> names, Func<int, string> standIn)
    {
        var i = 0;
        foreach (var n in names)
        {
            if (map.TryAdd(n, standIn(i + 1))) i++;
        }
    }

    /// <summary>1 is "A", 26 "Z", 27 "AA".</summary>
    public static string Letters(int n)
    {
        var sb = new StringBuilder();
        for (; n > 0; n = (n - 1) / 26) sb.Insert(0, (char)('A' + (n - 1) % 26));
        return sb.ToString();
    }

    public string Character(string name) => characters.GetValueOrDefault(name, name);

    public string World(string world) => worlds.GetValueOrDefault(world, world);

    private string Submarine(string character, string name) => submarines.GetValueOrDefault((character, name), name);

    private string Tag(FreeCompanyFleet f)
    {
        if (f.Tag.Length == 0) return "";
        var id = f.FcId != 0 ? f.FcId : fcByCharacter.GetValueOrDefault(f.CharacterName);
        return id != 0 ? companies[id] : tags[f.Tag];
    }

    /// <summary>The reads with every name swapped; ids, numbers and errors as they were.</summary>
    public SourceInputs Apply(SourceInputs raw) => raw with
    {
        Fleet = raw.Fleet is { Fleets: { } fleets } fleet
            ? fleet with
            {
                Fleets = fleets.Select(f => f with
                {
                    CharacterName = Character(f.CharacterName),
                    Tag = Tag(f),
                    World = World(f.World),
                    Submarines = f.Submarines.Select(s => s with { Name = Submarine(f.CharacterName, s.Name) }).ToList(),
                }).ToList(),
            }
            : raw.Fleet,
        AutoRetainer = raw.AutoRetainer is { } ar
            ? ar with
            {
                Characters = ar.Characters?.Select(c => c with
                {
                    Name = Character(c.Name),
                    World = World(c.World),
                    AdditionalSubmarines = c.AdditionalSubmarines.Select(s => s with { Name = Submarine(c.Name, s.Name) }).ToList(),
                }).ToList(),
                // an FC with no name of its own would otherwise show the end of its id
                Companies = ar.Companies?.ToDictionary(kv => kv.Key, kv => kv.Value with { Name = companies.GetValueOrDefault(kv.Key, "FC ?") }),
            }
            : null,
        Loot = raw.Loot is { Rows: { } rows } loot
            ? loot with { Rows = rows.Select(r => r.CharacterName.Length == 0 ? r : r with { CharacterName = Character(r.CharacterName) }).ToList() }
            : raw.Loot,
    };

    /// <summary>
    /// Saved Name@World keys as the swapped reads spell them. A key whose name no read carries matches nothing and is
    /// dropped; one whose world no read carries keeps its name, which is all a fleet or loot row is matched on.
    /// </summary>
    public IReadOnlySet<string> Keys(IEnumerable<string> saved)
    {
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in saved)
        {
            var at = key.LastIndexOf('@');
            if (at < 0 || !characters.TryGetValue(key[..at], out var name)) continue;
            shown.Add(CharacterFilter.Key(name, worlds.GetValueOrDefault(key[(at + 1)..], UnknownWorld)));
        }
        return shown;
    }

    /// <summary>The real key behind a shown one, for saving a tick; every AutoRetainer character has one.</summary>
    public string RealKey(string shownKey) => realKeys[shownKey];
}
