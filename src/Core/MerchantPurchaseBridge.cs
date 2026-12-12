using System;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace MerchantBlacklist.Core;

// Retain native local purchase, hooks, inventory events and restocking. Only the
// network representation changes for a locally filtered ordinary inventory.
internal static class MerchantPurchaseBridge
{
    internal sealed class State { internal object Rng; internal bool Changed; internal bool Blocked; }
    private static readonly ConditionalWeakTable<object, State> States = new();
    internal static State For(object inventory) => States.GetOrCreateValue(inventory);
    internal static bool IsBlocked(object inventory)
    {
        if (For(inventory).Blocked) return true;
        var service = GameApi.Find("RefreshShop.ShopRefreshService");
        var available = service == null ? null : GameApi.FindMethod(service, "IsAvailable", typeof(object));
        return available != null && !(bool)available.Invoke(null, new[] { inventory });
    }
    internal static bool RefreshShopHandles(object inventory)
    {
        var service = GameApi.Find("RefreshShop.ShopRefreshService");
        var refreshed = service == null ? null : GameApi.FindMethod(service, "HasRefreshed", typeof(object));
        return refreshed != null && (bool)refreshed.Invoke(null, new[] { inventory });
    }

    private sealed class Purchase
    {
        internal object Player, Model, Sync;
        internal string Kind;
        internal int Cost;
        internal bool Sent;
    }
    private static readonly AsyncLocal<Purchase> Current = new();

    internal static bool Handles(object synchronizer, object entry, out object inventory)
    {
        inventory = null;
        var manager = GameApi.RunManager;
        if ((bool)GameApi.Get(manager, "IsSingleplayerOrFakeMultiplayer") || MerchantVoteGuard.IsLeaving(manager))
            return false;
        inventory = GameApi.Call(synchronizer, "GetInventoryFor", GameApi.Get(entry, "Player"));
        return GameApi.IsLocal(GameApi.Player(inventory)) && For(inventory).Changed
            && !RefreshShopHandles(inventory)
            && entry.GetType().Name is "MerchantCardEntry" or "MerchantRelicEntry" or "MerchantPotionEntry";
    }

    internal static async Task<bool> PurchaseAsync(object inventory, object entry)
    {
        if (IsBlocked(inventory) || !GameApi.CanUseMerchantResults) return false;
        if (!(bool)GameApi.Call(inventory, "TryBeginPurchase")) return false;
        var previous = Current.Value;
        bool started = false;
        try
        {
            var player = GameApi.Player(inventory);
            if (!GameApi.IsLocal(player)) throw new InvalidOperationException("Non-local purchase.");
            var net = GameApi.Get(GameApi.RunManager, "NetService");
            if (!(bool)GameApi.Get(net, "IsConnected")) return false;
            // Let the original method raise its normal failure events (out of stock,
            // insufficient gold or full potion slots) without sending any result.
            if (!(bool)GameApi.Get(entry, "IsStocked") || !(bool)GameApi.Get(entry, "EnoughGold"))
                return await (Task<bool>)GameApi.Call(entry, "OnTryPurchaseUnsynchronized", inventory, false);
            using var vote = await MerchantVoteGuard.AcquireAsync(net, inventory);
            if (vote == null || !GameApi.IsLocal(player)) return false;
            var kind = entry.GetType().Name.Replace("Merchant", "").Replace("Entry", "");
            var model = kind == "Card" ? GameApi.Get(GameApi.Get(entry, "CreationResult"), "Card") : GameApi.Get(entry, "Model");
            var purchase = new Purchase { Player = player, Model = model, Kind = kind,
                Cost = (int)GameApi.Get(entry, "Cost"), Sync = GameApi.Get(GameApi.RunManager, "RewardSynchronizer") };
            // Resolve all required methods before the native operation can change state.
            GameApi.Method(purchase.Sync.GetType(), "SyncLocalGoldLost", typeof(int));
            GameApi.Method(purchase.Sync.GetType(), "SyncLocalObtained" + kind, GameApi.Type("Models." + kind + "Model"));
            Current.Value = purchase;
            started = true;
            bool success = await (Task<bool>)GameApi.Call(entry, "OnTryPurchaseUnsynchronized", inventory, false);
            if (success && !purchase.Sent) Send(purchase);
            return success;
        }
        catch (Exception ex) when (!started)
        {
            MerchantBlacklistLog.Warn("Purchase cancelled before applying results. " + ex.GetBaseException().Message);
            return false;
        }
        catch (Exception ex)
        {
            // Native hooks may already have changed state, or a send may have reached peers.
            // Do not retry or claim an atomic rollback after an ambiguous purchase.
            For(inventory).Blocked = true;
            var service = GameApi.Find("RefreshShop.ShopRefreshService");
            if (service != null) GameApi.FindMethod(service, "Block", typeof(object), typeof(Exception))
                ?.Invoke(null, new object[] { inventory, ex });
            MerchantBlacklistLog.Error("Purchase interrupted; further filtered-item purchases and rerolls are blocked. " + ex.GetBaseException().Message + "\n" + ex);
            throw;
        }
        finally
        {
            Current.Value = previous;
            GameApi.Call(inventory, "EndPurchase");
        }
    }

    // A relic can ask for synchronized player choices in AfterObtained. Publish
    // its pre-obtain state before starting that operation, just as the older game did.
    internal static void BeforeRelicObtained(object relic, object player)
    {
        var purchase = Current.Value;
        if (purchase != null && purchase.Kind == "Relic" && !purchase.Sent
            && ReferenceEquals(purchase.Model, relic) && ReferenceEquals(purchase.Player, player)) Send(purchase);
    }

    private static void Send(Purchase purchase)
    {
        if (!(bool)GameApi.Get(GameApi.Get(GameApi.RunManager, "NetService"), "IsConnected"))
            throw new InvalidOperationException("Connection lost during purchase.");
        purchase.Sent = true;
        if (purchase.Cost > 0) GameApi.Call(purchase.Sync, "SyncLocalGoldLost", purchase.Cost);
        GameApi.Call(purchase.Sync, "SyncLocalObtained" + purchase.Kind, purchase.Model);
    }
}
