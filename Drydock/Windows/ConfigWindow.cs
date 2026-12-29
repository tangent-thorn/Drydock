using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Drydock.Core.Fleet;
using Drydock.Core.Sources;

namespace Drydock.Windows;

public sealed class ConfigWindow : Window
{
    private readonly Configuration configuration;
    private readonly PluginStatusService status;

    private readonly Action onInfoBarChanged;

    internal ConfigWindow(Configuration configuration, PluginStatusService status, Action onInfoBarChanged) : base("Drydock settings###DrydockConfig")
    {
        this.configuration = configuration;
        this.status = status;
        this.onInfoBarChanged = onInfoBarChanged;
        Size = new Vector2(460, 600);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(360, 240),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    // A field edits into these until it is left; then the value is clamped, applied and saved once.
    private readonly Dictionary<string, double> edits = [];
    private readonly Dictionary<string, Action<double>> applies = [];
    private bool staleEdited;

    // A setting as the search sees it: the text it matches on (its label), what draws it and its help line, if any.
    // A row with no Draw is a help line on its own.
    private sealed record Row(string Match, Action? Draw, Func<string>? Help = null);

    private sealed record Section(string Title, bool OpenFirst, Row[] Rows);

    private Section[] Sections() =>
    [
        new("General", true,
        [
            new("Show in the server info bar", () =>
            {
                var bar = configuration.ShowInfoBar;
                if (ImGui.Checkbox("Show in the server info bar", ref bar))
                {
                    configuration.ShowInfoBar = bar;
                    configuration.Save();
                    onInfoBarChanged();
                }
            }),
            new("Privacy mode", () =>
            {
                var privacy = configuration.PrivacyMode;
                if (ImGui.Checkbox("Privacy mode", ref privacy))
                {
                    configuration.PrivacyMode = privacy;
                    configuration.Save();
                    status.Recompute();
                }
            }, () => "Names are replaced by stand-ins, for screenshots and streaming; nothing saved changes."),
            new("Accent colour color theme", DrawAccent, () => "The sidebar's marker, the page icons and the What's new headings."),
        ]),
        new("Warnings", false,
        [
            new("Stale after (days)", () => Int("Stale after (days)", configuration.StaleDays, 1, 365, v => configuration.StaleDays = v, refresh: true)),
            new("Silent after (days)", () => Int("Silent after (days)", configuration.SilentDays, 1, 30, v => configuration.SilentDays = v)),
            new("Low ceruleum below fuel tanks", () => Int("Low ceruleum below", configuration.LowCeruleum, 0, 100000, v => configuration.LowCeruleum = v)),
            new("Low repair kits below", () => Int("Low repair kits below", configuration.LowRepairKits, 0, 100000, v => configuration.LowRepairKits = v)),
            new("Supply runway warning below (days)", () => Int("Supply runway warning below (days)", configuration.RunwayDays, 1, 365, v => configuration.RunwayDays = v)),
            new("FC credits stale after (days)", () => Int("FC credits stale after (days)", configuration.FcPointsStaleDays, 1, 365, v => configuration.FcPointsStaleDays = v)),
        ]),
        new("Levelling", false,
        [
            new("Resend cadence (hours, 0 = as soon as back)", () => Int("Resend cadence (hours, 0 = as soon as back)", configuration.ResendCadenceHours, 0, 168, v => configuration.ResendCadenceHours = v)),
            new("Target rank", () => Int("Target rank", configuration.TargetRank, 2, 145, v => configuration.TargetRank = v)),
        ]),
        new("Upkeep", false,
        [
            new("Ceruleum price (gil) fuel tanks", () => Int("Ceruleum price (gil)", configuration.FuelPrice, 0, 100000, v => configuration.FuelPrice = v)),
            new("Repair kit price (gil)", () => Int("Repair kit price (gil)", configuration.KitPrice, 0, 1000000, v => configuration.KitPrice = v),
                () => "Repair kit price: " + status.KitPriceText),
            new($"Bring in {DroppedPlugins.CashFlow.Name}'s data again", () => DrawImportAgain(DroppedPlugins.CashFlow)),
            // the two rates share one help line, so they show and hide together
            new("Ceruleum per sector, Repair kits per sector, fuel tanks", () =>
            {
                Double("Ceruleum per sector", configuration.FuelPerSector, 0, 1000, "%.3f", v => configuration.FuelPerSector = v);
                Double("Repair kits per sector", configuration.KitsPerSector, 0, 1000, "%.3f", v => configuration.KitsPerSector = v);
            }, () => "The two rates above are used until the history has measured them."),
            new("Use measured fuel and kit use", () =>
            {
                var measured = configuration.UseMeasuredRates;
                if (ImGui.Checkbox("Use measured fuel and kit use", ref measured))
                {
                    configuration.UseMeasuredRates = measured;
                    configuration.Save();
                    status.Recompute();
                }
            }),
            new("", null, () => "Salvage prices are the vendor prices."),
            new("Restock days", () => Int("Restock days", configuration.RestockDays, RestockMath.MinDays, RestockMath.MaxDays, v => configuration.RestockDays = v),
                () => "The Restock tab buys enough tanks and kits for this many days."),
        ]),
        new("Projection", false,
        [
            new("Gil target", () => Double("Gil target", configuration.GilTarget, ProjectionMath.MinTarget, ProjectionMath.MaxTarget, "%.0f",
                v => configuration.GilTarget = (long)v)),
            new("Milestone step", () => Double("Milestone step", configuration.MilestoneStep, ProjectionMath.MinMilestoneStep, ProjectionMath.MaxTarget, "%.0f",
                v => configuration.MilestoneStep = (long)v),
                () => "The gap between milestones, 250,000,000 by default: the Overview's next milestone and the Projection's list."),
        ]),
    ];

    // the import runs off the draw thread; its report shows under the button until the window is closed
    private Task<ImportRecord>? importWork;
    private string? importReport;
    private bool importFailed;

    private void DrawImportAgain(DroppedPlugin plugin)
    {
        if (importWork is { IsCompleted: true } done)
        {
            importWork = null;
            importFailed = done.IsFaulted || done.Result.State is ImportState.Failed or ImportState.Unreadable;
            importReport = done.IsFaulted ? $"{plugin.Name}'s data could not be brought in: {done.Exception!.GetBaseException().Message}" : done.Result.Text;
        }
        if (importWork is not null) ImGui.TextDisabled("Working...");
        else if (ImGui.Button($"Bring in {plugin.Name}'s data again"))
        {
            importReport = null;
            importWork = status.ImportAgainAsync(plugin);
        }
        if (importReport is { } report)
        {
            if (importFailed) ImGui.TextColored(StatusColors.Red, report);
            else ImGui.TextDisabled(report);
        }
    }

    private Section[]? sections;
    private string query = string.Empty;
    private string lastQuery = string.Empty;

    public override void Draw()
    {
        sections ??= Sections();
        DrawSearchBox();
        var searching = !string.IsNullOrWhiteSpace(query);
        var queryChanged = query != lastQuery;
        lastQuery = query;

        // the box stays put while the settings scroll under it
        using var body = ImRaii.Child("drydock-settings", Vector2.Zero, false);
        if (!body) return;

        var any = false;
        foreach (var section in sections)
        {
            if (!searching)
            {
                if (!ImGui.CollapsingHeader(section.Title, section.OpenFirst ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
                    continue;
                foreach (var row in section.Rows) DrawRow(row);
                continue;
            }

            var matched = section.Rows.Where(r => SettingsSearch.Matches(query, section.Title, r.Match, r.Help?.Invoke())).ToList();
            if (matched.Count == 0) continue;
            any = true;
            // a header of its own while searching, opened as the query changes, so the fold the user left the
            // section in is still there when the box is cleared
            if (queryChanged) ImGui.SetNextItemOpen(true, ImGuiCond.Always);
            if (!ImGui.CollapsingHeader(section.Title + "##search")) continue;
            foreach (var row in matched) DrawRow(row);
        }
        if (searching && !any) ImGui.TextDisabled("No settings match.");
    }

    private void DrawSearchBox()
    {
        var hasText = query.Length > 0;
        var button = ImGui.GetFrameHeight();
        ImGui.SetNextItemWidth(hasText ? ImGui.GetContentRegionAvail().X - button - ImGui.GetStyle().ItemSpacing.X : -1);
        ImGui.InputTextWithHint("##drydock-settings-search", "Search settings", ref query, 128);
        if (!hasText) return;
        ImGui.SameLine();
        bool clear;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            clear = ImGui.Button(FontAwesomeIcon.Times.ToIconString() + "##drydock-settings-clear", new Vector2(button, button));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Clear the search");
        if (clear) query = string.Empty;
    }

    private static void DrawRow(Row row)
    {
        row.Draw?.Invoke();
        if (row.Help is not null) ImGui.TextDisabled(row.Help());
    }

    // A swatch, then a combo of every preset with its swatch; picking one saves at once.
    private void DrawAccent()
    {
        var current = AccentPresets.Find(configuration.AccentPreset);
        var swatch = ImGui.GetFrameHeight();
        var width = ImGui.CalcItemWidth();
        ImGui.ColorButton("##drydock-accent-current", Accent.Color(current), ImGuiColorEditFlags.NoTooltip, new Vector2(swatch, swatch));
        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGui.SetNextItemWidth(Math.Max(width - swatch - ImGui.GetStyle().ItemInnerSpacing.X, S(60)));
        using var combo = ImRaii.Combo("Accent colour", current.Name);
        if (!combo) return;
        var size = ImGui.GetTextLineHeight();
        foreach (var preset in AccentPresets.All)
        {
            var start = ImGui.GetCursorScreenPos();
            if (ImGui.Selectable("##drydock-accent-" + preset.Key, preset.Key == current.Key) && preset.Key != configuration.AccentPreset)
            {
                configuration.AccentPreset = preset.Key;
                configuration.Save();
            }
            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(start, start + new Vector2(size, size), ImGui.GetColorU32(Accent.Color(preset)), S(2));
            dl.AddText(start + new Vector2(size + S(6), 0), ImGui.GetColorU32(ImGuiCol.Text), preset.Name);
        }
    }

    private static float S(float px) => MainWindow.S(px);

    private void Int(string label, int current, int min, int max, Action<int> set, bool refresh = false)
    {
        var v = edits.TryGetValue(label, out var e) ? (int)e : current;
        if (ImGui.InputInt(label, ref v))
        {
            edits[label] = v;
            applies[label] = d => set((int)Math.Clamp(d, min, max));
            if (refresh) staleEdited = true;
        }
        if (ImGui.IsItemDeactivatedAfterEdit()) Commit(label, refresh);
    }

    private void Double(string label, double current, double min, double max, string format, Action<double> set)
    {
        var v = edits.TryGetValue(label, out var e) ? e : current;
        if (ImGui.InputDouble(label, ref v, 0, 0, format))
        {
            edits[label] = v;
            applies[label] = d => set(Math.Clamp(d, min, max));
        }
        if (ImGui.IsItemDeactivatedAfterEdit()) Commit(label, false);
    }

    private void Commit(string label, bool refresh)
    {
        if (!edits.Remove(label, out var value) || !applies.Remove(label, out var apply)) return;
        apply(value);
        configuration.Save();
        status.Recompute();
        if (refresh)
        {
            staleEdited = false;
            status.Refresh();
        }
    }

    /// <summary>Applies and saves any field still being edited; for closing the window and unloading the plugin.</summary>
    internal void Flush(bool refresh)
    {
        if (edits.Count == 0) return;
        foreach (var (label, value) in edits) applies[label](value);
        edits.Clear();
        applies.Clear();
        configuration.Save();
        status.Recompute();
        if (refresh && staleEdited) status.Refresh();
        staleEdited = false;
    }

    public override void OnClose()
    {
        Flush(true);
        // reopened later, settings start unfiltered
        query = string.Empty;
        importReport = null;
    }
}
