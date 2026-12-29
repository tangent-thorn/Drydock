using Dalamud.Plugin;
using FccShop = Lumina.Excel.Sheets.FccShop;
using Item = Lumina.Excel.Sheets.Item;
using SubmarineExploration = Lumina.Excel.Sheets.SubmarineExploration;
using SubmarinePart = Lumina.Excel.Sheets.SubmarinePart;
using SubmarineRank = Lumina.Excel.Sheets.SubmarineRank;
using Drydock.Core.Fleet;
using Drydock.Core.Plugins;
using Drydock.Core.Sources;

namespace Drydock;

internal sealed class DalamudPluginHost(IDalamudPluginInterface pi) : IPluginHost
{
    public InstalledPluginInfo? Find(string internalName)
    {
        foreach (var p in pi.InstalledPlugins)
        {
            if (string.Equals(p.InternalName, internalName, StringComparison.Ordinal))
                return new InstalledPluginInfo(p.InternalName, p.IsLoaded, p.Version?.ToString());
        }
        return null;
    }
}

// a sqlite file also counts its -wal, that's where the recent writes land
internal sealed class PluginConfigsProbe(string pluginConfigsDir) : IDataFileProbe
{
    public string PathFor(string relativePath) =>
        Path.Combine(pluginConfigsDir, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public DateTime? GetLastWriteUtc(string relativePath)
    {
        var path = PathFor(relativePath);
        DateTime? best = null;
        foreach (var p in new[] { path, path + "-wal" })
        {
            try
            {
                if (File.Exists(p))
                {
                    var t = File.GetLastWriteTimeUtc(p);
                    if (best is null || t > best) best = t;
                }
            }
            // the owning plugin can delete or lock it between Exists and the stat
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return best;
    }
}

// Checks run off the game thread. Windows only ever read the last result.
internal sealed class PluginStatusService : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly Configuration config;
    private readonly PluginChecker checker;
    private readonly PluginConfigsProbe probe;
    private readonly HistoryStore history;
    private readonly RefreshGate gate = new();
    private readonly ReadCache<FleetRead> fleetCache = new();
    private readonly ReadCache<AutoRetainerRead> arCache = new();
    private readonly ReadCache<LootRead> lootCache = new();
    private readonly ReadCache<InventoryRead> inventoryCache = new();
    private readonly AutoRetainerIpc arIpc;
    private (SourceKey?, SourceKey?, SourceKey?, SourceKey?, int)? historyInputs;
    private bool historyDirty = true;
    private readonly CancellationTokenSource cts = new();
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
    private Task? worker;
    // every background task still running, so Dispose waits for all of them; only touched under its own lock
    private readonly List<Task> background = [];
    // the unload write of queued purchases waits no longer than this for a writer holding history.db
    private const int DisposeBusyTimeoutSeconds = 2;

    private readonly SnapshotPublisher publisher;
    private int fullPending;
    private HistoryState historyState = new(null, null, null, null);

    private sealed record HistoryState(IReadOnlyList<HistoryRow>? Rows, string? Error, Calibration? Calibration, IReadOnlyList<GilDay>? GilPast);

    // the import step runs on the first full refresh, and again on each full refresh while any record is Failed; the queue
    // of Drydock's own purchases is not written until it is done. Set by the worker and reset by a move aside, both under
    // historyLock; the worker's early return reads it unlocked.
    private volatile bool importStepDone;
    private string? importStepError;
    private IReadOnlyList<ImportRecord> importRecords = [];

    /// <summary>Market board purchases seen on the game thread; written by the refresh worker after the import step.</summary>
    public KitPurchaseQueue KitPurchases { get; } = new();

    /// <summary>Each dropped plugin's import as it stands; empty until the first refresh's import step.</summary>
    public IReadOnlyList<ImportRecord> Imports => Volatile.Read(ref importRecords);

    /// <summary>True while the Setup window's import step waits for an answer.</summary>
    public bool ImportOffered => DroppedImports.Offered(Imports).Count > 0;

    /// <summary>One picture of everything read and derived; a window reads it once per frame and uses that local.</summary>
    public StatusSnapshot Snapshot => publisher.Current;

    public IReadOnlyList<PluginCheckResult> Results => Snapshot.Inputs.Results;
    public FleetRead? Fleet => Snapshot.Inputs.Fleet;
    public AutoRetainerRead? AutoRetainer => Snapshot.Inputs.AutoRetainer;
    public LootRead? Loot => Snapshot.Inputs.Loot;
    /// <summary>Null unless Allagan Tools is ready and its inventory file was read.</summary>
    public InventoryRead? Inventory => Snapshot.Inputs.Inventory;
    /// <summary>The kit price from the purchases in Drydock's own history; null before the first refresh.</summary>
    public KitPriceRead? KitPrice => Snapshot.Inputs.KitPrice;

    /// <summary>The repair kit price line: where the figure comes from, and why it is the setting when it is.</summary>
    public string KitPriceText => Snapshot.KitPriceText;

    /// <summary>Fires on a worker thread, not the game thread.</summary>
    public event Action? Refreshed;

    public bool RequiredReady => Results.Count > 0 && !Results.Any(r => r.BlocksStartup);

    public PluginStatusService(IDalamudPluginInterface pluginInterface, Configuration configuration)
    {
        pi = pluginInterface;
        config = configuration;
        // GetPluginConfigDirectory() is .../pluginConfigs/Drydock; the others are its siblings.
        probe = new PluginConfigsProbe(Path.GetDirectoryName(pi.GetPluginConfigDirectory().TrimEnd('/', '\\'))!);
        history = new HistoryStore(Path.Combine(pi.GetPluginConfigDirectory(), "history.db"));
        checker = new PluginChecker(new DalamudPluginHost(pi), probe, () => DateTime.UtcNow);
        arIpc = new AutoRetainerIpc(pi, Plugin.Framework);
        publisher = new SnapshotPublisher(CaptureSettings(), () => DateTime.UtcNow, TimeZoneInfo.Local);
        pi.ActivePluginsChanged += OnActivePluginsChanged;
    }

    public string PathFor(PluginRequirement r) => probe.PathFor(r.ConfigPath);

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args) => Refresh();

    public void Refresh()
    {
        Volatile.Write(ref fullPending, 1);
        Start();
    }

    /// <summary>
    /// A setting changed: rebuilds the derived figures from the reads already held and publishes a new snapshot, without
    /// touching a file. Call it on the thread that changed the setting.
    /// </summary>
    public void Recompute()
    {
        publisher.SetSettings(CaptureSettings());
        Start();
    }

    private ViewSettings CaptureSettings() => new(
        config.ExcludedCharacters.ToHashSet(StringComparer.Ordinal), config.SilentDays, config.LowCeruleum, config.LowRepairKits, config.RunwayDays,
        config.ResendCadenceHours, config.TargetRank, config.GilTarget, config.FuelPrice, config.KitPrice, config.FuelPerSector, config.KitsPerSector,
        config.UseMeasuredRates, config.MilestoneStep, config.FcPointsStaleDays, config.RestockDays, config.PrivacyMode);

    private void Start()
    {
        if (cts.IsCancellationRequested || !gate.TryStart()) return;
        var ct = cts.Token;
        worker = Task.Run(() =>
        {
            do
            {
                var full = Interlocked.Exchange(ref fullPending, 0) == 1;
                try
                {
                    if (full) RunOnce(ct);
                    else Publish(null);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    Plugin.Log.Error(ex, "Drydock status check failed");
                }
                if (ct.IsCancellationRequested) return;
                if (!full) continue;
                try { Refreshed?.Invoke(); }
                catch (Exception ex) { Plugin.Log.Error(ex, "Drydock refresh handler failed"); }
            }
            while (gate.FinishAndAskAgain());
        });
    }

    // The one place a snapshot is made: the inputs with the update applied and the history as it stands, under the settings of now.
    private void Publish(Func<SourceInputs, SourceInputs>? update)
    {
        publisher.Publish(inputs =>
        {
            if (update is not null) inputs = update(inputs);
            var h = Volatile.Read(ref historyState);
            return inputs with { HistoryRows = h.Rows, HistoryError = h.Error, Calibration = h.Calibration, GilPast = h.GilPast };
        });
    }

    // Disk work the draw thread asked for; Dispose waits for it like for the refresh.
    private Task<T> Background<T>(Func<T> work)
    {
        var task = Task.Run(work);
        lock (background)
        {
            background.RemoveAll(t => t.IsCompleted);
            background.Add(task);
        }
        return task;
    }

    private static SourceKey KeyOf(PluginCheckResult r, long setting) => new(r.DataLastWriteUtc, r.Status, setting);

    // A source is read again only when its file's time, its status or the setting behind it moved.
    private static T? Cached<T>(ReadCache<T> cache, PluginCheckResult r, long setting, Func<T> read) where T : class
    {
        if (!TabGates.Usable(r))
        {
            cache.Clear();
            return null;
        }
        return cache.Get(KeyOf(r, setting), read);
    }

    private void RunOnce(CancellationToken ct)
    {
        var staleDays = Math.Clamp(config.StaleDays, 1, 365);
        var results = checker.CheckAll(TimeSpan.FromDays(staleDays));
        ct.ThrowIfCancellationRequested();
        var st = results.First(r => r.Requirement == PluginRequirements.SubmarineTracker);
        var ar = results.First(r => r.Requirement == PluginRequirements.AutoRetainer);
        var ag = results.First(r => r.Requirement == PluginRequirements.AllaganTools);
        var today = DateOnly.FromDateTime(DateTime.Now);
        // each reader fails on its own: one that throws takes down its own figures and nothing else
        var fleet = Cached(fleetCache, st, staleDays,
            () => Guard(() => SubmarineTrackerDb.Read(PathFor(st.Requirement)), e => new FleetRead(null, e)));
        var arFile = Cached(arCache, ar, staleDays,
            () => Guard(() => AutoRetainerConfig.Read(PathFor(ar.Requirement)), e => new AutoRetainerRead(null, e)));
        ct.ThrowIfCancellationRequested();
        // asked on every refresh, cached file or not: the flag AutoRetainer holds now wins over the one it last wrote
        var arRead = arFile?.Characters is null ? arFile : AutoRetainerConfig.WithLiveExclusions(arFile, arIpc.ReadExclusions(ct));
        ct.ThrowIfCancellationRequested();
        var loot = Cached(lootCache, st, staleDays,
            () => Guard(() => SubmarineTrackerDb.ReadLoot(PathFor(st.Requirement), DateTime.UtcNow), e => new LootRead(null, e)));
        var inventory = Cached(inventoryCache, ag, staleDays,
            () => Guard(() => InventoryToolsCsv.Read(PathFor(ag.Requirement)), e => new InventoryRead(null, e)));
        ct.ThrowIfCancellationRequested();
        var held = Snapshot.Inputs;
        var salvageNames = held.SalvageNames ?? LoadSalvageNames();
        var (gameData, gameDataError, sectors) = (held.GameData, held.GameDataError, held.Sectors);
        if (gameData is null)
        {
            (gameData, gameDataError) = LoadGameData();
            if (gameData is not null) sectors = gameData.SectorLabels();
        }
        var (tankPrice, tankRank) = held.TankCreditPriceFromGame is { } heldPrice ? (heldPrice, held.TankRankFromGame) : LoadTankPrice();
        var joined = SnapshotBuilder.Join(fleet, arRead, today, TimeZoneInfo.Local);
        ct.ThrowIfCancellationRequested();
        // before anything this refresh writes: what a dropped plugin held lands first
        RunImportStep(ct);
        RecordHistory(results, fleet, loot, arRead, joined, inventory, salvageNames, (fleetCache.Key, lootCache.Key, arCache.Key, inventoryCache.Key, today.DayNumber), ct);
        lock (historyLock)
        {
            // while a dropped plugin's import is Failed its purchases are not in yet: Drydock's own wait for it
            if (importStepDone) DrainKitPurchases();
            var kitPrice = ReadKitPrice();
            // published under the lock it was read under, so an import's newer price (AfterImport) is never overwritten by this one
            Publish(i => i with
            {
                Results = results,
                Fleet = fleet,
                AutoRetainer = arRead,
                Loot = loot,
                Inventory = inventory,
                KitPrice = kitPrice,
                LastRefreshLocal = DateTime.Now,
                SalvageNames = salvageNames,
                Sectors = sectors,
                GameData = gameData,
                GameDataError = gameDataError,
                TankCreditPriceFromGame = tankPrice,
                TankRankFromGame = tankRank,
            });
        }
    }

    // under historyLock
    private KitPriceRead ReadKitPrice() => Guard(() => history.ReadKitPrice(DateTime.Now, TimeZoneInfo.Local), e => new KitPriceRead(null, 0, e));

    private void RunImportStep(CancellationToken ct)
    {
        if (importStepDone) return;
        IReadOnlyList<ImportRecord> records;
        var offerPending = config.ImportOfferPending;
        var stepStart = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (historyLock)
        {
            records = Guard(
                () => DroppedImports.OnFirstRefresh(history, offerPending, p => probe.PathFor(p.ConfigPath), TimeZoneInfo.Local, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                e => DroppedPlugins.All.Select(p => new ImportRecord(p.Key, ImportState.Failed, 0, 0, null, null, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), e)).ToList());
            if (records.Any(r => r.State == ImportState.Imported))
            {
                // the history read and its inputs: without this a retry that succeeds later would wait for a moved input
                historyInputs = null;
                historyDirty = true;
            }
            // swapped under the lock, like SetImport, so a background answer never reads half a step
            Volatile.Write(ref importRecords, records);
            // set under the lock too, so a move aside in between cannot mark the new file's step done
            if (DroppedImports.StepDone(records)) importStepDone = true;
        }
        // retried on every full refresh while it fails: logged when the error changes, not each time
        var failed = string.Join("; ", records.Where(r => r.State == ImportState.Failed).Select(r => r.Name + ": " + r.Error));
        if (failed.Length > 0 && failed != importStepError)
        {
            foreach (var r in records.Where(r => r.State == ImportState.Failed))
                Plugin.Log.Warning("Drydock could not bring in {0}'s data: {1}", r.Name, r.Error ?? "");
        }
        importStepError = failed.Length > 0 ? failed : null;
        // only what this step brought in or failed to read; a marker from an earlier load is not news
        foreach (var r in records.Where(r => r.State == ImportState.Imported && r.DoneUtc >= stepStart))
            Plugin.Log.Information("Drydock: " + r.Text);
        foreach (var r in records.Where(r => r.State == ImportState.Unreadable && r.DoneUtc >= stepStart))
            Plugin.Log.Warning("Drydock: " + r.Text);
        if (!DroppedImports.StepDone(records)) return;
        // every dropped plugin has its marker now; config saves belong to the framework thread like the windows' own
        // an unload that gave up waiting for this worker must not have an old configuration saved over the next one
        if (offerPending && !ct.IsCancellationRequested)
            Plugin.Framework.RunOnFrameworkThread(() =>
            {
                if (ct.IsCancellationRequested) return;
                config.ImportOfferPending = false;
                try { config.Save(); }
                catch (Exception ex) { Plugin.Log.Warning(ex, "Drydock could not save its configuration"); }
            });
    }

    // under historyLock
    private void DrainKitPurchases()
    {
        if (Guard(() => KitPurchases.DrainTo(history), e => e) is { } drainError && readerErrors.First("kit purchases " + drainError))
            Plugin.Log.Warning("Drydock could not record a repair kit purchase: " + drainError);
    }

    /// <summary>
    /// The Setup window's answer, off the calling thread: imports each offered plugin whose key is in
    /// <paramref name="import"/> and skips the others. Skip is an empty set.
    /// </summary>
    public Task<IReadOnlyList<ImportRecord>> AnswerImportOfferAsync(IReadOnlySet<string> import) => Background<IReadOnlyList<ImportRecord>>(() =>
    {
        var done = new List<ImportRecord>();
        foreach (var offered in DroppedImports.Offered(Imports))
        {
            var plugin = DroppedPlugins.All.FirstOrDefault(p => p.Key == offered.Source);
            if (plugin is null) continue;
            // a failed answer leaves the offer standing, so Import and Skip stay; the window shows the error under them
            done.Add(import.Contains(plugin.Key) ? ImportNow(plugin) : SkipNow(plugin));
        }
        AfterImport();
        return done;
    });

    /// <summary>The Settings button: brings the plugin's data in again, off the calling thread; the task's result is the report.</summary>
    public Task<ImportRecord> ImportAgainAsync(DroppedPlugin plugin) => Background(() =>
    {
        var record = ImportNow(plugin);
        AfterImport();
        return record;
    });

    // a Failed result goes to the caller only (the window shows it by its button); the record shown stays the stored one
    private ImportRecord ImportNow(DroppedPlugin plugin)
    {
        ImportRecord record;
        lock (historyLock)
            record = Guard(() => DroppedImports.Import(history, plugin, probe.PathFor(plugin.ConfigPath), TimeZoneInfo.Local, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                e => new ImportRecord(plugin.Key, ImportState.Failed, 0, 0, null, null, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), e));
        if (record.State == ImportState.Failed) Plugin.Log.Warning("Drydock could not bring in {0}'s data: {1}", record.Name, record.Error ?? "");
        // a run that found nothing after an earlier import left that marker, and the windows keep showing it
        var kept = record.State == ImportState.Failed
            || (record.State is ImportState.Nothing or ImportState.Unreadable) && Imports.Any(r => r.Source == plugin.Key && r.State == ImportState.Imported);
        if (!kept) SetImport(record);
        return record;
    }

    private ImportRecord SkipNow(DroppedPlugin plugin)
    {
        ImportRecord record;
        lock (historyLock)
            record = Guard(() => DroppedImports.Skip(history, plugin, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                e => new ImportRecord(plugin.Key, ImportState.Failed, 0, 0, null, null, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), e));
        if (record.State != ImportState.Failed) SetImport(record);
        return record;
    }

    // only the background task and the first refresh write the list; each swaps in a new one
    private void SetImport(ImportRecord record)
    {
        lock (historyLock)
        {
            var list = Imports.Where(r => r.Source != record.Source).Append(record).ToList();
            Volatile.Write(ref importRecords, list);
        }
    }

    // the history page and the kit price show what was brought in without waiting for the next refresh
    private void AfterImport()
    {
        lock (historyLock)
        {
            historyInputs = null;
            historyDirty = true;
            ReadHistory();
            var kitPrice = ReadKitPrice();
            Publish(i => i with { KitPrice = kitPrice });
        }
    }

    /// <summary>Removes every stored day and reads the file again, off the calling thread; the task's result is the error, or null.</summary>
    public Task<string?> DeleteHistoryAsync() => Background<string?>(() =>
    {
        lock (historyLock)
        {
            var error = history.DeleteAll();
            historyInputs = null;
            historyDirty = true;
            ReadHistory(error);
            Publish(null);
            return error;
        }
    });

    /// <summary>For a corrupt file or one from a newer Drydock: renames it to history.db.bak and starts a new one, off the calling thread. The task's result is the error, or null.</summary>
    public Task<string?> MoveHistoryAsideAsync() => Background<string?>(() =>
    {
        lock (historyLock)
        {
            var error = history.MoveAside();
            historyInputs = null;
            historyDirty = true;
            if (error is null)
            {
                historyRows = null;
                calibration = null;
                gilPast = null;
                // the new file has no markers: its import step runs on the next full refresh, as on an update
                Volatile.Write(ref importRecords, []);
                importStepDone = false;
            }
            ReadHistory(error);
            Publish(null);
            return error;
        }
    });

    /// <summary>What kind of problem the History tab has, so it can offer to move the file aside only when that helps.</summary>
    public HistoryFailure HistoryFailure => history.LastFailure;

    // only touched under historyLock; historyState is what the snapshot reads
    private readonly object historyLock = new();
    private IReadOnlyList<HistoryRow>? historyRows;
    private string? historyError;
    private Calibration? calibration;
    private IReadOnlyList<GilDay>? gilPast;

    // Today's row after each refresh that read a fresh, non-empty fleet and loot; the last write of the day wins.
    // Failures are kept for the History tab and never reach the game.
    private void RecordHistory(IReadOnlyList<PluginCheckResult> results, FleetRead? fleet, LootRead? loot, AutoRetainerRead? arRead, TrackingRead? joined, InventoryRead? inventory,
        IReadOnlyList<SalvageItem> salvageNames, (SourceKey?, SourceKey?, SourceKey?, SourceKey?, int) inputs, CancellationToken ct)
    {
        try
        {
            lock (historyLock)
            {
                ct.ThrowIfCancellationRequested();
                string? writeError = null;
                // the row is a function of these inputs: with none moved there is nothing to build or write
                if (historyInputs == inputs && historyError is null && historyRows is not null) return;
                if (HistoryRecorder.ShouldRecord(results, fleet, loot))
                {
                    // a stale AutoRetainer or Allagan Tools file feeds nothing into today's row
                    var ar = HistoryRecorder.FreshOnly(results, PluginRequirements.AutoRetainer, arRead);
                    var inv = HistoryRecorder.FreshOnly(results, PluginRequirements.AllaganTools, inventory);
                    var tracking = ar?.Characters is null ? null : joined;
                    SalvageBacklog? backlog = null;
                    // an inventory file whose owner column no longer looks right feeds nothing into the row
                    if (inv?.Rows is { } invRows && ar?.Characters is { } chars && InventoryToolsCsv.OwnersLookRight(invRows, chars.Select(c => c.Cid)))
                        backlog = BacklogMath.Compute(invRows, salvageNames, chars, new HashSet<string>());
                    var row = HistoryRecorder.Build(
                        DateOnly.FromDateTime(DateTime.Now), DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        fleet!.Fleets!, loot!.Rows!,
                        SalvageTable.DefaultPrices, ar?.Characters, tracking, backlog, TimeZoneInfo.Local,
                        (loot.LifetimeVoyages, loot.LifetimeSectors));
                    ct.ThrowIfCancellationRequested();
                    var before = history.Writes;
                    writeError = history.UpsertIfChanged(row);
                    if (writeError is not null)
                        Plugin.Log.Warning("Drydock could not write its history: " + writeError);
                    else if (history.Writes != before) historyDirty = true;
                }
                ReadHistory(writeError);
                if (writeError is null && historyError is null) historyInputs = inputs;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (historyLock)
            {
                historyError = ex.GetType().Name + ": " + ex.Message;
                Volatile.Write(ref historyState, new(historyRows, historyError, calibration, gilPast));
            }
            Plugin.Log.Error(ex, "Drydock history failed");
        }
    }

    private void ReadHistory(string? earlierError = null)
    {
        if (!historyDirty && earlierError is null && historyError is null && historyRows is not null) return;
        var read = history.ReadAll();
        historyDirty = read.Rows is null;
        historyError = earlierError ?? read.Error;
        if (read.Rows is { } rows)
        {
            historyRows = rows;
            try { calibration = CalibrationMath.Compute(rows); }
            catch (Exception ex)
            {
                calibration = null;
                Plugin.Log.Warning(ex, "Drydock could not calibrate from its history");
            }
            // the days brought in from a dropped plugin, for the liquid gil chart; kept as they were when the read fails
            var past = history.ReadGilPast();
            if (past.Days is not null) gilPast = past.Days;
        }
        Volatile.Write(ref historyState, new(historyRows, historyError, calibration, gilPast));
    }

    private static readonly LogOnce readerErrors = new();

    // A reader that keeps throwing is logged once per distinct message, not on every refresh.
    private static T Guard<T>(Func<T> read, Func<string, T> failed)
    {
        try { return read(); }
        catch (Exception ex)
        {
            var message = ex.GetType().Name + ": " + ex.Message;
            if (readerErrors.First(message))
                Plugin.Log.Warning(ex, "Drydock reader failed");
            return failed(message);
        }
    }

    // The game's own item names, with the collector's English ones where the sheet is unavailable.
    private static IReadOnlyList<SalvageItem> LoadSalvageNames()
    {
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Item>();
            if (sheet is null) return SalvageTable.Defaults;
            return SalvageTable.Defaults
                .Select(i => sheet.TryGetRow(i.Id, out var row) && row.Name.ToString() is { Length: > 0 } n ? i with { Name = n } : i)
                .ToList();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Drydock could not read item names");
            return SalvageTable.Defaults;
        }
    }

    // The Ceruleum Tank's credit price at the Company Credit Exchange, the lowest if it is listed more than once, and the
    // FC rank that entry asks for (its FCRank row, whose row id is the rank). Nulls when it cannot be read, so Core falls
    // back to the usual price and rank; retried on the next refresh while the price is null.
    private static (int? Price, int? Rank) LoadTankPrice()
    {
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<FccShop>();
            if (sheet is null)
            {
                if (readerErrors.First("FccShop missing")) Plugin.Log.Warning("Drydock could not read the tank price: the FccShop sheet is not available");
                return (null, null);
            }
            uint? lowest = null;
            uint rank = 0;
            foreach (var shop in sheet)
            {
                foreach (var entry in shop.ItemData)
                {
                    if (entry.Item.RowId != FcPointsMath.TankItemId || entry.Cost == 0) continue;
                    if (lowest is null || entry.Cost < lowest) (lowest, rank) = (entry.Cost, entry.FCRankRequired.RowId);
                }
            }
            if (lowest is null)
            {
                if (readerErrors.First("FccShop no tank")) Plugin.Log.Warning("Drydock could not read the tank price: the FccShop sheet does not list the Ceruleum Tank");
                return (null, null);
            }
            return ((int)Math.Min(lowest.Value, int.MaxValue), rank is > 0 and <= FcPointsMath.MaxFcRank ? (int)rank : null);
        }
        catch (Exception ex)
        {
            if (readerErrors.First("FccShop " + ex.Message)) Plugin.Log.Warning(ex, "Drydock could not read the tank price");
            return (null, null);
        }
    }

    // The three submarine sheets, copied into plain records so Core never sees Lumina. Retried on the next
    // refresh while it fails; the Levelling tab shows the error meanwhile.
    private static (SubmarineGameData? Data, string? Error) LoadGameData()
    {
        try
        {
            var rankSheet = Plugin.DataManager.GetExcelSheet<SubmarineRank>();
            var sectorSheet = Plugin.DataManager.GetExcelSheet<SubmarineExploration>();
            var partSheet = Plugin.DataManager.GetExcelSheet<SubmarinePart>();
            if (rankSheet is null) return (null, "the SubmarineRank sheet is not available");
            if (sectorSheet is null) return (null, "the SubmarineExploration sheet is not available");
            if (partSheet is null) return (null, "the SubmarinePart sheet is not available");

            var ranks = rankSheet
                .Select(r => new RankInfo((int)r.RowId, r.ExpToNext, r.Capacity, r.SurveillanceBonus, r.RetrievalBonus, r.SpeedBonus, r.RangeBonus, r.FavorBonus))
                .ToList();
            var sectors = sectorSheet
                .Select(s => new SectorData(
                    s.RowId, (int)s.Map.RowId, s.Location.ToString(), s.ExpReward, s.SurveyDurationmin, s.X, s.Y, s.Z,
                    s.CeruleumTankReq, s.RankReq, s.StartingPoint))
                .ToList();
            var parts = partSheet
                .Select(p => new PartData(p.RowId, p.Class, p.Slot, p.Surveillance, p.Retrieval, p.Speed, p.Range, p.Favor, p.RepairMaterials))
                .ToList();

            var data = new SubmarineGameData(ranks, sectors, parts);
            if (data.MaxRank == 0) return (null, "the SubmarineRank sheet has no ranks");
            if (data.Sectors.Count == 0) return (null, "the SubmarineExploration sheet is empty");
            return (data, null);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Drydock could not read the submarine sheets");
            return (null, ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Stops the worker: no more refreshes, no handler call and no history write once this returns (or after the timeout).</summary>
    public void Dispose()
    {
        pi.ActivePluginsChanged -= OnActivePluginsChanged;
        Refreshed = null;
        cts.Cancel();
        Task[] running;
        lock (background) running = [worker ?? Task.CompletedTask, .. background];
        try
        {
            if (!Task.WaitAll(running, StopTimeout))
                Plugin.Log.Warning("Drydock's worker did not stop within {0} s", StopTimeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Drydock's worker ended with an error");
        }
        // Purchases still queued would be lost with the load. Only once nothing else can write: a worker still running
        // after the timeout keeps the store, and they are dropped rather than raced. Written even while an import step is
        // Failed, the one exception to waiting for it: the later import inserts or ignores its rows, and the duplicate rule
        // counts a purchase both plugins saw once, so the values stay right.
        // A short busy timeout: this runs on the game thread, and another process holding history.db must not freeze it for
        // SQLite's default 30 s; the purchases are skipped with a log line then.
        if (running.All(t => t.IsCompleted))
        {
            lock (historyLock)
            {
                var queued = KitPurchases.Count;
                if (Guard(() => KitPurchases.DrainTo(history, DisposeBusyTimeoutSeconds), e => e) is { } drainError)
                    Plugin.Log.Warning("Drydock could not record {0} repair kit purchase(s) on unload, skipped: {1}", queued, drainError);
            }
        }
        cts.Dispose();
    }
}
