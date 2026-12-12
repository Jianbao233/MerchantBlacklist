using System;
using System.Reflection;
using System.Threading.Tasks;

namespace MerchantBlacklist.Core;

// v0.115 starts moving before IsChangingRooms becomes true. Use the game's
// withdrawal acknowledgement and keep its hold through async reward selection.
internal static class MerchantVoteGuard
{
    private sealed class NoVoteRequired : IDisposable
    {
        public void Dispose() { }
    }

    private static readonly IDisposable NoVote = new NoVoteRequired();
    private static readonly MethodInfo Hold = GameApi.Find("MegaCrit.Sts2.Core.Multiplayer.Game.MapSelectionSynchronizer")
        ?.GetMethod("HoldLocalVote", Type.EmptyTypes);

    internal static bool IsLeaving(object manager)
    {
        if (Hold == null) return false;
        var merchant = GameApi.Get(manager, "MerchantSynchronizer");
        return merchant != null && (bool)GameApi.Read(merchant, "_isLocalPlayerLeaving");
    }

    // A null result means the party moved first. Never interpret a failed
    // withdrawal as an older game without the protocol.
    internal static async Task<IDisposable> AcquireAsync(object net, object inventory)
    {
        var manager = GameApi.RunManager;
        if (Hold == null || (bool)GameApi.Get(manager, "IsSingleplayerOrFakeMultiplayer")) return NoVote;
        var merchant = GameApi.Get(manager, "MerchantSynchronizer");
        var map = GameApi.Get(manager, "MapSelectionSynchronizer");
        if (merchant == null || map == null || IsLeaving(manager)) return null;
        var player = GameApi.Player(inventory);
        bool SameShop() =>
            ReferenceEquals(net, GameApi.Get(manager, "NetService")) && (bool)GameApi.Get(net, "IsConnected")
            && ReferenceEquals(map, GameApi.Get(manager, "MapSelectionSynchronizer"))
            && ReferenceEquals(merchant, GameApi.Get(manager, "MerchantSynchronizer"))
            && !IsLeaving(manager) && GameApi.CanUseMerchantResults && GameApi.IsLocal(player)
            && ReferenceEquals(inventory, GameApi.Call(merchant, "GetInventoryFor", player));

        var pending = (Task<IDisposable>)Hold.Invoke(map, null);
        bool claimed = false;
        try
        {
            // A lost connection can leave the native acknowledgement pending indefinitely.
            // Yield on the game context, and leave a slow but valid vote to the game.
            while (!pending.IsCompleted)
            {
                await Task.WhenAny(pending, Task.Delay(32));
                if (!pending.IsCompleted && !SameShop()) return null;
            }
            var hold = await pending;
            if (hold == null || !SameShop()) return null;
            claimed = true;
            return hold;
        }
        finally
        {
            if (!claimed) _ = ReleaseUnusedVoteAsync(pending);
        }
    }

    // A late acknowledgement belongs to the old transaction. Only release its
    // token; the game owns the vote state and the pending withdrawal itself.
    private static async Task ReleaseUnusedVoteAsync(Task<IDisposable> pending)
    {
        try { (await pending)?.Dispose(); }
        catch (Exception ex) { MerchantBlacklistLog.Warn("Unused vote hold ended: " + ex.GetBaseException().Message); }
    }
}
