using System.Numerics;
using Dalamud.Bindings.ImGui;
using Drydock.Core.Fleet;

namespace Drydock.Windows;

// The one place Drydock's accent is resolved: the chosen preset, or the theme's check mark colour for "Dalamud theme",
// read each frame so a theme change shows at once.
internal static class Accent
{
    public static Vector4 Color(AccentPreset preset) =>
        preset.Color ?? ImGui.GetStyle().Colors[(int)ImGuiCol.CheckMark]; // raw: U32 below applies the style alpha once

    public static Vector4 Color(Configuration configuration) => Color(AccentPresets.Find(configuration.AccentPreset));

    public static uint U32(Configuration configuration) => ImGui.GetColorU32(Color(configuration));
}
