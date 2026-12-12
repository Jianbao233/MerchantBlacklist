using Godot;
using HarmonyLib;
using System;
using System.Reflection;
using System.Linq;
using MerchantBlacklist.Core;
using MerchantBlacklist.UI;

namespace MerchantBlacklist;

public static class MerchantBlacklistMod
{
    public const string ModId = "MerchantBlacklist";
    private const string HarmonyId = "com.jianbao233.merchantblacklist";

    private static bool _initialized;
    private static bool _patched;
    private static BlacklistInputNode _input;

    // Invoked by the version loader. The initialization patch keeps settings/UI
    // setup deferred until ModManager has finished loading optional integrations.
    public static void Initialize() => ApplyHarmonyPatches();

    internal static void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            BlacklistStore.LoadFromDisk();
            MerchantBlacklistLog.Info($"Loaded. Banned relics={BlacklistStore.RelicCount}, potions={BlacklistStore.PotionCount}.");
            EnsureInputNode();
            HotkeyService.Initialize();
            SelfTest.Schedule();          // 仅当 MERCHANTBLACKLIST_SELFTEST=1 时才真的做事
        }
        catch (Exception ex)
        {
            MerchantBlacklistLog.Error($"Init failed: {ex}");
        }
    }

    private static void EnsureInputNode()
    {
        if (GodotObject.IsInstanceValid(_input)) return;
        _input = new BlacklistInputNode();
        var tree = Engine.GetMainLoop() as SceneTree;
        tree?.Root?.CallDeferred(Node.MethodName.AddChild, _input);
    }

    internal static void ApplyHarmonyPatches()
    {
        if (_patched) return;

        try
        {
            // DLL-only mods are already patched by the game's fallback loader.
            // The delayed initialization path must not install a second copy.
            var target = AccessTools.TypeByName("MegaCrit.Sts2.Core.Entities.Merchant.MerchantInventory")
                ?.GetMethod("CreateForNormalMerchant", BindingFlags.Public | BindingFlags.Static);
            if (target != null && Harmony.GetPatchInfo(target)?.Postfixes.Any(p =>
                p.PatchMethod.DeclaringType?.Assembly == Assembly.GetExecutingAssembly()) == true)
            {
                _patched = true;
                return;
            }
            var harmony = new Harmony(HarmonyId);
            harmony.PatchAll(Assembly.GetExecutingAssembly());
            _patched = true;
            MerchantBlacklistLog.Info("Harmony patches applied.");
        }
        catch (Exception ex)
        {
            MerchantBlacklistLog.Error($"Harmony patch failed: {ex}");
        }
    }
}
