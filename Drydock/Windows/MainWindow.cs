using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Drydock.Core.Fleet;
using Drydock.Core.Plugins;
using Drydock.Core.Sources;

namespace Drydock.Windows;

// Every tab asks Core's TabGates what it may show. A closed gate draws its lines and nothing else, so a source that is
// missing, off, empty, broken or unticked is explained in words and never drawn as a 0.
public sealed class MainWindow : Window
{
    private readonly PluginStatusService status;
    private readonly Action openSetup;
    private readonly Configuration configuration;
    private readonly Action onExclusionsChanged;
    private DateTime lastAutoCheck = DateTime.MinValue;
    private readonly LogOnce loggedDrawErrors = new();
    private bool fleetAnyOpen = true;
    private bool? fleetOpenPending;

    internal MainWindow(PluginStatusService status, Configuration configuration, Action openSetup, Action openConfig, Action onExclusionsChanged) : base("Drydock###DrydockMain")
    {
        this.status = status;
        this.configuration = configuration;
        this.openSetup = openSetup;
        this.onExclusionsChanged = onExclusionsChanged;
        TitleBarButtons.Add(new TitleBarButton
        {
            Icon = FontAwesomeIcon.Cog,
            IconOffset = new Vector2(2, 1),
            Click = _ => openConfig(),
            ShowTooltip = () => ImGui.SetTooltip("Settings"),
        });
        Size = new Vector2(940, 600);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 320),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    // Fixed pixel sizes follow the UI scale; Dalamud scales Size and SizeConstraints itself.
    internal static float S(float px) => px * ImGuiHelpers.GlobalScale;

    public override void OnOpen() => status.Refresh();

    public override void Draw()
    {
        var snap = status.Snapshot;
        // the date rolling over changes what "today" means in every figure; the rebuild reuses the reads
        if (snap.Today != DateOnly.FromDateTime(DateTime.Now)) status.Recompute();

        // subs get resent while the window is open; the countdowns alone don't see that
        if (DateTime.UtcNow - lastAutoCheck > TimeSpan.FromMinutes(1))
        {
            lastAutoCheck = DateTime.UtcNow;
            status.Refresh();
        }

        SafeDraw("status", snap, DrawStatusStrip);
        ImGui.Separator();

        var pages = Pages();
        DrawNav(pages);
        ImGui.SameLine();
        using var body = ImRaii.Child("drydock-page", Vector2.Zero, false);
        if (!body) return;
        var page = showingWhatsNew ? WhatsNewPage : pages[Math.Clamp(selected, 0, pages.Length - 1)];
        DrawPageHeader(page);
        SafeDraw(page.Name, snap, page.Draw);
    }

    private sealed record Page(string Name, FontAwesomeIcon Icon, string About, Action<StatusSnapshot> Draw);

    // Name, icon and one line on what the page is for. The order here is the sidebar's.
    private Page[] Pages() =>
    [
        new("Overview", FontAwesomeIcon.Home, "Today at a glance: salvage, who's farming, what's back and where you stand.", DrawOverview),
        new("Fleet", FontAwesomeIcon.Ship, "Every sub by FC, with rank, route and when it's back.", DrawFleet),
        new("FC Points", FontAwesomeIcon.Coins, "Company credits per FC and the ceruleum tanks they buy.", DrawFcPoints),
        new("Restock", FontAwesomeIcon.ShoppingCart, "Ceruleum tanks and repair kits, per character.", DrawRestock),
        new("Levelling", FontAwesomeIcon.ArrowUp, "Hulls not on a gil route yet, and when they get there.", DrawLevelling),
        new("Salvage", FontAwesomeIcon.Anchor, "What the fleet makes, what it costs to run, and supplies left.", DrawSalvage),
        new("Gil", FontAwesomeIcon.Wallet, "Gil across characters and retainers, plus salvage not sold yet.", DrawGil),
        new("History", FontAwesomeIcon.History, "One row a day, kept by Drydock, charted.", DrawHistory),
        new("Projection", FontAwesomeIcon.ChartLine, "Where your gil is headed over the next year.", DrawProjection),
        new("Tracking", FontAwesomeIcon.UserCheck, "Which characters Drydock counts.", DrawTracking),
    ];

    /// <summary>The pages in order, as /drydock &lt;tab&gt; names them.</summary>
    internal static readonly string[] TabNames =
        ["Overview", "Fleet", "FC Points", "Restock", "Levelling", "Salvage", "Gil", "History", "Projection", "Tracking"];

    private int selected;

    // What's new is not one of the pages: it sits apart at the bottom of the sidebar and has no tab name.
    private bool showingWhatsNew;

    /// <summary>Opens the window on a page.</summary>
    internal void ShowTab(string name)
    {
        selected = Math.Max(0, Array.IndexOf(TabNames, name));
        showingWhatsNew = false;
        IsOpen = true;
    }

    /// <summary>Opens the window on What's new and marks this version's changes seen.</summary>
    internal void ShowWhatsNew()
    {
        OpenWhatsNew();
        IsOpen = true;
    }

    private void OpenWhatsNew()
    {
        showingWhatsNew = true;
        var running = Plugin.RunningVersion.ToString(3);
        if (configuration.LastSeenChangelog == running) return;
        configuration.LastSeenChangelog = running;
        configuration.Save();
    }

    // The sidebar: one row per page, icon and name; the open page carries an accent bar in the accent colour (Settings).
    // What's new is pinned to the bottom, with a dot after its name until this version's changes have been opened.
    private void DrawNav(Page[] pages)
    {
        using var nav = ImRaii.Child("drydock-nav", new Vector2(S(150), 0), false);
        if (!nav) return;
        var rowH = ImGui.GetTextLineHeight() + S(12);
        for (var i = 0; i < pages.Length; i++)
        {
            if (NavRow($"##nav{i}", pages[i], !showingWhatsNew && selected == i, false, rowH))
            {
                selected = i;
                showingWhatsNew = false;
            }
        }

        // a window too short for the gap leaves the row straight under the pages; the child scrolls to it
        var gap = ImGui.GetContentRegionAvail().Y - rowH;
        if (gap > 0) ImGui.SetCursorPosY(ImGui.GetCursorPosY() + gap);
        var unseen = WhatsNew.HasUnseen(configuration.LastSeenChangelog, Plugin.RunningVersion);
        if (NavRow("##navwhatsnew", WhatsNewPage, showingWhatsNew, unseen, rowH))
            OpenWhatsNew();
    }

    private bool NavRow(string id, Page page, bool isSelected, bool dot, float rowH)
    {
        var accent = Accent.U32(configuration);
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var clicked = ImGui.Selectable(id, isSelected, ImGuiSelectableFlags.None, new Vector2(width, rowH));
        var dl = ImGui.GetWindowDrawList();
        if (isSelected)
            dl.AddRectFilled(start, start + new Vector2(S(3), rowH), accent, S(2));
        var textY = start.Y + (rowH - ImGui.GetTextLineHeight()) / 2;
        var textCol = ImGui.GetColorU32(isSelected ? ImGuiCol.Text : ImGuiCol.TextDisabled);
        using (ImRaii.PushFont(UiBuilder.IconFont))
            dl.AddText(new Vector2(start.X + S(12), textY), isSelected ? accent : textCol, page.Icon.ToIconString());
        dl.AddText(new Vector2(start.X + S(38), textY), textCol, page.Name);
        if (dot)
        {
            var x = start.X + S(38) + ImGui.CalcTextSize(page.Name).X + S(8);
            dl.AddCircleFilled(new Vector2(x, start.Y + rowH / 2), S(3.5f), accent);
        }
        return clicked;
    }

    private Page WhatsNewPage => new("What's new", FontAwesomeIcon.Star, "What changed in each update.", DrawWhatsNew);

    // CHANGELOG.md is built into the plugin; read once, the first time the page is drawn
    private IReadOnlyList<ChangelogSection>? changelog;
    private string? changelogError;

    private void DrawWhatsNew(StatusSnapshot _)
    {
        if (changelog is null) LoadChangelog();
        using var scroll = ImRaii.Child("drydock-whatsnew", Vector2.Zero, false);
        if (!scroll) return;
        if (changelogError is not null)
        {
            ImGui.TextDisabled(changelogError);
            return;
        }
        // what an update brought in from a dropped plugin, for its first 30 days
        var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var record in status.Imports)
        {
            if (record.ShowsOnWhatsNew(nowUtc) && record.SetupLine(TimeZoneInfo.Local) is { } line)
                ImGui.TextWrapped(line);
        }
        var accent = Accent.U32(configuration);
        foreach (var section in changelog!)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, accent))
                ImGui.TextUnformatted(section.Heading);
            foreach (var item in section.Items)
            {
                ImGui.Bullet();
                ImGui.SameLine();
                ImGui.TextWrapped(item);
            }
            ImGui.Spacing();
            ImGui.Spacing();
        }
    }

    private void LoadChangelog()
    {
        try
        {
            using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("Drydock.CHANGELOG.md");
            if (stream is null)
            {
                changelog = [];
                changelogError = "The changelog isn't built into this copy of Drydock.";
                return;
            }
            using var reader = new StreamReader(stream);
            changelog = WhatsNew.Parse(reader.ReadToEnd());
            if (changelog.Count == 0) changelogError = "The changelog built into Drydock is empty.";
        }
        catch (Exception ex)
        {
            changelog = [];
            changelogError = "Drydock could not read its changelog.";
            Plugin.Log.Error(ex, "Drydock could not read its built-in changelog");
        }
    }

    // Each page opens with its icon, its name and what it is for, then a rule.
    private void DrawPageHeader(Page page)
    {
        var accent = Accent.U32(configuration);
        var start = ImGui.GetCursorScreenPos();
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.GetWindowDrawList().AddText(start + new Vector2(0, S(2)), accent, page.Icon.ToIconString());
        ImGui.SetCursorScreenPos(start + new Vector2(S(28), 0));
        ImGui.TextUnformatted(page.Name);
        ImGui.SetCursorScreenPos(new Vector2(start.X, ImGui.GetCursorScreenPos().Y));
        ImGui.TextDisabled(page.About);
        ImGui.Separator();
        ImGui.Spacing();
    }

    // A tab that throws shows that and nothing more; the others keep working. Each message is logged once.
    // Every ImGui scope inside a tab is an ImRaii one, so a throw closes it on the way out and the stack stays balanced.
    private void SafeDraw(string name, StatusSnapshot snap, Action<StatusSnapshot> draw)
    {
        try
        {
            draw(snap);
        }
        catch (Exception ex)
        {
            ImGui.TextColored(StatusColors.Red, $"Drydock could not draw this tab: {ex.GetType().Name}: {ex.Message}");
            if (loggedDrawErrors.First(name + ex.Message))
                Plugin.Log.Error(ex, "Drydock tab {0} failed", name);
        }
    }

    /// <summary>Draws the reason when the gate is closed; true when the tab may go on.</summary>
    private static bool DrawGate(TabGate gate)
    {
        if (gate.IsOpen) return true;
        foreach (var line in gate.Lines)
        {
            if (gate.Kind == GateKind.Error) ImGui.TextColored(StatusColors.Red, line);
            else ImGui.TextDisabled(line);
        }
        return false;
    }

    // A click on a header sorts, the next reverses, the third goes back to Drydock's own order. Columns flagged BigFirst
    // start with the biggest number. The keys follow the column order; a null key is a "-" and sorts last.
    private const ImGuiTableFlags SortableTable = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp
        | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate;

    // A table too wide for the window (FC Points, Restock): fixed columns that scroll sideways, the name
    // column and the header row frozen so a row stays readable at any width. Its height fills the page
    // minus what the caller keeps below it.
    private const ImGuiTableFlags WideTable = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit
        | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY;
    private const ImGuiTableColumnFlags BigFirst = ImGuiTableColumnFlags.PreferSortDescending;

    // the sorted rows per table, reused frame to frame until the snapshot or the sort moves
    private readonly Dictionary<string, (long Version, int Column, ImGuiSortDirection Direction, object Rows)> sortCache = new(StringComparer.Ordinal);

    private IReadOnlyList<T> Sorted<T>(string table, StatusSnapshot snap, IReadOnlyList<T> rows, params Func<T, IComparable?>[] keys)
    {
        var specs = ImGui.TableGetSortSpecs();
        if (specs.IsNull || specs.SpecsCount == 0)
        {
            sortCache.Remove(table);
            return rows;
        }
        var spec = specs.Specs;
        if (spec.ColumnIndex < 0 || spec.ColumnIndex >= keys.Length || spec.SortDirection == ImGuiSortDirection.None)
        {
            sortCache.Remove(table);
            return rows;
        }
        if (sortCache.TryGetValue(table, out var c)
            && c.Version == snap.Version && c.Column == spec.ColumnIndex && c.Direction == spec.SortDirection
            && c.Rows is IReadOnlyList<T> cached)
            return cached;
        var sorted = TableSort.By(rows, keys[spec.ColumnIndex], spec.SortDirection == ImGuiSortDirection.Descending);
        sortCache[table] = (snap.Version, spec.ColumnIndex, spec.SortDirection, sorted);
        return sorted;
    }

    private string? copiedTable;
    private DateTime copiedAt;

    /// <summary>True on the frame the button was clicked: the caller then puts its table, in the order shown, on the clipboard.</summary>
    private bool CopyButton(string table)
    {
        var copied = copiedTable == table && DateTime.UtcNow - copiedAt < TimeSpan.FromSeconds(1.5);
        var clicked = ImGui.SmallButton($"{(copied ? "Copied" : "Copy")}###copy-{table}");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Copy this table for a spreadsheet");
        if (clicked) (copiedTable, copiedAt) = (table, DateTime.UtcNow);
        return clicked;
    }

    private static void DrawStale(StatusSnapshot snap, params PluginRequirement[] used)
    {
        foreach (var (requirement, note) in snap.StaleNotes)
        {
            if (used.Contains(requirement)) ImGui.TextColored(StatusColors.Amber, note);
        }
    }

    private void DrawOverview(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.SubmarineTracker, PluginRequirements.AllaganTools);
        if (!DrawGate(snap.Gates.Ticked)) return;
        OverviewDraw.Draw(snap.Overview!, GetClock(snap));
    }

    // The countdowns, the back count and the timeline move with the clock: rebuilt once a second and on a new snapshot, not per frame.
    private long tilesVersion = -1;
    private long tilesSecond;
    private OverviewClock? tilesCache;

    private OverviewClock GetClock(StatusSnapshot snap)
    {
        var now = DateTime.UtcNow;
        var second = now.Ticks / TimeSpan.TicksPerSecond;
        if (tilesCache is not null && tilesVersion == snap.Version && tilesSecond == second) return tilesCache;
        tilesCache = OverviewCards.Clock(snap.TickedSubs, snap.Overview!.Sent, now, TimeZoneInfo.Local);
        (tilesVersion, tilesSecond) = (snap.Version, second);
        return tilesCache;
    }

    private void DrawSalvage(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.SubmarineTracker, PluginRequirements.AllaganTools);
        if (!DrawGate(snap.Gates.Production)) return;
        if (snap.Economics is not { } e)
        {
            ImGui.TextDisabled("Reading...");
            return;
        }
        if (snap.Inputs.Loot is { HasSectors: false })
            ImGui.TextColored(StatusColors.Amber, "Submarine Tracker's loot has no sector column (an older version): hulls are told apart by rank 85 and the routes table is left out. Update Submarine Tracker for route figures.");

        var g = SalvageMath.FormatGil;
        ImGui.TextUnformatted("Production");
        ImGui.TextDisabled($"Today {g(e.Today)}, yesterday {g(e.Yesterday)}");
        ImGui.TextDisabled($"Per day: {g(e.PerDay30)} over 30 days, {g(e.PerDay7)} over 7 days ({(e.TrendPct >= 0 ? "+" : "")}{e.TrendPct.ToString("0.0", CultureInfo.InvariantCulture)}%)");
        var perHull = e.Model.PerHull > 0 ? g(e.PerHullDay) : "-";
        ImGui.TextDisabled($"Per hull per day {perHull}, {e.VoyagesDay.ToString("0.0", CultureInfo.InvariantCulture)} voyages and {e.SectorsDay.ToString("0.0", CultureInfo.InvariantCulture)} sectors per day");
        if (e.Model.PerHull <= 0)
            ImGui.TextDisabled("No hull is farming a gil route with salvage in the last 30 days, so there is no per hull figure.");

        ImGui.Spacing();
        ImGui.TextUnformatted("Upkeep");
        ImGui.TextDisabled($"Per day {g(e.UpkeepPerDay)}, per sector {g(e.PerSector)}" + (e.PctOfProduction is { } pct ? $", {pct.ToString("0.0", CultureInfo.InvariantCulture)}% of production" : ""));
        ImGui.TextDisabled($"Ceruleum {e.FuelUnitsDay} a day ({g(e.FuelPerDay)}), kits {e.KitUnitsDay.ToString("0.0", CultureInfo.InvariantCulture)} a day ({g(e.KitsPerDay)})");
        ImGui.TextDisabled($"Net per day {g(e.NetPerDay)}");
        ImGui.TextDisabled($"Repair kit price: {snap.KitPriceText}");
        ImGui.TextDisabled($"Ceruleum and kit use per sector: {snap.RatesText}");

        if (e.Routes.Count > 0 && snap.Inputs.Loot is not { HasSectors: false })
        {
            ImGui.Spacing();
            ImGui.TextUnformatted("Routes");
            ImGui.SameLine();
            if (CopyButton("salvage-routes"))
                ImGui.SetClipboardText(TableText.Build(["Route", "Hulls", "Voyages 30d", "Cycle (h)", "Gil/voyage", "Expected", "%"], e.Routes,
                    r => [r.Route.Name, r.HullsNow, r.Voyages30, r.CycleHours, r.MeasuredGil, r.Route.SheetGil, r.PctOfSheet]));
            using (var table = ImRaii.Table("salvage-routes", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
            {
                if (table)
                {
                    ImGui.TableSetupColumn("Route", ImGuiTableColumnFlags.WidthStretch, 2);
                    ImGui.TableSetupColumn("Hulls", ImGuiTableColumnFlags.WidthFixed, S(50));
                    ImGui.TableSetupColumn("Voyages 30d", ImGuiTableColumnFlags.WidthFixed, S(95));
                    ImGui.TableSetupColumn("Cycle (h)", ImGuiTableColumnFlags.WidthFixed, S(75));
                    ImGui.TableSetupColumn("Gil/voyage", ImGuiTableColumnFlags.WidthStretch, 2);
                    ImGui.TableSetupColumn("Expected", ImGuiTableColumnFlags.WidthStretch, 2);
                    ImGui.TableSetupColumn("%", ImGuiTableColumnFlags.WidthFixed, S(60));
                    ImGui.TableHeadersRow();
                    foreach (var r in e.Routes)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(r.Route.Name);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(r.HullsNow.ToString());
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(r.Voyages30.ToString());
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(r.CycleHours is { } c ? c.ToString("0.0", CultureInfo.InvariantCulture) : "-");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(r.MeasuredGil is { } m ? g(m) : "-");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(g(r.Route.SheetGil));
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(r.PctOfSheet is { } p ? p.ToString("0.0", CultureInfo.InvariantCulture) + "%" : "-");
                    }
                }
            }
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Supplies");
        if (snap.SuppliesNote is { } suppliesNote)
        {
            ImGui.TextDisabled(suppliesNote);
        }
        else
        {
            DrawRunway(snap, "Ceruleum", e.CeruleumStock, e.CeruleumRunwayDays);
            DrawRunway(snap, "Repair kits", e.RepairKitStock, e.RepairKitRunwayDays);
        }

        ImGui.Spacing();
        DrawBacklog(snap, g);

        ImGui.Spacing();
        ImGui.TextUnformatted("Last 90 days");
        DrawPlot("##salvage-daily", snap.DailyValues, i => $"{DateLabels.Short(e.Daily[i].Date, snap.Today)}: {g(e.Daily[i].Value)}", true,
            snap.DailyRange, 90);

        if (snap.Inputs.SalvageNames is { } items && ImGui.CollapsingHeader("Salvage prices"))
        {
            foreach (var i in items)
                ImGui.TextDisabled($"{i.Name}: {i.Price:N0}");
        }
    }

    private void DrawBacklog(StatusSnapshot snap, Func<double, string> g)
    {
        ImGui.TextUnformatted("Backlog");
        if (snap.Backlog is not { } b)
        {
            ImGui.TextDisabled(snap.BacklogReason);
            return;
        }

        ImGui.TextDisabled($"Unsold salvage {g(b.TotalValue)}, {b.TotalItems:N0} items in {b.TotalSlots:N0} slots");
        var byCharacterNote = snap.BacklogByCharacterNote;
        if (byCharacterNote is not null)
            ImGui.TextDisabled(byCharacterNote);
        if (CopyButton("salvage-backlog"))
            ImGui.SetClipboardText(TableText.Build(["Item", "Held", "Unit", "Value", "Slots"], b.Items, i => [i.Name, i.Held, i.Unit, i.Value, i.Slots]));
        using (var table = ImRaii.Table("salvage-backlog", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3);
                ImGui.TableSetupColumn("Held", ImGuiTableColumnFlags.WidthFixed, S(60));
                ImGui.TableSetupColumn("Unit", ImGuiTableColumnFlags.WidthFixed, S(60));
                ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Slots", ImGuiTableColumnFlags.WidthFixed, S(50));
                ImGui.TableHeadersRow();
                foreach (var i in b.Items)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(i.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(i.Held.ToString("N0", CultureInfo.InvariantCulture));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(i.Unit.ToString("N0", CultureInfo.InvariantCulture));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(g(i.Value));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(i.Slots.ToString(CultureInfo.InvariantCulture));
                }
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted("Total");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(b.TotalItems.ToString("N0", CultureInfo.InvariantCulture));
                ImGui.TableNextColumn();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(g(b.TotalValue));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(b.TotalSlots.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (byCharacterNote is not null || b.Characters.Count == 0) return;
        var copy = CopyButton("salvage-backlog-chars");
        using var chars = ImRaii.Table("salvage-backlog-chars", 3, SortableTable);
        if (chars)
        {
            ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch, 3);
            ImGui.TableSetupColumn("Salvage", ImGuiTableColumnFlags.WidthStretch | BigFirst, 2);
            ImGui.TableSetupColumn("Slots", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(50));
            ImGui.TableHeadersRow();
            var rows = Sorted("salvage-backlog-chars", snap, b.Characters, c => c.Name, c => c.Value, c => c.Slots);
            if (copy)
                ImGui.SetClipboardText(TableText.Build(["Character", "Salvage", "Slots"], rows, c => [c.Name, c.Value, c.Slots]));
            foreach (var c in rows)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(c.Name);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(g(c.Value));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(c.Slots.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private void DrawGil(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.AllaganTools);
        if (!DrawGate(snap.Gates.Gil)) return;

        var h = snap.Holdings!;
        var reason = snap.BacklogReason;
        var g = SalvageMath.FormatGil;

        using (var table = ImRaii.Table("gil-tiles", 3, ImGuiTableFlags.SizingStretchSame))
        {
            if (table)
            {
                Tile(h.NoLiquidData ? "-" : g(h.Liquid), "Liquid",
                    h.NoLiquidData ? "AutoRetainer carries no gil figure" : h.Unread > 0 ? $"{h.Unread} not read" : "characters and retainers");
                Tile(h.SalvageKnown ? g(h.Salvage) : "-", "Unsold salvage", h.SalvageKnown ? null : TabGates.Short(reason));
                Tile(h.LiquidKnown ? g(h.Position) : "-", "Position", !h.LiquidKnown ? "needs the gil figures" : h.SalvageKnown ? null : "gil only");
            }
        }
        if (h.Unread > 0)
            ImGui.TextColored(StatusColors.Amber, $"{h.Unread} of {h.Ticked} ticked characters have no gil or retainer gil in AutoRetainer's file; their rows show \"-\" and the totals leave them out.");
        if (!h.SalvageKnown)
            ImGui.TextDisabled((h.LiquidKnown ? "Position is gil only. " : "") + reason);

        ImGui.Spacing();
        if (h.Rows.Count == 0)
        {
            ImGui.TextDisabled("No ticked character holds any gil or salvage.");
            return;
        }
        var copy = CopyButton("gil-holdings");
        using (var table = ImRaii.Table("gil-holdings", 6, SortableTable))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch, 3);
                ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Gil", ImGuiTableColumnFlags.WidthStretch | BigFirst, 2);
                ImGui.TableSetupColumn("Retainers", ImGuiTableColumnFlags.WidthStretch | BigFirst, 2);
                ImGui.TableSetupColumn("Salvage", ImGuiTableColumnFlags.WidthStretch | BigFirst, 2);
                ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthStretch | BigFirst, 2);
                ImGui.TableHeadersRow();
                var rows = Sorted("gil-holdings", snap, h.Rows, r => r.Name, r => r.World, r => r.Gil, r => r.RetainerGil,
                    r => h.SalvageKnown ? r.Salvage : null, r => r.Unread ? null : r.Total);
                if (copy)
                    ImGui.SetClipboardText(TableText.Build(["Character", "World", "Gil", "Retainers", "Salvage", "Total"], rows,
                        r => [r.Name, r.World, r.Gil, r.RetainerGil, h.SalvageKnown ? r.Salvage : null, r.Unread ? null : r.Total]));
                foreach (var r in rows)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.World);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Gil is { } gil ? g(gil) : "-");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.RetainerGil is { } rg ? g(rg) : "-");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(h.SalvageKnown ? g(r.Salvage) : "-");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Unread ? "-" : g(r.Total));
                }
            }
        }
    }

    private void DrawProjection(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.SubmarineTracker, PluginRequirements.AllaganTools);
        if (!DrawGate(snap.Gates.Projection)) return;

        var view = snap.Projection!;
        var h = view.Holdings;
        var noGil = view.NoGil;
        var reason = snap.BacklogReason;
        if (h is not null)
        {
            if (h.NoLiquidData)
            {
                ImGui.TextDisabled("Needs gil figures: AutoRetainer's file carries no gil for the ticked characters, so there is no position to start from.");
                return;
            }
            if (h.Unread > 0)
                ImGui.TextColored(StatusColors.Amber, $"The start position leaves out {h.Unread} ticked characters without a gil figure.");
        }

        var plan = view.HasPlan;
        var today = snap.Today;
        var p = view.Result!;
        var g = SalvageMath.FormatGil;

        ImGui.TextUnformatted($"Gil target {g(p.Target)}");
        if (p.TargetReached)
            ImGui.TextColored(StatusColors.Green, "Target reached");
        else if (p.Date is { } hit && p.Days is { } days)
            ImGui.TextUnformatted($"Reached {DateLabels.Short(hit, today)}, in {days} days");
        else
            ImGui.TextColored(StatusColors.Amber, "Not within a year");
        if (noGil is not null)
            ImGui.TextDisabled(noGil.Note + (noGil.Position > 0 ? $" ({g(p.Start)})." : "."));
        else
            ImGui.TextDisabled(h!.SalvageKnown ? $"From a position of {g(p.Start)} (gil and unsold salvage)." : $"From liquid gil {g(p.Start)}. {reason}");
        ImGui.TextDisabled(!plan
            ? "Levelling hulls are assumed to stay levelling: the game's data is not read yet."
            : "Each levelling hull starts farming at its worst-case date from the Levelling tab.");

        ImGui.Spacing();
        ImGui.TextUnformatted("Position over the next year");
        if (view.BestCurve is { } best)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(faint line: best case)");
            DrawPlot("##projection-curve", view.CurveValues,
                i => $"{DateLabels.Short(p.Curve[i].Date, today)}: worst {g(p.Curve[i].Value)}, best {g(best[i].Value)}", false,
                view.CurveOverlay, 90, view.CurveDays, view.BestValues);
        }
        else
            DrawPlot("##projection-curve", view.CurveValues, i => $"{DateLabels.Short(p.Curve[i].Date, today)}: {g(p.Curve[i].Value)}", false,
                view.CurveOverlay, 90, view.CurveDays);

        ImGui.Spacing();
        ImGui.TextUnformatted("Horizons");
        using (var table = ImRaii.Table("projection-horizons", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
        {
            if (table)
            {
                ImGui.TableSetupColumn("In", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Date", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Position", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableHeadersRow();
                foreach (var hz in p.Horizons)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(hz.Label);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(DateLabels.Short(hz.Date, today));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(g(hz.Value));
                }
            }
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Milestones");
        if (p.Milestones.Count == 0)
            ImGui.TextDisabled("None within a year.");
        foreach (var ms in p.Milestones)
            ImGui.TextDisabled($"{g(ms.Value)}: {DateLabels.Short(ms.Date, today)}, in {ms.Days} days" + (ms.Value == p.Target ? " (target)" : ""));

        ImGui.Spacing();
        ImGui.TextUnformatted("Run rate");
        using (var table = ImRaii.Table("projection-rates", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
        {
            if (table)
            {
                ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch, 3);
                ImGui.TableSetupColumn("Per day", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Per week", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Per month", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Per year", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableHeadersRow();
                var r = p.Rates;
                foreach (var (label, d, w, mo, y) in new[]
                {
                    ("Now", r.NowDay, r.NowWeek, r.NowMonth, r.NowYear),
                    ("Every hull farming", r.SteadyDay, r.SteadyWeek, r.SteadyMonth, r.SteadyYear),
                })
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(label);
                    foreach (var v in new[] { d, w, mo, y })
                    {
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(g(v));
                    }
                }
            }
        }
        ImGui.TextDisabled("Production and upkeep are the 30-day figures from the Salvage tab, net of ceruleum and kits.");
    }

    private bool confirmDeleteHistory;
    private string? historyDeleteError;
    private string? historyAsideError;

    // The delete and the move-aside run off the draw thread; the tab shows "Working..." until the task is done.
    private Task<string?>? historyWork;
    private bool historyWorkIsAside;

    private void StartHistoryWork(bool aside)
    {
        historyWorkIsAside = aside;
        if (aside) historyAsideError = null;
        else historyDeleteError = null;
        historyWork = aside ? status.MoveHistoryAsideAsync() : status.DeleteHistoryAsync();
    }

    private void CollectHistoryWork()
    {
        if (historyWork is not { IsCompleted: true } done) return;
        historyWork = null;
        var error = done.IsFaulted ? done.Exception!.GetBaseException().Message : done.Result;
        if (historyWorkIsAside) historyAsideError = error;
        else historyDeleteError = error;
        status.Refresh();
    }

    private void DrawHistory(StatusSnapshot snap)
    {
        CollectHistoryWork();
        var busy = historyWork is not null;
        if (busy) ImGui.TextDisabled("Working...");
        if (snap.Inputs.HistoryError is { } error)
        {
            ImGui.TextColored(StatusColors.Red, "Could not use Drydock's history: " + error);
            if (!busy && status.HistoryFailure is HistoryFailure.Corrupt or HistoryFailure.NewerSchema && ImGui.Button("Move history.db aside and start a new history"))
                StartHistoryWork(aside: true);
        }
        if (historyAsideError is { } asideError)
            ImGui.TextColored(StatusColors.Red, "Could not move the file: " + asideError);
        if (snap.History is not { } history)
        {
            if (snap.Inputs.HistoryError is null) ImGui.TextDisabled("Reading...");
            return;
        }

        var rows = history.Rows;
        var g = SalvageMath.FormatGil;
        if (rows.Count == 0)
        {
            ImGui.TextDisabled("No days recorded yet.");
            if (history.WhyNotRecording is { } why)
                ImGui.TextDisabled(why);
        }
        else
        {
            ImGui.TextUnformatted($"{rows.Count} {(rows.Count == 1 ? "day" : "days")} recorded, since {history.Since}");
            ImGui.TextDisabled("Fleet-wide: the character ticks on the Tracking tab do not apply here.");
            if (rows.Count >= 1 && history.WhyNotRecording is { } paused)
                ImGui.TextColored(StatusColors.Amber, "Not recording right now: " + paused);
        }
        if (rows.Count < 2)
        {
            // days brought in from a dropped plugin chart before Drydock has two of its own
            if (history.Charts.Count == 0) ImGui.TextDisabled("History starts today; charts fill in from tomorrow.");
            else DrawHistoryCharts(history, snap.Today);
        }
        else
        {
            var cal = snap.Inputs.Calibration;
            using (var table = ImRaii.Table("history-tiles", 2, ImGuiTableFlags.SizingStretchSame))
            {
                if (table)
                {
                    Tile(cal?.RealizedPerDay is { } real ? g(real) : "-", "Realized per day",
                        cal?.RealizedDays is { } span ? $"position over {span} days" : "needs two days with a position");
                    var net = snap.ModelledNet;
                    Tile(net is { } n ? g(n) : "-", "Modelled net per day", net is null ? "needs the Salvage tab's inputs" : "30-day production minus upkeep");
                }
            }
            if (cal is not null)
            {
                ImGui.TextDisabled(cal.FuelPerSector is not null || cal.KitsPerSector is not null
                    ? $"Measured per sector: ceruleum {(cal.FuelPerSector is { } f ? f.ToString("0.0000", CultureInfo.InvariantCulture) : "-")}, kits {(cal.KitsPerSector is { } k ? k.ToString("0.0000", CultureInfo.InvariantCulture) : "-")}, over {cal.SectorsSampled:N0} sectors"
                    : $"Use per sector is measured from {CalibrationMath.MinSectors} sectors up; {cal.SectorsSampled:N0} so far");
            }

            ImGui.Spacing();
            DrawHistoryCharts(history, snap.Today);
        }

        if (rows.Count > 0)
        {
            ImGui.Spacing();
            if (!confirmDeleteHistory)
            {
                if (!busy && ImGui.Button("Delete history")) confirmDeleteHistory = true;
            }
            else
            {
                ImGui.TextColored(StatusColors.Amber, $"Delete all {rows.Count} recorded days? This cannot be undone.");
                if (!busy && ImGui.Button("Yes, delete"))
                {
                    StartHistoryWork(aside: false);
                    confirmDeleteHistory = false;
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel")) confirmDeleteHistory = false;
            }
        }
        if (historyDeleteError is { } deleteError)
            ImGui.TextColored(StatusColors.Red, "Could not delete the history: " + deleteError);
    }

    private static void DrawHistoryCharts(HistoryView history, DateOnly today)
    {
        foreach (var chart in history.Charts)
        {
            HistoryChart(chart, today);
            if (history.GilPastNote is { } note && chart.Title.StartsWith("Liquid gil", StringComparison.Ordinal))
                ImGui.TextDisabled(note);
        }
    }

    private static void HistoryChart(HistoryChartData chart, DateOnly today)
    {
        ImGui.TextUnformatted(chart.Title);
        if (!chart.Enough)
        {
            ImGui.TextDisabled("Not enough data yet.");
            return;
        }
        var g = SalvageMath.FormatGil;
        DrawPlot($"##history-{chart.Title}", chart.Values, i => $"{DateLabels.Short(chart.Dates[i], today)}: {g(chart.Values[i])}", false,
            chart.Overlay, 70, chart.Days);
    }

    // ImGui's own plots show a raw "83: 7.878e+06" tooltip that cannot be turned off, so the plots are drawn here.
    // The width is the content width, never -1: -1 drew 4 px wide in game.
    // Lines are spaced by date when days is given (one per point, ascending), never by point index.
    // A faint line is drawn under the main one from faint, which shares its points and the y scale.
    private static void DrawPlot(string id, float[] values, Func<int, string> tip, bool bars, string overlay, float height, int[]? days = null,
        float[]? faint = null)
    {
        var size = new Vector2(Math.Max(ImGui.GetContentRegionAvail().X, S(10f)), S(height));
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var end = origin + size;
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(origin, end, ImGui.GetColorU32(ImGuiCol.FrameBg));
        var n = values.Length;
        if (n > 0)
        {
            var lo = bars ? 0f : faint is null ? values.Min() : Math.Min(values.Min(), faint.Min());
            var hi = faint is null ? values.Max() : Math.Max(values.Max(), faint.Max());
            if (hi <= lo) hi = lo + 1;
            var color = ImGui.GetColorU32(bars ? ImGuiCol.PlotHistogram : ImGuiCol.PlotLines);
            var pad = S(2);
            float Y(float v) => end.Y - pad - (v - lo) / (hi - lo) * (size.Y - 2 * pad);
            if (bars)
            {
                for (var i = 0; i < n; i++)
                {
                    var x0 = origin.X + size.X * i / n;
                    var x1 = origin.X + size.X * (i + 1) / n;
                    if (x1 - x0 > S(3)) x1 -= S(1);
                    dl.AddRectFilled(new Vector2(x0, Y(values[i])), new Vector2(x1, end.Y), color);
                }
            }
            else if (n > 1)
            {
                float X(int i) => days is null
                    ? origin.X + size.X * i / (n - 1)
                    : ChartMath.XAtDay(days[i], days[0], days[^1], origin.X, end.X);
                if (faint is not null)
                {
                    var dim = ImGui.GetColorU32(ImGuiCol.PlotLines, 0.35f);
                    for (var i = 1; i < n; i++)
                        dl.AddLine(new Vector2(X(i - 1), Y(faint[i - 1])), new Vector2(X(i), Y(faint[i])), dim, S(1.5f));
                }
                for (var i = 1; i < n; i++)
                    dl.AddLine(new Vector2(X(i - 1), Y(values[i - 1])), new Vector2(X(i), Y(values[i])), color, S(1.5f));
            }
        }
        dl.AddText(origin + new Vector2(S(4), S(2)), ImGui.GetColorU32(ImGuiCol.Text), overlay);
        if (hovered)
        {
            var idx = bars
                ? ChartMath.IndexAt(ImGui.GetMousePos().X, origin.X, end.X, n)
                : days is not null
                    ? ChartMath.NearestPointByDay(ImGui.GetMousePos().X, origin.X, end.X, days)
                    : ChartMath.NearestPoint(ImGui.GetMousePos().X, origin.X, end.X, n);
            if (idx is { } i) ImGui.SetTooltip(tip(i));
        }
    }

    private static void DrawRunway(StatusSnapshot snap, string label, int? stock, double? days)
    {
        if (stock is not { } s)
        {
            ImGui.TextDisabled($"{label}: unknown, AutoRetainer has no figure for some ticked character");
            return;
        }
        var text = days is { } d ? $"{label}: {s:N0}, {d.ToString("0", CultureInfo.InvariantCulture)} days" : $"{label}: {s:N0}, no runway until use is measured";
        if (days is { } r && r < snap.Settings.RunwayDays) ImGui.TextColored(StatusColors.Red, text);
        else ImGui.TextUnformatted(text);
    }

    private static void Tile(string value, string label, string? extra = null)
    {
        ImGui.TableNextColumn();
        BigFont.Text(value);
        ImGui.TextDisabled(label);
        if (extra is not null) ImGui.TextDisabled(extra);
    }

    private void DrawFleet(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.SubmarineTracker, PluginRequirements.AutoRetainer);
        if (!DrawGate(snap.Gates.Fleet)) return;

        var fleets = snap.TickedFleets!;
        var now = DateTime.UtcNow;
        var all = snap.TickedSubs;
        if (all.Count == 0)
        {
            ImGui.TextDisabled(TabGates.AllUnticked);
            return;
        }
        var farmingCount = snap.FarmingCount;
        ImGui.TextDisabled($"{all.Count} submarines, {all.Count(s => s.ReturnUtc <= now)} back" + (farmingCount is { } fc0 ? $", {fc0} farming" : ", no routes recorded yet"));

        var backOnly = configuration.FleetBackOnly;
        var shown = backOnly ? FleetSummary.BackOnly(fleets, now) : fleets;
        if (shown.Count > 0)
        {
            if (ImGui.SmallButton($"{(fleetAnyOpen ? "Collapse all" : "Expand all")}###fleet-fold"))
                fleetOpenPending = !fleetAnyOpen;
            ImGui.SameLine();
        }
        if (ImGui.Checkbox("Back only", ref backOnly))
        {
            configuration.FleetBackOnly = backOnly;
            configuration.Save();
            shown = backOnly ? FleetSummary.BackOnly(fleets, now) : fleets;
        }

        // every FC folds or opens, also the ones the filter hides, so unticking it shows them the same way
        if (fleetOpenPending is { } open)
        {
            var storage = ImGui.GetStateStorage();
            foreach (var f in fleets)
                storage.SetInt(ImGui.GetID(FleetHeaderId(f)), open ? 1 : 0);
        }
        fleetOpenPending = null;
        if (shown.Count == 0)
        {
            ImGui.TextDisabled(FleetSummary.NothingBackText(fleets, now));
            return;
        }

        var anyOpen = false;
        foreach (var whole in fleets)
        {
            var fc = backOnly ? FleetSummary.BackOnly(whole, now) : whole;
            if (fc is null) continue;
            var sent = snap.SentToday.GetValueOrDefault(fc.CharacterName);
            string header;
            if (backOnly) header = FleetSummary.BackOnlyHeader(fc, whole.Submarines.Count, sent);
            else
            {
                var next = fc.NextReturnUtc;
                var sentText = sent is null ? "" : $", {sent} sent today";
                header = $"{fc.CharacterName} «{fc.Tag}» {fc.World} - {fc.Submarines.Count} subs{sentText}, next back {(next <= now ? "now" : SubmarineTrackerDb.FormatCountdown(next - now))}";
            }
            // the id keeps the header open across frames while its text counts down
            if (!ImGui.CollapsingHeader(header + FleetHeaderId(fc), ImGuiTreeNodeFlags.DefaultOpen))
                continue;
            anyOpen = true;

            using (var table = ImRaii.Table($"fleet-{fc.CharacterName}-{fc.Tag}-{fc.World}", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
            {
                if (table)
                {
                    ImGui.TableSetupColumn("Submarine", ImGuiTableColumnFlags.WidthStretch, 3);
                    ImGui.TableSetupColumn("Rank", ImGuiTableColumnFlags.WidthFixed, S(50));
                    ImGui.TableSetupColumn("Route", ImGuiTableColumnFlags.WidthFixed, S(80));
                    ImGui.TableSetupColumn("Returns", ImGuiTableColumnFlags.WidthFixed, S(90));
                    ImGui.TableHeadersRow();

                    foreach (var s in fc.Submarines)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(s.Name);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(s.Rank.ToString());
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(s.Route.Count == 0 ? "-" : Routes.Label(s.Route, snap.Inputs.Sectors));
                        ImGui.TableNextColumn();
                        if (s.ReturnUtc <= now) ImGui.TextColored(StatusColors.Green, "Back");
                        else ImGui.TextUnformatted(SubmarineTrackerDb.FormatCountdown(s.ReturnUtc - now));
                    }
                }
            }
        }
        fleetAnyOpen = anyOpen;
    }

    private static string FleetHeaderId(FreeCompanyFleet fc) => $"###fc-{fc.CharacterName}-{fc.Tag}-{fc.World}";

    private static void FcCellText(FcCell cell)
    {
        ImGui.TextUnformatted(cell.Text);
        if (cell.Tooltip is { } tip && ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
    }

    private void DrawFcPoints(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.SubmarineTracker);
        if (!DrawGate(snap.Gates.FcPoints)) return;
        if (snap.FcPoints is not { } view)
        {
            ImGui.TextDisabled("Reading...");
            return;
        }

        ImGui.TextUnformatted(FcPointsText.Totals(view));
        ImGui.TextDisabled(FcPointsText.OncePerFc);
        ImGui.TextDisabled(FcPointsText.PriceLine(view));
        ImGui.TextDisabled(FcPointsText.WhenUpdated);

        var copy = CopyButton("fc-points");
        var footnotes = FcPointsText.Footnotes(view).ToList();
        var below = footnotes.Count * ImGui.GetTextLineHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        using (var table = ImRaii.Table("fc-points", 10, WideTable, new Vector2(0, -below)))
        {
            if (table)
            {
                ImGui.TableSetupScrollFreeze(1, 1);
                ImGui.TableSetupColumn("FC", ImGuiTableColumnFlags.WidthFixed, S(150));
                ImGui.TableSetupColumn("Characters", ImGuiTableColumnFlags.WidthFixed, S(220));
                ImGui.TableSetupColumn("Rank", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(45));
                ImGui.TableSetupColumn("Credits", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(80));
                ImGui.TableSetupColumn("As of", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(70));
                ImGui.TableSetupColumn("Tanks buyable", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(100));
                ImGui.TableSetupColumn("Tanks/day", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(75));
                ImGui.TableSetupColumn("Days from credits", ImGuiTableColumnFlags.WidthFixed, S(125));
                ImGui.TableSetupColumn("On hand", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(70));
                ImGui.TableSetupColumn("Days with stock", ImGuiTableColumnFlags.WidthFixed, S(115));
                ImGui.TableHeadersRow();
                // the days sort shortest first, the FCs that run out soonest
                var rows = Sorted("fc-points", snap, view.Rows, r => r.Name, FcPointsText.Members, r => r.Rank, r => r.Points, r => r.PointsAgeDays,
                    r => r.TanksBuyable, r => r.TanksPerDay, r => r.DaysFromPoints, r => r.TanksOnHand, r => r.DaysWithStock);
                if (copy)
                    ImGui.SetClipboardText(TableText.Build(["FC", "Characters", "Rank", "Credits", "Credits age (days)", "Tanks buyable", "Tanks/day",
                        "Days from credits", "On hand", "Days with stock"], rows,
                        r => [r.Name, FcPointsText.Members(r), r.Rank, r.Points, r.PointsAgeDays, r.TanksBuyable, r.TanksPerDay,
                            FcPointsText.WholeDays(r.DaysFromPoints), r.TanksOnHand, FcPointsText.WholeDays(r.DaysWithStock)]));
                foreach (var r in rows)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Name);
                    ImGui.TableNextColumn();
                    var members = FcPointsText.Members(r);
                    var clipped = ImGui.CalcTextSize(members).X > ImGui.GetContentRegionAvail().X;
                    ImGui.TextUnformatted(members);
                    if (clipped && ImGui.IsItemHovered()) ImGui.SetTooltip(members);
                    ImGui.TableNextColumn();
                    var rankCell = FcPointsText.Rank(r, view.RankNeeded);
                    if (r.RankBlocked)
                    {
                        ImGui.TextColored(StatusColors.Amber, rankCell.Text);
                        if (rankCell.Tooltip is { } rankTip && ImGui.IsItemHovered()) ImGui.SetTooltip(rankTip);
                    }
                    else FcCellText(rankCell);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Points is { } p ? p.ToString("N0", CultureInfo.InvariantCulture) : "-");
                    ImGui.TableNextColumn();
                    if (r.Stale) ImGui.TextColored(StatusColors.Amber, FcPointsText.Age(r.PointsAgeDays));
                    else ImGui.TextUnformatted(FcPointsText.Age(r.PointsAgeDays));
                    ImGui.TableNextColumn();
                    FcCellText(FcPointsText.Buyable(r));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.TanksPerDay is { } d ? d.ToString("0.0", CultureInfo.InvariantCulture) : "-");
                    ImGui.TableNextColumn();
                    FcCellText(FcPointsText.DaysFromPoints(r));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.TanksOnHand is { } h ? h.ToString("N0", CultureInfo.InvariantCulture) : "-");
                    ImGui.TableNextColumn();
                    FcCellText(FcPointsText.DaysWithStock(r));
                }
            }
        }

        foreach (var note in footnotes)
            ImGui.TextDisabled(note);
    }

    private void DrawRestock(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.SubmarineTracker);
        if (!DrawGate(snap.Gates.Restock)) return;
        if (snap.Restock is not { } view)
        {
            ImGui.TextDisabled("Reading...");
            return;
        }

        ImGui.TextUnformatted(view.Header);
        if (view.Rows.Count == 0)
        {
            ImGui.TextDisabled(RestockMath.NoUse);
            return;
        }
        if (view.StockUnknown) ImGui.TextDisabled(RestockMath.StockNote);

        static string Whole(long? v) => v is { } x ? x.ToString("N0", CultureInfo.InvariantCulture) : "-";
        static string Rate(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        var copy = CopyButton("restock");
        using (var table = ImRaii.Table("restock", 9, WideTable, Vector2.Zero))
        {
            if (table)
            {
                ImGui.TableSetupScrollFreeze(1, 1);
                ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthFixed, S(150));
                ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthFixed, S(100));
                ImGui.TableSetupColumn("Tanks on hand", ImGuiTableColumnFlags.WidthFixed, S(100));
                ImGui.TableSetupColumn("Tanks per day", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(100));
                ImGui.TableSetupColumn("Tanks to buy", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(95));
                ImGui.TableSetupColumn("Kits on hand", ImGuiTableColumnFlags.WidthFixed, S(90));
                ImGui.TableSetupColumn("Kits per day", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(90));
                ImGui.TableSetupColumn("Kits to buy", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(85));
                ImGui.TableSetupColumn("Kit cost (gil)", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(100));
                ImGui.TableHeadersRow();
                var rows = Sorted("restock", snap, view.Rows, r => r.Name, r => r.World, r => r.TanksOnHand, r => r.TanksPerDay, r => r.TanksToBuy,
                    r => r.KitsOnHand, r => r.KitsPerDay, r => r.KitsToBuy, r => r.KitCost);
                if (copy) ImGui.SetClipboardText(view.CopyText(rows));
                foreach (var r in rows)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.World);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Whole(r.TanksOnHand));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Rate(r.TanksPerDay));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Whole(r.TanksToBuy));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Whole(r.KitsOnHand));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Rate(r.KitsPerDay));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Whole(r.KitsToBuy));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Whole(r.KitCost));
                }
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted("Total");
                ImGui.TableNextColumn();
                ImGui.TableNextColumn();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Rate(view.TanksPerDay));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Whole(view.TanksToBuy));
                ImGui.TableNextColumn();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Rate(view.KitsPerDay));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Whole(view.KitsToBuy));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Whole(view.KitCost));
            }
        }
    }

    private static string Range(long lo, long hi, string format) =>
        lo == hi ? lo.ToString(format, CultureInfo.InvariantCulture) : lo.ToString(format, CultureInfo.InvariantCulture) + "-" + hi.ToString(format, CultureInfo.InvariantCulture);

    private static string Dates(DateOnly best, DateOnly worst, DateOnly today) =>
        best == worst ? DateLabels.Short(best, today) : DateLabels.Short(best, today) + " - " + DateLabels.Short(worst, today);

    private static string CycleFrom(CycleSource source) =>
        source switch { CycleSource.Measured => "measured", CycleSource.Cadence => "cadence", _ => "voyage" };

    // the screen's ranges split into best and worst columns; days and dates are the typical ones when the row shows a *
    private static object?[] LevellingCells(LevellingEntry e)
    {
        var est = e.Estimate;
        var t = e.Typical;
        var onRoute = t is null && est is { DaysBest: not null, DaysWorst: not null, EtaBest: not null, EtaWorst: not null };
        return
        [
            e.Character, e.Hull, e.Rank, e.RouteLabel, est?.VoyageHours, est?.CycleHours, est is null ? null : CycleFrom(est.CycleSource),
            est?.ExpWorst, est?.ExpBest,
            t?.DaysBest ?? (onRoute ? est!.DaysBest : null), t?.DaysWorst ?? (onRoute ? est!.DaysWorst : null),
            t?.EtaBest ?? (onRoute ? est!.EtaBest : null), t?.EtaWorst ?? (onRoute ? est!.EtaWorst : null),
            t is not null ? "typical" : onRoute ? "current route" : null, e.Problem,
        ];
    }

    private void DrawLevelling(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.SubmarineTracker);
        if (!DrawGate(snap.Gates.Levelling)) return;

        var view = snap.Levelling!;
        var all = snap.TickedSubs;
        var plan = view.Plan;
        var target = plan.TargetRank;
        var today = snap.Today;
        var entries = plan.Entries;
        if (view.FallbackNote is { } expNote)
            ImGui.TextDisabled(expNote);

        if (entries.Count == 0)
        {
            ImGui.TextColored(StatusColors.Green, $"All {all.Count} hulls are on a farming route.");
        }
        else
        {
            ImGui.TextUnformatted($"{entries.Count} hulls not farming" + (view.LastEta is { } last ? $", the last one reaches rank {target} by {DateLabels.Short(last, today)} at the worst" : ""));
            if (view.Unestimated > 0)
                ImGui.TextDisabled($"{view.Unestimated} of them cannot be estimated yet; the table says why.");
            var copy = CopyButton("levelling-hulls");
            using (var table = ImRaii.Table("levelling-hulls", 9, SortableTable))
            {
                if (table)
                {
                    ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch, 3);
                    ImGui.TableSetupColumn("Submarine", ImGuiTableColumnFlags.WidthStretch, 3);
                    ImGui.TableSetupColumn("Rank", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(45));
                    ImGui.TableSetupColumn("Route", ImGuiTableColumnFlags.WidthFixed, S(70));
                    ImGui.TableSetupColumn("Voyage", ImGuiTableColumnFlags.WidthFixed, S(60));
                    ImGui.TableSetupColumn("Cycle", ImGuiTableColumnFlags.WidthFixed, S(115));
                    ImGui.TableSetupColumn("EXP per voyage", ImGuiTableColumnFlags.WidthStretch | BigFirst, 3);
                    ImGui.TableSetupColumn($"Days to {target}", ImGuiTableColumnFlags.WidthFixed, S(90));
                    ImGui.TableSetupColumn($"Reaches {target}", ImGuiTableColumnFlags.WidthStretch, 3);
                    ImGui.TableHeadersRow();
                    // days and dates sort by the worst case, the figure the projection uses
                    var rows = Sorted("levelling-hulls", snap, entries, e => e.Character, e => e.Hull, e => e.Rank, e => e.RouteLabel.Length == 0 ? null : e.RouteLabel,
                        e => e.Estimate?.VoyageHours, e => e.Estimate?.CycleHours, e => e.Estimate?.ExpWorst, e => e.DaysWorst, e => e.EtaWorst);
                    if (copy)
                        ImGui.SetClipboardText(TableText.Build(["Character", "Submarine", "Rank", "Route", "Voyage (h)", "Cycle (h)", "Cycle from",
                            "EXP per voyage worst", "EXP per voyage best", $"Days to {target} best", $"Days to {target} worst",
                            $"Reaches {target} best", $"Reaches {target} worst", "Days from", "Problem"], rows, LevellingCells));
                    foreach (var e in rows)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(e.Character);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(e.Hull);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(e.Rank.ToString());
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(e.RouteLabel.Length == 0 ? "-" : e.RouteLabel);
                        if (e.Estimate is { } est)
                        {
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(est.VoyageHours.ToString("0.0", CultureInfo.InvariantCulture) + " h");
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(est.CycleHours.ToString("0.0", CultureInfo.InvariantCulture) + " h " + CycleFrom(est.CycleSource));
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(Range(est.ExpWorst, est.ExpBest, "N0"));
                        }
                        else
                        {
                            ImGui.TableNextColumn();
                            ImGui.TextDisabled("-");
                            ImGui.TableNextColumn();
                            ImGui.TextDisabled("-");
                            ImGui.TableNextColumn();
                            ImGui.TextDisabled(e.Problem ?? "-");
                        }
                        ImGui.TableNextColumn();
                        if (e.Typical is { } t)
                        {
                            ImGui.TextUnformatted(Range(t.DaysBest, t.DaysWorst, "0") + " *");
                            if (ImGui.IsItemHovered())
                                ImGui.SetTooltip("Typical for a sub at this rank that moves to better routes as it levels.\nThe current route on its own would take longer.");
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(Dates(t.EtaBest, t.EtaWorst, today));
                        }
                        else if (e.Estimate is { DaysBest: { } db, DaysWorst: { } dw, EtaBest: { } eb, EtaWorst: { } ew })
                        {
                            ImGui.TextUnformatted(Range(db, dw, "0"));
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(Dates(eb, ew, today));
                        }
                        else
                        {
                            ImGui.TextDisabled("-");
                            ImGui.TableNextColumn();
                            ImGui.TextDisabled("-");
                        }
                    }
                }
            }
            ImGui.TextDisabled("Days without * assume the sub stays on its current route; a route change resets the estimate.");
            if (entries.Any(x => x.Typical is not null))
                ImGui.TextDisabled("Days with * are typical for a sub at that rank that moves to better routes as it levels, measured from 68 subs levelled from rank 1.");
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Rank spread");
        ImGui.TextDisabled($"1-49: {view.Under50}");
        ImGui.TextDisabled($"50-74: {view.From50To74}");
        ImGui.TextDisabled($"75-84: {view.From75To84}");
        ImGui.TextDisabled($"85+: {view.From85}");
    }

    private void DrawTracking(StatusSnapshot snap)
    {
        DrawStale(snap, PluginRequirements.AutoRetainer, PluginRequirements.SubmarineTracker);
        if (!DrawGate(snap.Gates.Tracking)) return;
        var tracking = snap.Tracking!;
        var excluded = configuration.ExcludedCharacters;
        // the rows may show stand-ins; the tick is saved under the real key either way
        bool Off(TrackedCharacter c) => c.ExcludedByAutoRetainer || excluded.Contains(snap.SavedKey(c.Key));
        foreach (var note in snap.TrackingNotes)
            ImGui.TextDisabled(note);

        if (tracking.SentToday is { } sentToday) ImGui.TextDisabled($"{sentToday} sent today");
        else ImGui.TextDisabled("AutoRetainer has no voyage record for these characters");
        if (TabGates.ExcludedByAutoRetainerNote(tracking) is { } arNote)
            ImGui.TextDisabled(arNote);
        if (tracking.Characters.All(Off))
            ImGui.TextColored(StatusColors.Amber, TabGates.AllUnticked);
        var copy = CopyButton("tracking-characters");
        using (var table = ImRaii.Table("tracking-characters", 8, SortableTable))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Include", ImGuiTableColumnFlags.WidthFixed, S(65));
                ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch, 3);
                ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Subs", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(40));
                ImGui.TableSetupColumn("Sent today", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(90));
                ImGui.TableSetupColumn("Days silent", ImGuiTableColumnFlags.WidthFixed | BigFirst, S(90));
                ImGui.TableSetupColumn("Ceruleum", ImGuiTableColumnFlags.WidthFixed, S(75));
                ImGui.TableSetupColumn("Repair kits", ImGuiTableColumnFlags.WidthFixed, S(90));
                ImGui.TableHeadersRow();

                // Include sorts unticked first; ceruleum and kits lowest first, the ones that need a restock
                var rows = Sorted("tracking-characters", snap, tracking.Characters, c => Off(c) ? 0 : 1, c => c.Name, c => c.World,
                    c => tracking.HullsKnown ? c.Hulls : null, c => c.SentToday, c => c.DaysSilent, c => c.Ceruleum, c => c.RepairKits);
                if (copy)
                    ImGui.SetClipboardText(TableText.Build(["Include", "Character", "World", "Subs", "Sent today", "Days silent", "Ceruleum", "Repair kits"], rows,
                        c => [Off(c) ? "no" : "yes", c.Name, c.World, tracking.HullsKnown ? c.Hulls : null, c.SentToday, c.DaysSilent, c.Ceruleum, c.RepairKits]));
                foreach (var c in rows)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    if (c.ExcludedByAutoRetainer)
                    {
                        // shown off whatever the saved tick is, which stays as it was for when AutoRetainer's flag is cleared
                        var off = false;
                        using (ImRaii.Disabled())
                            ImGui.Checkbox($"##include-{c.Key}", ref off);
                        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                            ImGui.SetTooltip(TabGates.ExcludedByAutoRetainer);
                    }
                    else
                    {
                        var key = snap.SavedKey(c.Key);
                        var included = !excluded.Contains(key);
                        if (ImGui.Checkbox($"##include-{c.Key}", ref included))
                        {
                            if (included) excluded.Remove(key);
                            else excluded.Add(key);
                            configuration.Save();
                            status.Recompute();
                            onExclusionsChanged();
                        }
                    }
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.World);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(tracking.HullsKnown ? c.Hulls.ToString() : "-");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.SentToday?.ToString() ?? "-");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.DaysSilent switch { null => "-", 0 => "today", var d => d.ToString() });
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.Ceruleum?.ToString() ?? "-");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.RepairKits?.ToString() ?? "-");
                }
            }
        }

        if (tracking.Phantoms.Count > 0 || snap.OldCompanies.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextUnformatted("Ignored entries");
            foreach (var p in tracking.Phantoms)
                ImGui.TextDisabled($"{p.Character}: {p.Entry} (in AutoRetainer, not in Submarine Tracker)");
            foreach (var o in snap.OldCompanies)
                ImGui.TextDisabled($"{o.Character}: {(o.Tag.Length > 0 ? "FC <" + o.Tag + ">" : "an old FC")} with {o.Submarines} sub{(o.Submarines == 1 ? "" : "s")} (Submarine Tracker remembers it, the character is in another FC now; its loot still counts)");
        }
    }

    private void DrawStatusStrip(StatusSnapshot snap)
    {
        foreach (var r in snap.Results)
        {
            ImGui.TextColored(StatusColors.For(r), "●");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{r.Requirement.DisplayName}: {StatusColors.Label(r.Status)}");
            ImGui.SameLine();
            ImGui.TextUnformatted(r.Requirement.DisplayName);
            ImGui.SameLine();
        }

        ImGui.TextDisabled(snap.RefreshedText);
        ImGui.SameLine();
        if (ImGui.Button("Refresh")) status.Refresh();

        if (snap.NeedsText is { } needs)
        {
            ImGui.TextColored(StatusColors.Red, needs);
            ImGui.SameLine();
            if (ImGui.Button("Open setup")) openSetup();
        }
    }
}
