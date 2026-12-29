using Microsoft.Data.Sqlite;

namespace Drydock.Core.Sources;

/// <summary>
/// Reads CashFlow's database for the one-time import: its repair kit purchases (all time) and its gil records as one fleet
/// total per local date. Opens the file read-only and never writes to it; failures come back as Error, never thrown.
/// </summary>
public static class CashFlowImport
{
    // CashFlow writes milliseconds; anything before 2017 is a value in seconds or a broken row, and would stretch the
    // carried-forward range over decades
    private const long EarliestMs = 1_483_228_800_000;

    // a row stamped later than this past now is a broken clock or a broken row: a year-9999 value would throw on the date,
    // and any future one would carry the gil forward over days that have not happened
    private const long LatestAheadMs = 86_400_000;

    /// <param name="nowUtcSeconds">Now, Unix seconds: rows stamped more than a day after it are left out.</param>
    public static ImportData Read(string dbPath, TimeZoneInfo zone, long nowUtcSeconds)
    {
        bool exists;
        try { exists = File.Exists(dbPath); }
        catch (Exception) { exists = false; }
        var latestMs = nowUtcSeconds * 1000 + LatestAheadMs;
        return exists ? SourceFailure.WithRetry(() => ReadOnce(dbPath, zone, latestMs)) : ImportData.NotFound;
    }

    /// <summary>
    /// The data source to open the file read-only with. SQLite opening a WAL-mode database read-only with no -wal file beside
    /// it creates the -wal and -shm and leaves them; with no -wal everything is in the main file, so it is opened immutable
    /// instead, which writes nothing. A WAL file with a -wal but no -shm (a crash that left only the -wal) is opened by path,
    /// so the -wal's rows are read, and SQLite creates the -shm beside it and leaves it.
    /// </summary>
    public static string DataSourceFor(string dbPath)
    {
        bool walMissing;
        try { walMissing = !File.Exists(dbPath + "-wal"); }
        catch (Exception) { walMissing = false; }
        // not immutable when the -wal is there, even without its -shm: that would skip the -wal's rows. That rare case (a crash
        // that left only the -wal) creates the -shm, and it stays
        return walMissing && IsWal(dbPath) ? ImmutableUri(dbPath) : dbPath;
    }

    // bytes 18 and 19 of the header are the write and read versions: 2 is WAL
    private static bool IsWal(string dbPath)
    {
        try
        {
            using var f = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[20];
            var read = 0;
            while (read < header.Length && f.Read(header, read, header.Length - read) is var n and > 0) read += n;
            return read == header.Length && header[18] == 2 && header[19] == 2;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // file:///C:/a/b or file:///home/a/b, every byte outside the plain path characters %-escaped so ?, # and % stay part of it
    private static string ImmutableUri(string dbPath)
    {
        var path = Path.GetFullPath(dbPath).Replace('\\', '/');
        var escaped = new System.Text.StringBuilder();
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(path))
        {
            var c = (char)b;
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.' or '_' or '~' or '/' or ':')
                escaped.Append(c);
            else
                escaped.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        var prefix = path.StartsWith('/') ? "file://" : "file:///";
        return prefix + escaped + "?mode=ro&immutable=1";
    }

    private static (ImportData Value, Exception? Error) ReadOnce(string dbPath, TimeZoneInfo zone, long latestMs)
    {
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = DataSourceFor(dbPath),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = SourceFailure.BusyTimeoutSeconds,
            }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();
            return (ReadFrom(conn, zone, latestMs), null);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == ReadOnlyCode && HasJournal(dbPath))
        {
            // a hot rollback journal (CashFlow stopped mid-write): a read-only open cannot roll it back
            return ReadRolledBackCopy(dbPath, zone, latestMs);
        }
        catch (Exception ex)
        {
            return (ImportData.Failed(SourceFailure.Describe(ex), SourceFailure.IsHeld(ex)), ex);
        }
    }

    // SQLITE_READONLY; a hot journal on a read-only open is its extended code SQLITE_READONLY_ROLLBACK (776)
    private const int ReadOnlyCode = 8;

    private static bool HasJournal(string dbPath)
    {
        try { return File.Exists(dbPath + "-journal"); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// The file and its -journal copied into a folder of Drydock's own, the copy opened read-write so SQLite rolls it back,
    /// and read from there; CashFlow's own files are only read. The folder is deleted after. A copy that fails is Held.
    /// </summary>
    private static (ImportData Value, Exception? Error) ReadRolledBackCopy(string dbPath, TimeZoneInfo zone, long latestMs)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Drydock-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var copy = System.IO.Path.Combine(dir, System.IO.Path.GetFileName(dbPath));
            try
            {
                File.Copy(dbPath, copy);
                File.Copy(dbPath + "-journal", copy + "-journal");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (ImportData.Failed(SourceFailure.Describe(ex), held: true), ex);
            }
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = copy,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = SourceFailure.BusyTimeoutSeconds,
            }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();
            return (ReadFrom(conn, zone, latestMs), null);
        }
        catch (Exception ex)
        {
            return (ImportData.Failed(SourceFailure.Describe(ex), SourceFailure.IsHeld(ex)), ex);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception) { /* a leftover temp folder is not worth failing the import over */ }
        }
    }

    // each half on its own: a missing or changed table empties only its half, named in Problem; both failing is the error
    private static ImportData ReadFrom(SqliteConnection conn, TimeZoneInfo zone, long latestMs)
    {
        var (purchases, shopError) = Half(() => Missing(conn, "ShopPurchases", "Cid", "Item", "Price", "Quantity", "UnixTime"), () => Purchases(conn, latestMs));
        var (gilDays, gilError) = Half(() => Missing(conn, "GilRecords", "Cid", "GilPlayer", "GilRetainer", "UnixTime"), () => GilDays(conn, zone, latestMs));
        if (shopError is not null && gilError is not null) return ImportData.Failed(shopError + "; " + gilError);
        return new(true, purchases, gilDays, null) { Problem = shopError ?? gilError };
    }

    // a busy, locked or I/O failure is the whole file's, not the table's: it goes up and fails the read as before
    private static (List<T> Rows, string? Error) Half<T>(Func<string?> missing, Func<List<T>> read)
    {
        try
        {
            return missing() is { } error ? ([], error) : (read(), null);
        }
        catch (Exception ex) when (!SourceFailure.IsHeld(ex) && !(ex is SqliteException { SqliteErrorCode: 11 or 26 or ReadOnlyCode }))
        {
            return ([], SourceFailure.Describe(ex));
        }
    }

    private static string? Missing(SqliteConnection conn, string table, params string[] needed)
    {
        using var probe = conn.CreateCommand();
        probe.CommandText = "select name from pragma_table_info($t)";
        probe.Parameters.AddWithValue("$t", table);
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var r = probe.ExecuteReader())
        {
            while (r.Read()) columns.Add(r.GetString(0));
        }
        if (columns.Count == 0) return $"the database has no {table} table (a CashFlow version Drydock does not read)";
        var missing = needed.Where(c => !columns.Contains(c)).ToList();
        return missing.Count > 0 ? $"{table} lacks {string.Join(", ", missing)} (a CashFlow version Drydock does not read)" : null;
    }

    // Price is the listing's price per unit before the market board's 5% tax, Quantity the stack bought: CashFlow's own
    // export shows the paid total as Price * Quantity * 1.05
    private static List<KitPurchase> Purchases(SqliteConnection conn, long latestMs)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select distinct Cid, UnixTime, Price, Quantity from ShopPurchases
            where Item = $item and Price > 0 and Cid is not null and UnixTime is not null and Quantity is not null
              and UnixTime <= $latest
            order by UnixTime
            """;
        cmd.Parameters.AddWithValue("$item", KitPrices.RepairKitItem);
        cmd.Parameters.AddWithValue("$latest", latestMs);
        var list = new List<KitPurchase>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new(r.GetInt64(1), r.GetInt64(0), r.GetInt64(2), r.GetInt64(3), DroppedPlugins.CashFlow.Key));
        return list;
    }

    /// <summary>
    /// For each local date from the first record's to the last's, the sum over every character of its latest
    /// GilPlayer + GilRetainer at or before the end of that date, carried forward over the days it has no record.
    /// </summary>
    private static List<GilDay> GilDays(SqliteConnection conn, TimeZoneInfo zone, long latestMs)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select Cid, GilPlayer, GilRetainer, UnixTime from GilRecords
            where Cid is not null and UnixTime is not null and UnixTime >= $earliest and UnixTime <= $latest
            order by UnixTime, rowid
            """;
        cmd.Parameters.AddWithValue("$earliest", EarliestMs);
        cmd.Parameters.AddWithValue("$latest", latestMs);
        var records = new List<(long Cid, long Gil, DateOnly Date)>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var gil = (r.IsDBNull(1) ? 0 : r.GetInt64(1)) + (r.IsDBNull(2) ? 0 : r.GetInt64(2));
                var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)), zone);
                records.Add((r.GetInt64(0), gil, DateOnly.FromDateTime(local.DateTime)));
            }
        }
        return CarryForward(records);
    }

    /// <summary>The per-date fleet totals from records sorted by time.</summary>
    public static List<GilDay> CarryForward(IReadOnlyList<(long Cid, long Gil, DateOnly Date)> sortedRecords)
    {
        var days = new List<GilDay>();
        if (sortedRecords.Count == 0) return days;
        var latest = new Dictionary<long, long>();
        var i = 0;
        for (var day = sortedRecords[0].Date; day <= sortedRecords[^1].Date; day = day.AddDays(1))
        {
            for (; i < sortedRecords.Count && sortedRecords[i].Date <= day; i++)
                latest[sortedRecords[i].Cid] = sortedRecords[i].Gil;
            days.Add(new(day, latest.Values.Sum()));
        }
        return days;
    }
}
