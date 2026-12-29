using System.Globalization;

namespace Drydock.Core.Sources;

/// <summary>One market board purchase of repair kits, as Drydock keeps it.</summary>
/// <param name="UnixMs">When it was bought, Unix milliseconds.</param>
/// <param name="Cid">The buying character's content id, as a signed 64-bit value.</param>
/// <param name="Price">Gil per unit, before the market board's tax.</param>
/// <param name="Source"><see cref="KitPurchase.Drydock"/> or the name of the plugin it was brought in from.</param>
public sealed record KitPurchase(long UnixMs, long Cid, long Price, long Quantity, string Source)
{
    public const string Drydock = "drydock";
}

/// <param name="Price">The median price; null with fewer than <see cref="KitPrices.MinSamples"/> purchases.</param>
/// <param name="Samples">Purchases in the window.</param>
public sealed record KitPriceRead(long? Price, int Samples, string? Error);

/// <summary>The kit price in use and where it came from.</summary>
public sealed record KitPriceChoice(int Price, bool FromPurchases, int Samples)
{
    public string Text => FromPurchases
        ? string.Create(CultureInfo.InvariantCulture, $"using {Price:N0} from {Samples:N0} of your purchases")
        : "using the setting";

    public static KitPriceChoice Choose(KitPriceRead? read, int setting) =>
        read is { Error: null, Price: { } p } ? new((int)Math.Min(p, int.MaxValue), true, read.Samples) : new(setting, false, 0);

    /// <summary>Why the setting is used, for the line shown beside the figure: the figure is the setting's, not a measurement.</summary>
    public static string Explain(KitPriceRead? read, int setting)
    {
        var why = read is null ? "purchases not read yet"
            : read.Error is not null ? "Drydock's history could not be read"
            : read.Price is null && read.Samples == 0 ? "no repair kit purchases recorded yet"
            : read.Price is null ? string.Create(CultureInfo.InvariantCulture, $"{read.Samples} of {KitPrices.MinSamples} purchases it needs")
            : null;
        return why is null ? Choose(read, setting).Text : $"using the setting ({why})";
    }
}

/// <summary>The rule that turns recorded purchases into a kit price.</summary>
public static class KitPrices
{
    /// <summary>Magitek Repair Materials.</summary>
    public const int RepairKitItem = 10373;
    public const int WindowDays = 120;
    public const int MinSamples = 5;

    /// <summary>
    /// Unix milliseconds of <paramref name="localNow"/> minus the window, taken on the wall clock of
    /// <paramref name="zone"/> like the collector's naive local datetime.
    /// </summary>
    public static long CutoffMs(DateTime localNow, TimeZoneInfo zone)
    {
        var t = DateTime.SpecifyKind(localNow.AddDays(-WindowDays), DateTimeKind.Unspecified);
        return new DateTimeOffset(t, zone.GetUtcOffset(t)).ToUnixTimeMilliseconds();
    }

    /// <summary>The element at index n/2 of the sorted prices (the upper one for an even count); null below the sample minimum.</summary>
    public static long? Median(IEnumerable<long> prices)
    {
        var sorted = prices.Order().ToList();
        return sorted.Count < MinSamples ? null : sorted[sorted.Count / 2];
    }

    /// <summary>
    /// How long before Drydock's own record a brought-in purchase may lie for the two to be the same purchase. CashFlow stamps
    /// a purchase when the listing is clicked, before the Yes/No confirm; Drydock stamps it when the server confirms it.
    /// </summary>
    public const long DuplicateWindowMs = 60_000;

    /// <summary>
    /// The purchases that count: a brought-in one (any source but <see cref="KitPurchase.Drydock"/>) is left out when Drydock
    /// recorded one of the same character, price and quantity at the same time or up to <see cref="DuplicateWindowMs"/> after
    /// it, so a purchase both plugins saw counts once. One of Drydock's rows stands for at most one brought-in row.
    /// </summary>
    public static IEnumerable<KitPurchase> Countable(IEnumerable<KitPurchase> purchases)
    {
        var list = purchases as IReadOnlyList<KitPurchase> ?? purchases.ToList();
        var dropped = new HashSet<int>();
        var groups = Enumerable.Range(0, list.Count).GroupBy(i => (list[i].Cid, list[i].Price, list[i].Quantity));
        foreach (var g in groups)
        {
            var own = g.Where(i => list[i].Source == KitPurchase.Drydock).Select(i => list[i].UnixMs).Order().ToList();
            if (own.Count == 0) continue;
            var theirs = g.Where(i => list[i].Source != KitPurchase.Drydock).OrderBy(i => list[i].UnixMs).ToList();
            // each own row, oldest first, takes the oldest brought-in row still free in its window: the most pairs
            var next = 0;
            foreach (var ms in own)
            {
                while (next < theirs.Count && list[theirs[next]].UnixMs < ms - DuplicateWindowMs) next++;
                if (next < theirs.Count && list[theirs[next]].UnixMs <= ms) dropped.Add(theirs[next++]);
            }
        }
        return list.Where((_, i) => !dropped.Contains(i));
    }

    /// <summary>
    /// The kit price from purchases at or after the cut-off; every purchase is one sample, whatever its quantity. A
    /// brought-in row in the window can only pair with an own row at or after it, so the window is cut before the pairing.
    /// </summary>
    public static KitPriceRead FromPurchases(IEnumerable<KitPurchase> purchases, DateTime localNow, TimeZoneInfo zone)
    {
        var cut = CutoffMs(localNow, zone);
        var prices = Countable(purchases.Where(p => p.Price > 0 && p.UnixMs >= cut)).Select(p => p.Price).ToList();
        return new(Median(prices), prices.Count, null);
    }
}

/// <summary>
/// Pairs the market board's purchase request with the server's confirmation: a repair kit purchase counts only when an
/// ItemPurchased of the same item and quantity follows the request within <see cref="MatchWindowMs"/>. Not thread safe:
/// both events come on the game thread.
/// </summary>
public sealed class KitPurchaseMatcher
{
    public const long MatchWindowMs = 30_000;

    private (uint Item, uint Quantity, uint PricePerUnit, long Cid, long AtMs)? pending;

    /// <summary>The client asked to buy; anything but repair kits clears the pending request.</summary>
    public void Requested(uint catalogId, uint quantity, uint pricePerUnit, long cid, long nowMs) =>
        pending = catalogId == KitPrices.RepairKitItem && quantity > 0 && pricePerUnit > 0
            ? (catalogId, quantity, pricePerUnit, cid, nowMs)
            : null;

    /// <summary>The server confirmed a purchase; the purchase to record, or null when it does not match the pending request.</summary>
    public KitPurchase? Purchased(uint catalogId, uint quantity, long nowMs)
    {
        if (pending is not { } p) return null;
        pending = null;
        if (p.Item != catalogId || p.Quantity != quantity) return null;
        if (nowMs < p.AtMs || nowMs - p.AtMs > MatchWindowMs) return null;
        return new KitPurchase(nowMs, p.Cid, p.PricePerUnit, p.Quantity, KitPurchase.Drydock);
    }
}

/// <summary>
/// Purchases seen on the game thread, waiting for the refresh worker to write them. Only the worker drains it, and only
/// after that refresh's import step, so nothing Drydock records lands before what an import brings in.
/// </summary>
public sealed class KitPurchaseQueue
{
    private readonly object gate = new();
    private readonly List<KitPurchase> items = [];

    public int Count
    {
        get { lock (gate) return items.Count; }
    }

    public void Enqueue(KitPurchase purchase)
    {
        lock (gate) items.Add(purchase);
    }

    /// <summary>Writes what is queued; on failure the purchases stay queued for the next refresh. Null on success.</summary>
    /// <param name="busyTimeoutSeconds">How long the write waits for a writer holding the file; null for SQLite's default.</param>
    public string? DrainTo(HistoryStore store, int? busyTimeoutSeconds = null)
    {
        List<KitPurchase> batch;
        lock (gate)
        {
            if (items.Count == 0) return null;
            batch = [.. items];
        }
        var error = store.AddKitPurchases(batch, busyTimeoutSeconds);
        if (error is null)
        {
            lock (gate) items.RemoveRange(0, batch.Count);
        }
        return error;
    }
}
