using HarmonyLib;
using System.Reflection;
using MerchantBlacklist.Core;

namespace MerchantBlacklist.Patches;

/// <summary>
/// Only filter the local owner's normal inventory. On newer games, other peers
/// keep the vanilla stock; changed inventories use concrete purchase results.
/// </summary>
[HarmonyPatch]
internal static class MerchantInventoryCreatePatch
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("MegaCrit.Sts2.Core.Entities.Merchant.MerchantInventory");
        return t?.GetMethod("CreateForNormalMerchant", BindingFlags.Public | BindingFlags.Static);
    }

    static void Postfix(object __result)
    {
        if (__result == null) return;
        InventoryFilter.ApplyToCreatedInventory(__result);
    }
}
