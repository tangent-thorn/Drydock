using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using Drydock.Core.Sources;

namespace Drydock;

// Records the player's own market board purchases of repair kits. Both events come on the game thread: a handler only
// pairs the request with the confirmation and queues the purchase; the refresh worker writes it. Nothing is thrown back
// into the game, and a failure is logged once.
internal sealed class KitPurchaseHook : IDisposable
{
    private readonly IMarketBoard marketBoard;
    private readonly IPlayerState playerState;
    private readonly KitPurchaseQueue queue;
    private readonly Action queued;
    private readonly KitPurchaseMatcher matcher = new();
    private bool failureLogged;

    /// <param name="queued">Called after a purchase is queued, on the game thread: asks for the refresh that writes it.</param>
    public KitPurchaseHook(IMarketBoard marketBoard, IPlayerState playerState, KitPurchaseQueue queue, Action queued)
    {
        this.queued = queued;
        this.marketBoard = marketBoard;
        this.playerState = playerState;
        this.queue = queue;
        marketBoard.PurchaseRequested += OnPurchaseRequested;
        marketBoard.ItemPurchased += OnItemPurchased;
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void OnPurchaseRequested(IMarketBoardPurchaseHandler request)
    {
        try
        {
            // the content id as a signed value, the way CashFlow stored it
            var cid = unchecked((long)playerState.ContentId);
            matcher.Requested(request.CatalogId, request.ItemQuantity, request.PricePerUnit, cid, NowMs());
        }
        catch (Exception ex)
        {
            Failed(ex);
        }
    }

    private void OnItemPurchased(IMarketBoardPurchase purchase)
    {
        try
        {
            if (matcher.Purchased(purchase.CatalogId, purchase.ItemQuantity, NowMs()) is { } bought)
            {
                queue.Enqueue(bought);
                queued();
            }
        }
        catch (Exception ex)
        {
            Failed(ex);
        }
    }

    private void Failed(Exception ex)
    {
        if (failureLogged) return;
        failureLogged = true;
        Plugin.Log.Warning(ex, "Drydock could not record a market board purchase");
    }

    public void Dispose()
    {
        marketBoard.PurchaseRequested -= OnPurchaseRequested;
        marketBoard.ItemPurchased -= OnItemPurchased;
    }
}
