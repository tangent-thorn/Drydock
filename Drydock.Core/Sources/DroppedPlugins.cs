using System.Globalization;

namespace Drydock.Core.Sources;

/// <summary>The fleet's liquid gil at the end of one local date, as brought in from another plugin.</summary>
public sealed record GilDay(DateOnly Date, long Liquid);

/// <summary>What a dropped plugin's file holds, read and not yet written anywhere.</summary>
/// <param name="Found">False when the file is not on disk.</param>
/// <param name="Error">A schema or read problem; nothing else is set then.</param>
public sealed record ImportData(bool Found, IReadOnlyList<KitPurchase> Purchases, IReadOnlyList<GilDay> GilDays, string? Error)
{
    public static ImportData NotFound { get; } = new(false, [], [], null);

    /// <param name="held">The file was busy, locked or hit an I/O error: worth another look shortly.</param>
    public static ImportData Failed(string error, bool held = false) => new(true, [], [], error) { Held = held };

    /// <summary>The error is the file being busy, locked or an I/O error (<see cref="SourceFailure.IsHeld"/>), not the file itself.</summary>
    public bool Held { get; init; }

    /// <summary>One half could not be read (its table missing or changed): that half is empty and this says why; the other half stands.</summary>
    public string? Problem { get; init; }

    public bool HasRows => Purchases.Count > 0 || GilDays.Count > 0;
}

/// <summary>A plugin Drydock used to read and no longer does, whose data is brought over once.</summary>
/// <param name="Name">As shown to the player.</param>
/// <param name="Key">The source name in history.db's tables.</param>
/// <param name="ConfigPath">Relative to pluginConfigs, forward slashes on every OS.</param>
/// <param name="DroppedIn">The Drydock version that stopped reading it.</param>
/// <param name="Read">Reads the file at the given path, read-only, with the local zone for its dates and now in Unix seconds.</param>
public sealed record DroppedPlugin(string Name, string Key, string ConfigPath, string DroppedIn, Func<string, TimeZoneInfo, long, ImportData> Read);

public static class DroppedPlugins
{
    public static readonly DroppedPlugin CashFlow = new("CashFlow", "cashflow", "CashFlow/DefaultDbV2.sqlite", "1.6.0", CashFlowImport.Read);

    public static readonly IReadOnlyList<DroppedPlugin> All = [CashFlow];
}

public enum ImportState
{
    /// <summary>The data was brought in.</summary>
    Imported,
    /// <summary>The file is not on disk or holds no rows (<see cref="ImportRecord.FileFound"/> says which).</summary>
    Nothing,
    /// <summary>A fresh install whose player pressed Skip.</summary>
    Skipped,
    /// <summary>A fresh install whose Setup window has not been answered yet.</summary>
    Offered,
    /// <summary>The file is there but cannot be read as CashFlow's (empty, no tables, corrupt, another schema); stored with its error.</summary>
    Unreadable,
    /// <summary>
    /// The file was busy, locked or hit an I/O error, or Drydock's history could not be read or written; never stored, so the
    /// import is tried again.
    /// </summary>
    Failed,
}

/// <summary>
/// A dropped plugin's import marker, and the report the windows show. The counts are what the source held, not the
/// rows newly inserted, so a second import reports the same.
/// </summary>
/// <param name="FirstDate">The first gil day, yyyy-MM-dd; null without gil days.</param>
/// <param name="DoneUtc">Unix seconds of the import, the offer or the skip.</param>
public sealed record ImportRecord(
    string Source,
    ImportState State,
    int KitPurchases,
    int GilDays,
    string? FirstDate,
    string? LastDate,
    long DoneUtc,
    string? Error)
{
    public const int WhatsNewDays = 30;

    /// <summary>For <see cref="ImportState.Nothing"/>: the file was on disk but held no rows, as against not there at all.</summary>
    public bool FileFound { get; init; }

    /// <summary>The plugin's own name for the windows; the source key when it is not on the dropped list.</summary>
    public string Name => DroppedPlugins.All.FirstOrDefault(p => p.Key == Source)?.Name ?? Source;

    public string StateText => State.ToString().ToLowerInvariant();

    public static ImportState? ParseState(string text) => text switch
    {
        "imported" => ImportState.Imported,
        "nothing" => ImportState.Nothing,
        "skipped" => ImportState.Skipped,
        "offered" => ImportState.Offered,
        "unreadable" => ImportState.Unreadable,
        _ => null,
    };

    /// <summary>"272 repair kit purchases and gil for 258 days, 2026-02-17 to 2026-11-01".</summary>
    public string Contents
    {
        get
        {
            var parts = new List<string>();
            if (KitPurchases > 0) parts.Add(Kits);
            if (GilDays > 0)
            {
                var range = FirstDate == LastDate ? FirstDate : $"{FirstDate} to {LastDate}";
                parts.Add(range is null ? Gil : $"{Gil}, {range}");
            }
            return string.Join(" and ", parts);
        }
    }

    private string Kits => string.Create(CultureInfo.InvariantCulture, $"{KitPurchases:N0} repair kit purchase{(KitPurchases == 1 ? "" : "s")}");

    private string Gil => string.Create(CultureInfo.InvariantCulture, $"gil for {GilDays:N0} day{(GilDays == 1 ? "" : "s")}");

    public string NotFoundText => $"{Name}'s data was not found, nothing brought in.";

    public string EmptyText => $"{Name}'s file held nothing to bring in.";

    public string UnreadableText => $"{Name}'s data could not be read, nothing brought in: {Error?.TrimEnd('.')}.";

    // an Imported or Nothing record with an error: one half of the file could not be read
    private string PartNote => Error is null ? "" : $" Not brought in: {Error.TrimEnd('.')}.";

    /// <summary>The report right after an import: "From CashFlow: 272 repair kit purchases and gil for 258 days, 2026-02-17 to 2026-11-01."</summary>
    public string Text => State switch
    {
        ImportState.Imported => $"From {Name}: {Contents}.{PartNote}",
        ImportState.Nothing => FileFound ? EmptyText + PartNote : NotFoundText,
        ImportState.Unreadable => UnreadableText,
        ImportState.Skipped => $"{Name}'s data was not brought in.",
        ImportState.Offered => $"{Name}'s data has not been brought in yet.",
        _ => $"{Name}'s data could not be brought in: {Error}",
    };

    /// <summary>The checkbox of the Setup window's import step: "CashFlow: 272 repair kit purchases, gil for 258 days".</summary>
    public string OfferText
    {
        get
        {
            var parts = new List<string>();
            if (KitPurchases > 0) parts.Add(Kits);
            if (GilDays > 0) parts.Add(Gil);
            return parts.Count == 0 ? $"{Name}: nothing to bring in" : $"{Name}: {string.Join(", ", parts)}";
        }
    }

    /// <summary>
    /// The line under the Setup window's plugin table; null while the import is offered, after a skip, and when the file was
    /// never on disk (a player who never had the plugin).
    /// </summary>
    public string? SetupLine(TimeZoneInfo zone) => State switch
    {
        ImportState.Imported => $"Brought in from {Name} on {LocalDate(zone)}: {Contents}.{PartNote}",
        ImportState.Nothing => FileFound ? EmptyText + PartNote : null,
        ImportState.Unreadable => UnreadableText,
        ImportState.Failed => $"Could not bring in {Name}'s data: {Error?.TrimEnd('.')}. Drydock tries again shortly.",
        _ => null,
    };

    /// <summary>Whether the What's new page shows <see cref="SetupLine"/> on top: an import less than 30 days old.</summary>
    public bool ShowsOnWhatsNew(long nowUtcSeconds) =>
        State == ImportState.Imported && nowUtcSeconds >= DoneUtc && nowUtcSeconds - DoneUtc < WhatsNewDays * 86_400L;

    private string LocalDate(TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(DoneUtc), zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>What a load does about one dropped plugin before anything else writes to the history.</summary>
public enum ImportAction
{
    /// <summary>A marker is there: imported, nothing, skipped, or offered and waiting for the Setup window.</summary>
    None,
    /// <summary>An update with no marker: the automatic copy.</summary>
    Import,
    /// <summary>A fresh install with the file on disk: the Setup window asks.</summary>
    Offer,
    /// <summary>A fresh install without the file.</summary>
    MarkNothing,
}

/// <summary>
/// Brings a dropped plugin's data into history.db once. The plugin passes the facts in (whether this load is a fresh install,
/// where the files are, the zone, the time); every failure comes back as a <see cref="ImportState.Failed"/> record, never thrown.
/// </summary>
public static class DroppedImports
{
    /// <param name="freshInstall">
    /// The install started fresh (neither Drydock's history.db nor its configuration existed) and its import step has not yet
    /// stored a marker for every dropped plugin: the configuration keeps this until then, so a step that failed or never ran
    /// still offers on the next load instead of importing unasked.
    /// </param>
    public static ImportAction Decide(bool freshInstall, ImportRecord? marker, bool fileOnDisk) =>
        marker is not null ? ImportAction.None
        : !freshInstall ? ImportAction.Import
        : fileOnDisk ? ImportAction.Offer
        : ImportAction.MarkNothing;

    /// <summary>
    /// The import step of a load's first refresh, run before anything else writes to the store: for each dropped plugin, what
    /// <see cref="Decide"/> says. Returns each plugin's record as it stands after the step (a failure as a Failed record).
    /// </summary>
    public static IReadOnlyList<ImportRecord> OnFirstRefresh(HistoryStore store, bool freshInstall, Func<DroppedPlugin, string> pathFor, TimeZoneInfo zone, long nowUtcSeconds) =>
        OnFirstRefresh(store, DroppedPlugins.All, freshInstall, pathFor, zone, nowUtcSeconds);

    public static IReadOnlyList<ImportRecord> OnFirstRefresh(HistoryStore store, IEnumerable<DroppedPlugin> plugins, bool freshInstall, Func<DroppedPlugin, string> pathFor, TimeZoneInfo zone, long nowUtcSeconds)
    {
        var records = new List<ImportRecord>();
        foreach (var plugin in plugins)
        {
            var (marker, error) = store.ReadImport(plugin.Key);
            if (error is not null)
            {
                records.Add(FailedRecord(plugin, error, nowUtcSeconds));
                continue;
            }
            var path = pathFor(plugin);
            records.Add(Decide(freshInstall, marker, Exists(path)) switch
            {
                ImportAction.Import => Import(store, plugin, path, zone, nowUtcSeconds),
                ImportAction.Offer => Offer(store, plugin, path, zone, nowUtcSeconds),
                ImportAction.MarkNothing => Mark(store, plugin, new(plugin.Key, ImportState.Nothing, 0, 0, null, null, nowUtcSeconds, null)),
                _ => marker!,
            });
        }
        return records;
    }

    /// <summary>
    /// Reads the plugin's file and brings in what it holds: the automatic copy, the Setup window's Import and the Settings
    /// button alike. Idempotent: purchases already there are ignored and gil days replaced, and the report is the same.
    /// A run that finds nothing, or a file it cannot read, after an earlier import reports that and leaves the earlier marker
    /// as it is (what it brought in is still there). A file that is busy, locked or hit an I/O error is Failed and not stored;
    /// any other read error is stored as <see cref="ImportState.Unreadable"/>, which a later successful run replaces.
    /// </summary>
    public static ImportRecord Import(HistoryStore store, DroppedPlugin plugin, string path, TimeZoneInfo zone, long nowUtcSeconds)
    {
        var data = SafeRead(plugin, path, zone, nowUtcSeconds);
        if (data.Error is not null && data.Held) return FailedRecord(plugin, data.Error, nowUtcSeconds);
        var record = data.Error is not null
            ? UnreadableRecord(plugin, data.Error, nowUtcSeconds)
            : RecordOf(plugin, data, data.HasRows ? ImportState.Imported : ImportState.Nothing, nowUtcSeconds);
        if (!data.HasRows && store.ReadImport(plugin.Key) is ({ State: ImportState.Imported }, null)) return record;
        var error = store.ApplyImport(data.Purchases, data.GilDays, record);
        return error is null ? record : FailedRecord(plugin, error, nowUtcSeconds);
    }

    /// <summary>A fresh install with the file on disk: the marker says what the file holds, for the Setup window's checkbox.</summary>
    public static ImportRecord Offer(HistoryStore store, DroppedPlugin plugin, string path, TimeZoneInfo zone, long nowUtcSeconds)
    {
        var data = SafeRead(plugin, path, zone, nowUtcSeconds);
        if (data.Error is not null && data.Held) return FailedRecord(plugin, data.Error, nowUtcSeconds);
        var record = data.Error is not null
            ? UnreadableRecord(plugin, data.Error, nowUtcSeconds)
            : RecordOf(plugin, data, data.HasRows ? ImportState.Offered : ImportState.Nothing, nowUtcSeconds);
        return Mark(store, plugin, record);
    }

    /// <summary>The Setup window's Skip: the marker keeps the counts it was offered with.</summary>
    public static ImportRecord Skip(HistoryStore store, DroppedPlugin plugin, long nowUtcSeconds)
    {
        var (marker, error) = store.ReadImport(plugin.Key);
        if (error is not null) return FailedRecord(plugin, error, nowUtcSeconds);
        var record = (marker ?? new(plugin.Key, ImportState.Skipped, 0, 0, null, null, nowUtcSeconds, null)) with
        {
            State = ImportState.Skipped,
            DoneUtc = nowUtcSeconds,
        };
        return Mark(store, plugin, record);
    }

    /// <summary>Whether the import step is done: every record is a stored marker, none Failed. Until then it is run again.</summary>
    public static bool StepDone(IEnumerable<ImportRecord> records) => records.All(r => r.State != ImportState.Failed);

    /// <summary>The records the Setup window's import step lists: every dropped plugin whose marker is offered.</summary>
    public static IReadOnlyList<ImportRecord> Offered(IEnumerable<ImportRecord> records) =>
        records.Where(r => r.State == ImportState.Offered).ToList();

    private static ImportRecord Mark(HistoryStore store, DroppedPlugin plugin, ImportRecord record) =>
        store.WriteImport(record) is { } error ? FailedRecord(plugin, error, record.DoneUtc) : record;

    private static ImportRecord RecordOf(DroppedPlugin plugin, ImportData data, ImportState state, long nowUtcSeconds)
    {
        var first = data.GilDays.Count > 0 ? data.GilDays.Min(d => d.Date) : (DateOnly?)null;
        var last = data.GilDays.Count > 0 ? data.GilDays.Max(d => d.Date) : (DateOnly?)null;
        return new(plugin.Key, state, data.Purchases.Count, data.GilDays.Count, Iso(first), Iso(last), nowUtcSeconds, data.Problem) { FileFound = data.Found };
    }

    private static ImportRecord UnreadableRecord(DroppedPlugin plugin, string error, long nowUtcSeconds) =>
        new(plugin.Key, ImportState.Unreadable, 0, 0, null, null, nowUtcSeconds, error) { FileFound = true };

    private static ImportRecord FailedRecord(DroppedPlugin plugin, string error, long nowUtcSeconds) =>
        new(plugin.Key, ImportState.Failed, 0, 0, null, null, nowUtcSeconds, error);

    // a reader that throws despite its own guard still must not reach the game
    private static ImportData SafeRead(DroppedPlugin plugin, string path, TimeZoneInfo zone, long nowUtcSeconds)
    {
        try { return plugin.Read(path, zone, nowUtcSeconds); }
        catch (Exception ex) { return ImportData.Failed(SourceFailure.Describe(ex), SourceFailure.IsHeld(ex)); }
    }

    private static bool Exists(string path)
    {
        try { return File.Exists(path); }
        catch (Exception) { return false; }
    }

    private static string? Iso(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
