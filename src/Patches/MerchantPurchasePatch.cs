using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MerchantBlacklist.Core;

namespace MerchantBlacklist.Patches;

[HarmonyPatch]
internal static class MerchantPurchasePatch
{
    static bool Prepare() => GameApi.UsesMerchantPurchaseSync;
    static MethodBase TargetMethod() => GameApi.Method(GameApi.Type("Multiplayer.Game.MerchantSynchronizer"),
        "PurchaseLocalEntry", GameApi.Type("Entities.Merchant.MerchantEntry"));

    // Let RefreshShop own purchases after its refresh; before the first refresh,
    // blacklist replacements still need their own bridge. Never emit both paths.
    [HarmonyPriority(Priority.First)]
    static bool Prefix(object __instance, object __0, ref Task<bool> __result)
    {
        if (!MerchantPurchaseBridge.Handles(__instance, __0, out var inventory)) return true;
        __result = MerchantPurchaseBridge.PurchaseAsync(inventory, __0);
        return false;
    }

    static void Postfix(object __instance, object __0, ref Task<bool> __result)
    {
        // The native exit guard can reject a click after its inventory list was cleared.
        if (MerchantVoteGuard.IsLeaving(GameApi.RunManager)) return;
        var inventory = GameApi.Call(__instance, "GetInventoryFor", GameApi.Get(__0, "Player"));
        if (GameApi.IsLocal(GameApi.Player(inventory))) __result = AfterPurchase(__result, inventory);
    }
    private static async Task<bool> AfterPurchase(Task<bool> task, object inventory)
    {
        var success = await task;
        if (success) InventoryFilter.TryApply(inventory);
        return success;
    }
}

[HarmonyPatch]
internal static class MerchantRelicObtainPatch
{
    static bool Prepare() => GameApi.UsesMerchantPurchaseSync;
    static MethodBase TargetMethod() => GameApi.Method(GameApi.Type("Commands.RelicCmd"), "Obtain",
        GameApi.Type("Models.RelicModel"), GameApi.Type("Entities.Players.Player"), typeof(int));
    static void Prefix(object __0, object __1) => MerchantPurchaseBridge.BeforeRelicObtained(__0, __1);
}
