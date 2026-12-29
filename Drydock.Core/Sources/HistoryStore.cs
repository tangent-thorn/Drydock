using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Drydock.Core.Sources;

/// <summary>
/// One day of Drydock's own history. A null stock is a value whose source was missing that day
/// (no Allagan Tools, no AutoRetainer); it is never read as 0.
/// The whole history is fleet-wide: the character filter does not apply to it, so what was
/// recorded does not change when a character is ticked or unticked.
/// </summary>
/// <param name="Date">Local date, yyyy-MM-dd.</param>
/// <param name="WrittenUtc">Unix seconds of the last write of the day.</param>
/// <param name="SalvageDay">Salvage produced on that local date, at vendor price.</param>
public sealed record HistoryRow(
    string Date,
    long WrittenUtc,
    int Hulls,
    int Farming,
    long? Liquid,
    long? SalvageHeld,
    long? Position,
    long? Ceruleum,
    long? Kits,
    long LifetimeVoyages,
    long LifetimeSectors,
    long SalvageDay)
{
    // parsed once when the row is built; a date that does not parse still throws on access, as before
    private readonly DateOnly? dateValue =
        DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;

    public DateOnly DateValue => dateValue ?? DateOnly.ParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

public sealed record HistoryRead(IReadOnlyList<HistoryRow>? Rows, int SchemaVersion, string? Error);

/// <summary>
/// Drydock's own daily history in a SQLite file of its own. Opens, works and closes on every call,
/// holds only the schema flag and the last written row between calls, and returns failures as an error string instead of throwing into the game.
/// </summary>
public sealed class HistoryStore(string dbPath)
{
    public const int SchemaVersion = 1;

    private const string Columns =
        "date, written_utc, hulls, farming, liquid, salvage_held, position, ceruleum, kits, lifetime_voyages, lifetime_sectors, salvage_day";

    public string Path { get; } = dbPath;

    // the schema is created once per file; deleting or moving the file aside arms it again
    private bool schemaReady;
    private HistoryRow? lastWritten;

    /// <summary>How many rows this instance has written.</summary>
    public int Writes { get; private set; }

    /// <summary>Whether a row differs from the one last written in anything but its write time; the first row of a run always does.</summary>
    public static bool Differs(HistoryRow? last, HistoryRow row) => last is null || last with { WrittenUtc = row.WrittenUtc } != row;

    /// <summary>Writes the row unless it equals the last one written in everything but WrittenUtc; null on success or when skipped.</summary>
    public string? UpsertIfChanged(HistoryRow row)
    {
        if (!Differs(lastWritten, row) && File.Exists(Path)) return null;
        var error = Upsert(row);
        if (error is null) lastWritten = row;
        return error;
    }

    /// <summary>Writes the day's row, replacing an earlier one of the same date; null on success.</summary>
    public string? Upsert(HistoryRow row)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"insert or replace into daily ({Columns}) values ($d, $w, $h, $f, $l, $sh, $p, $c, $k, $lv, $ls, $sd)";
            cmd.Parameters.AddWithValue("$d", row.Date);
            cmd.Parameters.AddWithValue("$w", row.WrittenUtc);
            cmd.Parameters.AddWithValue("$h", row.Hulls);
            cmd.Parameters.AddWithValue("$f", row.Farming);
            cmd.Parameters.AddWithValue("$l", Db(row.Liquid));
            cmd.Parameters.AddWithValue("$sh", Db(row.SalvageHeld));
            cmd.Parameters.AddWithValue("$p", Db(row.Position));
            cmd.Parameters.AddWithValue("$c", Db(row.Ceruleum));
            cmd.Parameters.AddWithValue("$k", Db(row.Kits));
            cmd.Parameters.AddWithValue("$lv", row.LifetimeVoyages);
            cmd.Parameters.AddWithValue("$ls", row.LifetimeSectors);
            cmd.Parameters.AddWithValue("$sd", row.SalvageDay);
            cmd.ExecuteNonQuery();
            lastWritten = row;
            Writes++;
            LastFailure = HistoryFailure.None;
            return null;
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    /// <summary>Every stored day, oldest first.</summary>
    public HistoryRead ReadAll()
    {
        try
        {
            using var conn = ReadConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select {Columns} from daily order by date";
            var rows = new List<HistoryRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                // a row whose date does not parse would throw out of every chart and the calibration
                if (!DateOnly.TryParseExact(r.IsDBNull(0) ? "" : r.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
                rows.Add(new HistoryRow(
                    r.GetString(0), r.GetInt64(1), (int)r.GetInt64(2), (int)r.GetInt64(3),
                    Nullable(r, 4), Nullable(r, 5), Nullable(r, 6), Nullable(r, 7), Nullable(r, 8),
                    r.GetInt64(9), r.GetInt64(10), r.GetInt64(11)));
            }
            LastFailure = HistoryFailure.None;
            return new(rows, SchemaVersion, null);
        }
        catch (Exception ex)
        {
            return new(null, 0, Fail(ex));
        }
    }

    /// <summary>
    /// Removes every stored day, the recorded ones and those brought in from another plugin, and keeps the file, its schema,
    /// the repair kit purchases and the import markers (so a deleted import is not brought back on the next load); null on success.
    /// </summary>
    public string? DeleteAll()
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "delete from daily; delete from gil_past;";
            cmd.ExecuteNonQuery();
            lastWritten = null;
            LastFailure = HistoryFailure.None;
            return null;
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    /// <summary>Adds repair kit purchases; one already stored (same source, character, time, price and quantity) is left as it is. Null on success.</summary>
    /// <param name="busyTimeoutSeconds">How long to wait for a writer holding the file; null for the default.</param>
    public string? AddKitPurchases(IReadOnlyCollection<KitPurchase> purchases, int? busyTimeoutSeconds = null)
    {
        if (purchases.Count == 0) return null;
        try
        {
            using var conn = Open(busyTimeoutSeconds);
            using var tx = conn.BeginTransaction();
            InsertKitPurchases(conn, tx, purchases);
            tx.Commit();
            return null;
        }
        catch (Exception ex)
        {
            return Fail(ex, track: false);
        }
    }

    /// <summary>
    /// The kit price from every stored purchase, whatever its source, in the window before <paramref name="localNow"/>; a
    /// brought-in purchase Drydock also recorded counts once (<see cref="KitPrices.Countable"/>).
    /// </summary>
    public KitPriceRead ReadKitPrice(DateTime localNow, TimeZoneInfo zone)
    {
        try
        {
            using var conn = ReadConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select unix_ms, cid, price, quantity, source from kit_purchases where price > 0 and unix_ms >= $from";
            cmd.Parameters.AddWithValue("$from", KitPrices.CutoffMs(localNow, zone));
            var list = new List<KitPurchase>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4)));
            return KitPrices.FromPurchases(list, localNow, zone);
        }
        catch (Exception ex)
        {
            return new(null, 0, Fail(ex, track: false));
        }
    }

    /// <summary>Every stored repair kit purchase, oldest first.</summary>
    public (IReadOnlyList<KitPurchase>? Purchases, string? Error) ReadKitPurchases()
    {
        try
        {
            using var conn = ReadConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select unix_ms, cid, price, quantity, source from kit_purchases order by unix_ms, rowid";
            var list = new List<KitPurchase>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4)));
            return (list, null);
        }
        catch (Exception ex)
        {
            return (null, Fail(ex, track: false));
        }
    }

    /// <summary>The fleet's liquid gil per local date brought in from another plugin, oldest first.</summary>
    public (IReadOnlyList<GilDay>? Days, string? Error) ReadGilPast()
    {
        try
        {
            using var conn = ReadConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select date, liquid from gil_past order by date";
            var list = new List<GilDay>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0) || !DateOnly.TryParseExact(r.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
                list.Add(new(d, r.GetInt64(1)));
            }
            return (list, null);
        }
        catch (Exception ex)
        {
            return (null, Fail(ex, track: false));
        }
    }

    /// <summary>The import marker of a dropped plugin; null Record when there is none yet.</summary>
    public (ImportRecord? Record, string? Error) ReadImport(string source)
    {
        try
        {
            using var conn = ReadConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select state, done_utc, kit_purchases, gil_days, first_date, last_date, error, file_found from imports where source = $s";
            cmd.Parameters.AddWithValue("$s", source);
            using var r = cmd.ExecuteReader();
            ImportRecord? record = null;
            if (r.Read() && ImportRecord.ParseState(r.GetString(0)) is { } state)
            {
                record = new(source, state, (int)r.GetInt64(2), (int)r.GetInt64(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(1), r.IsDBNull(6) ? null : r.GetString(6))
                {
                    FileFound = !r.IsDBNull(7) && r.GetInt64(7) != 0,
                };
            }
            return (record, null);
        }
        catch (Exception ex)
        {
            return (null, Fail(ex, track: false));
        }
    }

    /// <summary>Writes a dropped plugin's import marker, replacing the earlier one; null on success.</summary>
    public string? WriteImport(ImportRecord record) => ApplyImport([], [], record);

    /// <summary>
    /// Brings in purchases and gil days and writes the marker, all in one transaction: a failure leaves the file as it was
    /// and no marker, so the import is tried again. Purchases already stored are ignored, gil days replace the stored ones. Null on success.
    /// </summary>
    public string? ApplyImport(IReadOnlyCollection<KitPurchase> purchases, IReadOnlyCollection<GilDay> gilDays, ImportRecord record)
    {
        if (record.State == ImportState.Failed) return "a failed import has no marker to write";
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            InsertKitPurchases(conn, tx, purchases);
            if (gilDays.Count > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "insert or replace into gil_past (date, liquid) values ($d, $l)";
                var d = cmd.Parameters.Add("$d", SqliteType.Text);
                var l = cmd.Parameters.Add("$l", SqliteType.Integer);
                foreach (var day in gilDays)
                {
                    d.Value = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    l.Value = day.Liquid;
                    cmd.ExecuteNonQuery();
                }
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    insert or replace into imports (source, state, done_utc, kit_purchases, gil_days, first_date, last_date, error, file_found)
                    values ($s, $st, $done, $k, $g, $first, $last, $error, $found)
                    """;
                cmd.Parameters.AddWithValue("$s", record.Source);
                cmd.Parameters.AddWithValue("$st", record.StateText);
                cmd.Parameters.AddWithValue("$done", record.DoneUtc);
                cmd.Parameters.AddWithValue("$k", record.KitPurchases);
                cmd.Parameters.AddWithValue("$g", record.GilDays);
                cmd.Parameters.AddWithValue("$first", (object?)record.FirstDate ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$last", (object?)record.LastDate ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$error", (object?)record.Error ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$found", record.FileFound ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return null;
        }
        catch (Exception ex)
        {
            return Fail(ex, track: false);
        }
    }

    private static void InsertKitPurchases(SqliteConnection conn, SqliteTransaction tx, IEnumerable<KitPurchase> purchases)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "insert or ignore into kit_purchases (unix_ms, cid, price, quantity, source) values ($t, $c, $p, $q, $s)";
        var t = cmd.Parameters.Add("$t", SqliteType.Integer);
        var c = cmd.Parameters.Add("$c", SqliteType.Integer);
        var p = cmd.Parameters.Add("$p", SqliteType.Integer);
        var q = cmd.Parameters.Add("$q", SqliteType.Integer);
        var s = cmd.Parameters.Add("$s", SqliteType.Text);
        foreach (var x in purchases)
        {
            (t.Value, c.Value, p.Value, q.Value, s.Value) = (x.UnixMs, x.Cid, x.Price, x.Quantity, x.Source);
            cmd.ExecuteNonQuery();
        }
    }

    // a read of a file whose schema this instance already made sure of opens it read-only, like ReadAll
    private SqliteConnection ReadConnection() => schemaReady && File.Exists(Path) ? OpenReadOnly() : Open();

    /// <summary>The schema_version in the file's meta table, or an error.</summary>
    public (int? Version, string? Error) ReadSchemaVersion()
    {
        try
        {
            using var conn = Open();
            LastFailure = HistoryFailure.None;
            return (StoredVersion(conn), null);
        }
        catch (Exception ex)
        {
            return (null, Fail(ex));
        }
    }

    private SqliteConnection OpenReadOnly()
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        try
        {
            conn.Open();
            var v = StoredVersion(conn);
            if (v != SchemaVersion)
                throw new HistorySchemaException(v);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    // Creates the folder, file and tables on the first call for a file, and refuses a file of a newer schema.
    private SqliteConnection Open(int? busyTimeoutSeconds = null)
    {
        if (!schemaReady || !File.Exists(Path))
        {
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            schemaReady = false;
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        if (busyTimeoutSeconds is { } timeout) builder.DefaultTimeout = timeout;
        var cs = builder.ToString();
        var conn = new SqliteConnection(cs);
        try
        {
            conn.Open();
            if (!schemaReady)
            {
                // a file of another schema is refused before anything is created or altered in it
                if (StoredVersionIfAny(conn) is { } stored && stored != SchemaVersion)
                    throw new HistorySchemaException(stored);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    create table if not exists daily (
                        date text primary key,
                        written_utc integer not null,
                        hulls integer not null,
                        farming integer not null,
                        liquid integer null,
                        salvage_held integer null,
                        position integer null,
                        ceruleum integer null,
                        kits integer null,
                        lifetime_voyages integer not null,
                        lifetime_sectors integer not null,
                        salvage_day integer not null
                    );
                    create table if not exists meta (key text primary key, value text);
                    insert or ignore into meta (key, value) values ('schema_version', '1');
                    create table if not exists kit_purchases (
                        unix_ms integer not null,
                        cid integer not null,
                        price integer not null,
                        quantity integer not null,
                        source text not null,
                        unique (source, cid, unix_ms, price, quantity)
                    );
                    create table if not exists gil_past (date text primary key, liquid integer not null);
                    create table if not exists imports (
                        source text primary key,
                        state text not null,
                        done_utc integer not null,
                        kit_purchases integer not null,
                        gil_days integer not null,
                        first_date text null,
                        last_date text null,
                        error text null,
                        file_found integer null
                    );
                    """;
                cmd.ExecuteNonQuery();
                AddMissingColumns(conn, "imports", ("error", "text null"), ("file_found", "integer null"));
            }
            var v = StoredVersion(conn);
            if (v != SchemaVersion)
                throw new HistorySchemaException(v);
            schemaReady = true;
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    // a table made by an earlier build of the same schema version gains the columns added since; additive only
    private static void AddMissingColumns(SqliteConnection conn, string table, params (string Name, string Type)[] columns)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var probe = conn.CreateCommand())
        {
            probe.CommandText = $"select name from pragma_table_info('{table}')";
            using var r = probe.ExecuteReader();
            while (r.Read()) have.Add(r.GetString(0));
        }
        foreach (var (name, type) in columns.Where(c => !have.Contains(c.Name)))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = $"alter table {table} add column {name} {type}";
            alter.ExecuteNonQuery();
        }
    }

    // the stored version, or null when the file has no meta table or no version row yet (a new file); reads only
    private static int? StoredVersionIfAny(SqliteConnection conn)
    {
        using (var probe = conn.CreateCommand())
        {
            probe.CommandText = "select count(*) from sqlite_master where type = 'table' and name = 'meta'";
            if (Convert.ToInt64(probe.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return null;
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select value from meta where key = 'schema_version'";
        var value = cmd.ExecuteScalar();
        if (value is null or DBNull) return null;
        return int.TryParse(value as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static int StoredVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select value from meta where key = 'schema_version'";
        return int.TryParse(cmd.ExecuteScalar() as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static object Db(long? v) => v.HasValue ? v.Value : DBNull.Value;

    private static long? Nullable(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    /// <summary>What kind of problem the last failed call had; None after a call that worked.</summary>
    public HistoryFailure LastFailure { get; private set; }

    // track: whether the failure is the one the History tab acts on; the kit price, import and purchase calls leave it as it is
    private string Fail(Exception ex, bool track = true)
    {
        schemaReady = false;
        if (ex is HistorySchemaException schema)
        {
            if (track) LastFailure = schema.Version > SchemaVersion ? HistoryFailure.NewerSchema : HistoryFailure.Corrupt;
            return schema.Version > SchemaVersion
                ? $"history.db was written by a newer Drydock (schema {schema.Version}, this one reads {SchemaVersion}). Update Drydock, or move the file aside to start a new history."
                : $"history.db has an unreadable schema version ({schema.Version}). Move the file aside to start a new history.";
        }
        var text = SourceFailure.Describe(ex);
        var kind = ex is SqliteException { SqliteErrorCode: 11 or 26 } ? HistoryFailure.Corrupt : HistoryFailure.Other;
        if (track) LastFailure = kind;
        return kind == HistoryFailure.Corrupt ? "history.db is not a readable database. Move the file aside to start a new history. " + text : text;
    }

    /// <summary>
    /// Renames history.db (and its -wal and -shm) to history.db.bak, replacing an earlier .bak, so the next write starts a
    /// new file; for a file that is corrupt or from a newer Drydock. Null on success.
    /// </summary>
    public string? MoveAside()
    {
        try
        {
            schemaReady = false;
            lastWritten = null;
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var from = Path + suffix;
                if (File.Exists(from)) File.Move(from, Path + ".bak" + suffix, true);
            }
            LastFailure = HistoryFailure.None;
            return null;
        }
        catch (Exception ex)
        {
            return SourceFailure.Describe(ex);
        }
    }
}

public enum HistoryFailure
{
    None,
    /// <summary>Not a database, or a schema version that makes no sense: moving the file aside is the way out.</summary>
    Corrupt,
    /// <summary>Written by a newer Drydock.</summary>
    NewerSchema,
    /// <summary>Locked, unwritable folder, full disk: nothing to do with the file's content.</summary>
    Other,
}

internal sealed class HistorySchemaException(int version) : Exception($"history.db has schema version {version}")
{
    public int Version { get; } = version;
}
