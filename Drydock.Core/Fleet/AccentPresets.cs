using System.Numerics;

namespace Drydock.Core.Fleet;

/// <summary>One accent choice; a null colour means the Dalamud theme's own (its check mark colour).</summary>
public sealed record AccentPreset(string Key, string Name, Vector4? Color);

/// <summary>The accent colours the settings offer. Mid tones made for a dark theme; on a light one "Dalamud theme" follows the theme.</summary>
public static class AccentPresets
{
    public const string DefaultKey = "dalamud";

    public static IReadOnlyList<AccentPreset> All { get; } =
    [
        new(DefaultKey, "Dalamud theme", null),
        new("blue", "Blue", new Vector4(0.30f, 0.56f, 0.95f, 1f)),
        new("teal", "Teal", new Vector4(0.16f, 0.68f, 0.68f, 1f)),
        new("green", "Green", new Vector4(0.36f, 0.72f, 0.34f, 1f)),
        new("gold", "Gold", new Vector4(0.88f, 0.70f, 0.18f, 1f)),
        new("orange", "Orange", new Vector4(0.95f, 0.50f, 0.18f, 1f)),
        new("rose", "Rose", new Vector4(0.90f, 0.36f, 0.54f, 1f)),
        new("violet", "Violet", new Vector4(0.60f, 0.44f, 0.92f, 1f)),
    ];

    /// <summary>The preset with this key; the Dalamud theme one for null, empty or a key this version doesn't know.</summary>
    public static AccentPreset Find(string? key)
    {
        if (!string.IsNullOrEmpty(key))
        {
            foreach (var p in All)
                if (string.Equals(p.Key, key, StringComparison.Ordinal)) return p;
        }
        return All[0];
    }
}
