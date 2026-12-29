using Drydock.Core.Plugins;
using Drydock.Core.Sources;

namespace Drydock.Core.Fleet;

/// <summary>The settings the derived figures depend on, copied out of the configuration so a worker never reads a list the draw thread edits.</summary>
public sealed record ViewSettings(
    IReadOnlySet<string> Excluded,
    int SilentDays,
    int LowCeruleum,
    int LowRepairKits,
    int RunwayDays,
    int ResendCadenceHours,
    int TargetRank,
    long GilTarget,
    int FuelPrice,
    int KitPrice,
    double FuelPerSector,
    double KitsPerSector,
    bool UseMeasuredRates,
    long MilestoneStep = ProjectionMath.DefaultMilestoneStep,
    int FcPointsStaleDays = FcPointsMath.DefaultStaleDays,
    int RestockDays = RestockMath.DefaultDays,
    bool Privacy = false)
{
    public WarningThresholds Thresholds => new(SilentDays, LowCeruleum, LowRepairKits, RunwayDays);
}

/// <summary>Everything the sources gave, as read; the derived figures are built from this and the settings, never the other way round.</summary>
public sealed record SourceInputs(
    IReadOnlyList<PluginCheckResult> Results,
    FleetRead? Fleet,
    AutoRetainerRead? AutoRetainer,
    LootRead? Loot,
    InventoryRead? Inventory,
    KitPriceRead? KitPrice,
    DateTime? LastRefreshLocal,
    IReadOnlyList<SalvageItem>? SalvageNames,
    IReadOnlyDictionary<uint, SectorInfo> Sectors,
    SubmarineGameData? GameData,
    string? GameDataError,
    IReadOnlyList<HistoryRow>? HistoryRows,
    string? HistoryError,
    Calibration? Calibration)
{
    public static SourceInputs Empty { get; } = new([], null, null, null, null, null, null, null, Routes.DefaultSectors, null, null, null, null, null);

    /// <summary>The Ceruleum Tank's company credit price from the game's Company Credit Exchange list; null when it was not read.</summary>
    public int? TankCreditPriceFromGame { get; init; }

    /// <summary>The FC rank that list asks for the tank; null when it was not read.</summary>
    public int? TankRankFromGame { get; init; }

    /// <summary>Liquid gil per date brought in from a dropped plugin (history.db's gil_past); null when it was not read.</summary>
    public IReadOnlyList<GilDay>? GilPast { get; init; }
}

/// <summary>What each tab's gate says, decided once per snapshot.</summary>
public sealed record SnapshotGates(
    TabGate Fleet,
    TabGate Tracking,
    TabGate Ticked,
    TabGate Loot,
    TabGate Production,
    TabGate Projection,
    TabGate Gil,
    TabGate Levelling,
    TabGate FcPoints,
    TabGate Restock);

public sealed record LevellingView(
    LevellingPlan Plan,
    int ExpUnknown,
    int Unestimated,
    DateOnly? LastEta,
    string? FallbackNote,
    int Under50,
    int From50To74,
    int From75To84,
    int From85);

/// <param name="Holdings">Null without AutoRetainer.</param>
/// <param name="NoGil">Where the start comes from when AutoRetainer's gil cannot be read.</param>
/// <param name="Result">Null when the start position has no gil figure to stand on.</param>
/// <param name="BestCurve">The curve with every levelling hull farming at its best-case date, on the same dates as
/// <see cref="ProjectionResult.Curve"/>; null without a levelling plan or when it never differs.</param>
public sealed record ProjectionView(
    HoldingsSummary? Holdings,
    ProjectionStartView? NoGil,
    bool HasPlan,
    ProjectionResult? Result,
    float[] CurveValues,
    int[] CurveDays,
    string CurveOverlay,
    IReadOnlyList<ProjectionPoint>? BestCurve = null,
    float[]? BestValues = null);

/// <param name="Values">Empty below two points, which the tab says as "Not enough data yet".</param>
public sealed record HistoryChartData(string Title, DateOnly[] Dates, float[] Values, int[] Days, string Overlay)
{
    public bool Enough => Values.Length >= 2;
}

/// <param name="GilPastNote">"Before Nov 3: gil from CashFlow's records." under the liquid gil chart when it shows any day brought in; else null.</param>
public sealed record HistoryView(
    IReadOnlyList<HistoryRow> Rows,
    string? Since,
    string? WhyNotRecording,
    IReadOnlyList<HistoryChartData> Charts,
    string? GilPastNote = null);

// everything a frame draws, built on the worker and swapped in whole so a frame never mixes old and new
public sealed record StatusSnapshot(long Version, DateOnly Today, SourceInputs Inputs, ViewSettings Settings, SourceReads Reads)
{
    public IReadOnlyList<PluginCheckResult> Results => Inputs.Results;

    public SnapshotGates Gates { get; init; } = null!;

    public IReadOnlyList<(PluginRequirement Requirement, string Note)> StaleNotes { get; init; } = [];
    public string RefreshedText { get; init; } = "";
    public string? NeedsText { get; init; }

    /// <summary>The ticked characters' companies; null until the fleet was read.</summary>
    public IReadOnlyList<FreeCompanyFleet>? TickedFleets { get; init; }
    public IReadOnlyList<SubmarineRow> TickedSubs { get; init; } = [];
    public int? FarmingCount { get; init; }
    public IReadOnlyDictionary<string, int?> SentToday { get; init; } = new Dictionary<string, int?>();

    public RateChoice Rates { get; init; } = null!;
    public string RatesText { get; init; } = "";
    public KitPriceChoice KitPriceChoice { get; init; } = null!;
    public string KitPriceText { get; init; } = "";

    public SalvageEconomics? Economics { get; init; }
    /// <summary>The economics the Overview shows: null behind a closed loot gate.</summary>
    public SalvageEconomics? TileEconomics { get; init; }
    public string? TileEconomicsReason { get; init; }
    public float[] DailyValues { get; init; } = [];
    public string DailyRange { get; init; } = "";
    public long? ModelledNet { get; init; }
    public IReadOnlyList<FleetWarning>? Warnings { get; init; }

    public SalvageBacklog? Backlog { get; init; }
    public string? BacklogReason { get; init; }
    public string? SuppliesNote { get; init; }
    public string? BacklogByCharacterNote { get; init; }
    public IReadOnlyList<string> TrackingNotes { get; init; } = [];

    /// <summary>FCs Submarine Tracker remembers for characters now in another FC; their subs count nowhere.</summary>
    public IReadOnlyList<OldCompany> OldCompanies { get; init; } = [];

    public HoldingsSummary? Holdings { get; init; }
    public LevellingView? Levelling { get; init; }
    public ProjectionView? Projection { get; init; }
    public HistoryView? History { get; init; }
    /// <summary>The FC Points tab; null behind a closed FcPoints gate.</summary>
    public FcPointsView? FcPoints { get; init; }
    /// <summary>The Restock tab; null behind a closed Restock gate.</summary>
    public RestockView? Restock { get; init; }
    /// <summary>Null behind a closed Ticked gate, where the Overview draws the gate instead.</summary>
    public OverviewView? Overview { get; init; }

    public TrackingRead? Tracking => Reads.Tracking;

    /// <summary>Privacy mode's stand-ins; null when it is off. <see cref="Inputs"/> and <see cref="Settings"/> stay real.</summary>
    public NameMask? Mask { get; init; }

    /// <summary>Saved Name@World keys as this snapshot's reads spell them.</summary>
    public IReadOnlySet<string> ShownKeys(IReadOnlySet<string> saved) => Mask?.Keys(saved) ?? saved;

    /// <summary>The key a tick is saved under for a character this snapshot shows.</summary>
    public string SavedKey(string shownKey) => Mask?.RealKey(shownKey) ?? shownKey;
}

// pure on purpose: a recompute from the cached reads has to land on the same numbers as a fresh read
public static class SnapshotBuilder
{
    public static TrackingRead? Join(FleetRead? fleet, AutoRetainerRead? autoRetainer, DateOnly today, TimeZoneInfo zone) =>
        autoRetainer?.Characters is { } characters
            ? FleetTracking.JoinAll(fleet?.Fleets, characters, FleetTracking.DayKey(today, zone))
            : null;

    public static StatusSnapshot Build(SourceInputs raw, ViewSettings settings, long version, DateTime nowUtc, TimeZoneInfo zone)
    {
        // the names are swapped before anything is derived, so every string built from them, and the ticks matched
        // against them, use the stand-ins; the snapshot keeps the real reads for the next recompute
        var mask = settings.Privacy ? NameMask.Of(raw) : null;
        var shown = mask?.Apply(raw) ?? raw;
        var s = mask is null ? settings : settings with { Excluded = mask.Keys(settings.Excluded) };

        // subs of an FC the character has since left are not part of any figure; their loot still counts, it was earned
        IReadOnlyList<OldCompany> oldCompanies = [];
        var inputs = shown;
        if (shown.Fleet?.Fleets is { } all)
        {
            var (current, old) = OldCompanies.Split(all, shown.AutoRetainer?.Characters);
            oldCompanies = old;
            if (old.Count > 0) inputs = shown with { Fleet = shown.Fleet with { Fleets = current } };
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        // AutoRetainer's "exclude from deployables" takes a character out of every submarine figure; its gil, held salvage and supply stock stay
        var excluded = CharacterFilter.WithAutoRetainer(s.Excluded, inputs.AutoRetainer?.Characters);
        var subsView = s with { Excluded = excluded };
        var results = inputs.Results;
        var tracking = Join(inputs.Fleet, inputs.AutoRetainer, today, zone);
        var reads = new SourceReads(results, inputs.Fleet, inputs.AutoRetainer, inputs.Loot, tracking);

        var plan = Plan(inputs, subsView, today, nowUtc);
        var rates = RateChoice.Choose(inputs.Calibration, s.UseMeasuredRates, s.FuelPerSector, s.KitsPerSector);
        var kitChoice = KitPriceChoice.Choose(inputs.KitPrice, s.KitPrice);
        // the ticks alone: an excluded character's subs leave the economics through its flag on tracking, its stock stays
        var economics = Economics(inputs, tracking, s, rates, kitChoice.Price, today, zone);

        var gates = new SnapshotGates(
            TabGates.Fleet(reads),
            TabGates.Tracking(reads),
            TabGates.Ticked(reads, excluded),
            TabGates.Loot(reads, excluded),
            TabGates.Production(reads, excluded),
            TabGates.Projection(reads, excluded, economics),
            TabGates.Gil(reads, s.Excluded),
            TabGates.Levelling(reads, excluded, inputs.GameData is not null, inputs.GameDataError),
            TabGates.FcPoints(reads, s.Excluded),
            TabGates.Restock(reads, excluded));

        var tileEconomics = gates.Loot.IsOpen ? economics : null;
        var backlogReason = TabGates.BacklogReason(results, inputs.Inventory, inputs.AutoRetainer);
        SalvageBacklog? backlog = null;
        if (backlogReason is null)
        {
            // no AutoRetainer: every owner falls into the "Other" group and the ticks cannot apply
            backlog = BacklogMath.Compute(inputs.Inventory!.Rows!, inputs.SalvageNames ?? SalvageTable.Defaults, inputs.AutoRetainer?.Characters ?? [], s.Excluded);
        }
        var holdings = inputs.AutoRetainer?.Characters is { } characters ? HoldingsMath.Compute(characters, backlog, s.Excluded) : null;

        var ticked = inputs.Fleet?.Fleets is { } fleets ? CharacterFilter.Apply(fleets, excluded) : null;
        var subs = ticked is null ? [] : ticked.SelectMany(f => f.Submarines).ToList();
        // keyed by name alone, since a company row carries the FC's world, not the character's; two characters
        // sharing a full name across worlds are ambiguous, so a count that differs between them is not shown
        var sent = new Dictionary<string, int?>(StringComparer.Ordinal);
        if (tracking is not null)
        {
            foreach (var c in tracking.Characters)
            {
                if (sent.TryGetValue(c.Name, out var existing))
                {
                    if (existing != c.SentToday) sent[c.Name] = null;
                }
                else sent[c.Name] = c.SentToday;
            }
        }

        var stale = new List<(PluginRequirement, string)>();
        foreach (var r in results)
        {
            if (TabGates.StaleNotes([r], r.Requirement) is [var note]) stale.Add((r.Requirement, note));
        }
        var problems = results.Where(r => r.BlocksStartup).ToList();

        var g = SalvageMath.FormatGil;
        var farmingCount = OverviewTiles.FarmingCount(subs);
        var warnings = gates.Ticked.IsOpen ? FleetWarnings.Compute(tracking!, s.Thresholds, excluded, tileEconomics) : null;
        var projection = gates.Projection.IsOpen ? ProjectionOf(reads, subsView, economics!, holdings, backlog, plan, today, g) : null;
        var tileReason = TabGates.TileReason(gates.Loot) ?? (tileEconomics is null ? "reading" : null);
        var suppliesNote = TabGates.SuppliesNote(reads);
        return new StatusSnapshot(version, today, raw, settings, reads)
        {
            Mask = mask,
            OldCompanies = oldCompanies,
            Gates = gates,
            StaleNotes = stale,
            RefreshedText = inputs.LastRefreshLocal is { } last ? $"refreshed {last:HH:mm:ss}" : "not refreshed",
            NeedsText = problems.Count > 0 ? "Needs: " + string.Join(", ", problems.Select(p => p.Requirement.DisplayName)) : null,
            TickedFleets = ticked,
            TickedSubs = subs,
            FarmingCount = farmingCount,
            SentToday = sent,
            Rates = rates,
            RatesText = rates.Text,
            KitPriceChoice = kitChoice,
            KitPriceText = KitPriceChoice.Explain(inputs.KitPrice, s.KitPrice),
            Economics = economics,
            TileEconomics = tileEconomics,
            TileEconomicsReason = tileReason,
            DailyValues = economics?.Daily.Select(d => (float)d.Value).ToArray() ?? [],
            DailyRange = economics is { Daily: { Count: > 0 } daily } ? DateLabels.Range(daily[0].Date, daily[^1].Date, today) : "",
            ModelledNet = gates.Production.IsOpen ? economics?.NetPerDay : null,
            Warnings = warnings,
            Backlog = backlog,
            BacklogReason = backlogReason,
            SuppliesNote = suppliesNote,
            BacklogByCharacterNote = TabGates.BacklogByCharacterNote(results),
            TrackingNotes = TabGates.TrackingNotes(results),
            Holdings = holdings,
            Levelling = plan is null ? null : LevellingOf(plan, results, subs),
            Projection = projection,
            History = HistoryOf(inputs, today, g),
            FcPoints = gates.FcPoints.IsOpen ? FcPointsOf(inputs, s, excluded, economics, rates, gates.Production, nowUtc) : null,
            Restock = gates.Restock.IsOpen && economics is not null
                ? RestockMath.Compute(tracking!, inputs.Fleet!.Fleets!, excluded, economics.Model, rates.FuelPerSector, rates.KitsPerSector, kitChoice.Price, s.RestockDays,
                    inputs.Loot!.HasSectors ? EndgameRule.ByRoute : EndgameRule.ByRank85)
                : null,
            Overview = gates.Ticked.IsOpen
                ? OverviewCards.Build(subs, farmingCount, tracking, subsView, tileEconomics, tileReason, gates.Gil, holdings, backlogReason, projection?.Result, suppliesNote, warnings, today)
                : null,
        };
    }

    private static LevellingPlan? Plan(SourceInputs inputs, ViewSettings s, DateOnly today, DateTime nowUtc)
    {
        if (inputs.GameData is not { } data || inputs.Fleet?.Fleets is not { } fleets) return null;
        return LevellingPlanner.Compute(
            CharacterFilter.Apply(fleets, s.Excluded), inputs.AutoRetainer?.Characters ?? [], data, today, s.TargetRank, s.ResendCadenceHours,
            inputs.Loot?.Rows is { } rows ? CharacterFilter.Apply(rows, s.Excluded) : null,
            nowUtc,
            labels: inputs.Sectors);
    }

    private static SalvageEconomics? Economics(SourceInputs inputs, TrackingRead? tracking, ViewSettings s, RateChoice rates, int kitPrice, DateOnly today, TimeZoneInfo zone)
    {
        if (inputs.Loot is not { Rows: { } loot } lootRead || inputs.Fleet?.Fleets is not { } fleets)
            return null;
        // null tracking (no AutoRetainer): the stock and runway are then unknown, everything else comes from the loot
        return SalvageMath.ComputeFor(
            loot,
            lootRead.HasSectors,
            fleets,
            tracking,
            s.Excluded,
            new EconomicsSettings(rates.FuelPerSector, rates.KitsPerSector, s.FuelPrice, kitPrice, s.RunwayDays),
            today,
            zone);
    }

    private static LevellingView LevellingOf(LevellingPlan plan, IReadOnlyList<PluginCheckResult> results, IReadOnlyList<SubmarineRow> subs)
    {
        var entries = plan.Entries;
        var expUnknown = entries.Count(x => x.ExpUnknown);
        var late = entries.Where(e => e.EtaWorst is not null).Select(e => e.EtaWorst!.Value).ToList();
        return new LevellingView(
            plan,
            expUnknown,
            entries.Count(e => e.Estimate is null && e.Typical is null),
            late.Count > 0 ? late.Max() : null,
            TabGates.LevellingFallbackNote(results, expUnknown),
            subs.Count(x => x.Rank < 50),
            subs.Count(x => x.Rank is >= 50 and < 75),
            subs.Count(x => x.Rank is >= 75 and < 85),
            subs.Count(x => x.Rank >= 85));
    }

    private static ProjectionView ProjectionOf(
        SourceReads reads, ViewSettings s, SalvageEconomics e, HoldingsSummary? holdings, SalvageBacklog? backlog, LevellingPlan? plan, DateOnly today,
        Func<double, string> g)
    {
        // AutoRetainer carries the gil; without it the projection starts from unsold salvage (Allagan Tools) or from 0
        ProjectionStartView? noGil = null;
        long position;
        if (holdings is not null)
        {
            if (holdings.NoLiquidData) return new(holdings, null, plan is not null, null, [], [], "");
            position = holdings.Position;
        }
        else
        {
            noGil = ProjectionStart.WithoutGil(backlog);
            position = noGil.Position;
        }

        var subs = CharacterFilter.Apply(reads.Fleet!.Fleets!, s.Excluded).SelectMany(f => f.Submarines).ToList();
        var farming = subs.Count(x => x.RouteClass == RouteClass.Farming);
        // worst-case ETA on purpose. if it's off, the hull starts farming early, which is the better way to be wrong.
        // the best case is only the faint second line on the chart; every figure stays on the worst case.
        static List<double> Etas(LevellingPlan plan, Func<LevellingEntry, int?> days) =>
            plan.Entries.Select(x => days(x) is { } d ? (double)d : double.PositiveInfinity).ToList();
        var etas = plan is not null
            ? Etas(plan, x => x.DaysWorst)
            : Enumerable.Repeat(double.PositiveInfinity, subs.Count - farming).ToList();
        var m = e.Model;
        ProjectionResult Run(List<double> levelling) => ProjectionMath.Compute(
            position, farming, levelling, m.PerHull, m.SecPerEnd, m.SecPerLvl, m.CostPerSector,
            farming + levelling.Count, m.PerDay, m.UpkeepDay, s.GilTarget, today, s.MilestoneStep);
        var result = Run(etas);
        var best = plan is not null ? Run(Etas(plan, x => x.DaysBest)).Curve : null;
        if (best is not null && best.Select(c => c.Value).SequenceEqual(result.Curve.Select(c => c.Value))) best = null;

        var values = result.Curve.Select(c => (float)c.Value).ToArray();
        var bestValues = best?.Select(c => (float)c.Value).ToArray();
        var shown = bestValues is null ? values : [.. values, .. bestValues];
        var overlay = $"{DateLabels.Range(result.Curve[0].Date, result.Curve[^1].Date, today)}, {g(shown.Min())} to {g(shown.Max())}";
        return new(holdings, noGil, plan is not null, result, values, result.Curve.Select(c => c.Date.DayNumber).ToArray(), overlay, best, bestValues);
    }

    // the ticks alone keep an FC on the tab; the AutoRetainer exclusion only takes its hulls out of the use
    private static FcPointsView FcPointsOf(
        SourceInputs inputs, ViewSettings s, IReadOnlySet<string> subsExcluded, SalvageEconomics? economics, RateChoice rates, TabGate production, DateTime nowUtc) =>
        FcPointsMath.Compute(
            inputs.AutoRetainer!.Characters!,
            inputs.AutoRetainer.Companies,
            inputs.Fleet?.Fleets,
            s.Excluded,
            subsExcluded,
            production.IsOpen ? economics?.Model : null,
            rates.FuelPerSector,
            TankPrice.Choose(inputs.TankCreditPriceFromGame),
            nowUtc,
            s.FcPointsStaleDays,
            FcPointsMath.RankNeededFrom(inputs.TankRankFromGame),
            inputs.Loot?.HasSectors == false ? EndgameRule.ByRank85 : EndgameRule.ByRoute,
            TabGates.FcDaysReason(production, economics));

    private static HistoryView? HistoryOf(SourceInputs inputs, DateOnly today, Func<double, string> g)
    {
        if (inputs.HistoryRows is not { } rows) return null;
        var why = HistoryRecorder.WhyNotRecording(inputs.Results, inputs.Fleet, inputs.Loot);
        var charts = new List<HistoryChartData>();
        var (liquid, pastShown, lastFilled) = HistoryMath.LiquidSeries(rows, inputs.GilPast);
        string? pastNote = null;
        var allPositions = rows.Count >= 2 && rows.All(r => r.Position.HasValue);
        if (rows.Count >= 2 && allPositions)
        {
            var range = DateLabels.Range(rows[0].DateValue, rows[^1].DateValue, today);
            charts.Add(Chart("Position (gil and unsold salvage)", rows.Select(r => (r.DateValue, (float)r.Position!.Value)), range, g));
        }
        // the days brought in from a dropped plugin hold gil only, so they show on the liquid chart, beside the position one when that shows
        if (!allPositions || pastShown)
        {
            var title = allPositions ? "Liquid gil" : "Liquid gil (position needs Allagan Tools on every day)";
            var chart = liquid.Count >= 2
                ? Chart(title, liquid.Select(p => (p.Date, (float)p.Liquid)), DateLabels.Range(liquid[0].Date, liquid[^1].Date, today), g)
                : new HistoryChartData(title, [], [], [], "");
            if (rows.Count >= 2 || chart.Enough) charts.Add(chart);
            if (pastShown && chart.Enough) pastNote = HistoryMath.GilPastNote(rows, today, lastFilled);
        }
        if (rows.Count >= 2)
        {
            var range = DateLabels.Range(rows[0].DateValue, rows[^1].DateValue, today);
            charts.Add(Chart("Hulls farming", rows.Select(r => (r.DateValue, (float)r.Farming)), range, g));
            charts.Add(Chart("Ceruleum stock", rows.Where(r => r.Ceruleum.HasValue).Select(r => (r.DateValue, (float)r.Ceruleum!.Value)), range, g));
            charts.Add(Chart("Repair kit stock", rows.Where(r => r.Kits.HasValue).Select(r => (r.DateValue, (float)r.Kits!.Value)), range, g));
            charts.Add(Chart("Salvage per day", rows.Select(r => (r.DateValue, (float)r.SalvageDay)), range, g));
        }
        return new(rows, rows.Count > 0 ? DateLabels.Short(rows[0].DateValue, today) : null, why, charts, pastNote);
    }

    private static HistoryChartData Chart(string title, IEnumerable<(DateOnly Date, float Value)> series, string range, Func<double, string> g)
    {
        var points = series.ToArray();
        if (points.Length < 2) return new(title, [], [], [], "");
        var values = points.Select(p => p.Value).ToArray();
        return new(title, points.Select(p => p.Date).ToArray(), values, points.Select(p => p.Date.DayNumber).ToArray(), $"{range}, {g(values.Min())} to {g(values.Max())}");
    }
}

/// <summary>Holds the current snapshot and publishes the next with one reference assignment; the version only ever goes up.</summary>
public sealed class SnapshotPublisher
{
    private readonly object gate = new();
    private readonly Func<DateTime> utcNow;
    private readonly TimeZoneInfo zone;
    private StatusSnapshot snapshot;
    private ViewSettings settings;

    public SnapshotPublisher(ViewSettings settings, Func<DateTime> utcNow, TimeZoneInfo zone)
    {
        this.settings = settings;
        this.utcNow = utcNow;
        this.zone = zone;
        snapshot = SnapshotBuilder.Build(SourceInputs.Empty, settings, 0, utcNow(), zone);
    }

    public StatusSnapshot Current => Volatile.Read(ref snapshot);

    public void SetSettings(ViewSettings s) => Volatile.Write(ref settings, s);

    /// <summary>Derives a snapshot from the held inputs (changed by <paramref name="update"/> when given) and the latest settings.</summary>
    public StatusSnapshot Publish(Func<SourceInputs, SourceInputs>? update = null)
    {
        lock (gate)
        {
            var inputs = snapshot.Inputs;
            if (update is not null) inputs = update(inputs);
            var next = SnapshotBuilder.Build(inputs, Volatile.Read(ref settings), snapshot.Version + 1, utcNow(), zone);
            Volatile.Write(ref snapshot, next);
            return next;
        }
    }
}
