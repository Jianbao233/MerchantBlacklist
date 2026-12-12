using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace MerchantBlacklist.Core;

// Prepare replacements on copies. Native factories see a private player RNG scope;
// vanilla RNGs and the relic grab bag are never used up by blacklist rerolls.
internal static class InventoryFilter
{
    private sealed record Change(object Entry, string Property, object Before, object After, int CostBefore, int CostAfter);

    public static void ApplyToInventory(object inventory) => TryApply(inventory);

    // The native factory runs while RunManager is entering the merchant room.
    // This synchronous initial filter sends nothing and precedes UI interaction.
    public static void ApplyToCreatedInventory(object inventory) => TryApplyCore(inventory, initialCreation: true);

    internal static bool TryApply(object inventory) => TryApplyCore(inventory, initialCreation: false);

    private static bool TryApplyCore(object inventory, bool initialCreation)
    {
        if (inventory == null) return false;
        bool locked = false;
        try
        {
            var player = GameApi.Player(inventory);
            if (!GameApi.IsLocal(player)) return false;
            if (GameApi.UsesMerchantPurchaseSync)
            {
                if ((bool)GameApi.Get(inventory, "IsBlitzShop") || (!initialCreation
                    && (!GameApi.CanUseMerchantResults || MerchantVoteGuard.IsLeaving(GameApi.RunManager)))
                    || MerchantPurchaseBridge.IsBlocked(inventory)) return false;
                locked = (bool)GameApi.Call(inventory, "TryBeginPurchase");
                if (!locked) return false;
            }
            return PrepareAndApply(inventory, player);
        }
        catch (Exception ex)
        {
            MerchantBlacklistLog.Error("Inventory filter cancelled: " + ex.GetBaseException().Message);
            return false;
        }
        finally { if (locked) GameApi.Call(inventory, "EndPurchase"); }
    }

    private static bool PrepareAndApply(object inventory, object player)
    {
        var originals = new[] { "RelicEntries", "PotionEntries", "CharacterCardEntries", "ColorlessCardEntries" }
            .SelectMany(name => GameApi.Items(GameApi.Get(inventory, name))).ToArray();
        if (!originals.Any(IsBannedEntry)) return false;
        var rngSet = GameApi.Get(player, "PlayerRng");
        var vanillaRng = GameApi.Call(rngSet, "ToSerializable");
        var state = MerchantPurchaseBridge.For(inventory);
        var run = GameApi.Get(player, "RunState");
        var cardsBefore = GameApi.Items(GameApi.Read(run, "_allCards")).ToHashSet();
        var changes = new List<Change>();
        bool committed = false;
        try
        {
            GameApi.Call(rngSet, "LoadFromSerializable", state.Rng ?? vanillaRng);
            var shadow = Activator.CreateInstance(inventory.GetType(), player);
            foreach (var field in new[] { "_characterCardEntries", "_colorlessCardEntries", "_relicEntries", "_potionEntries" })
            {
                var copies = (IList)GameApi.Read(shadow, field);
                foreach (var entry in GameApi.Items(GameApi.Read(inventory, field)))
                {
                    var copy = GameApi.Clone(entry);
                    if (field.Contains("Card") && !GameApi.UsesMerchantPurchaseSync)
                        GameApi.Write(copy, "_inventory", shadow);
                    copies.Add(copy);
                }
            }
            var rng = GameApi.Get(rngSet, "Shops");
            ReplaceModels(inventory, shadow, player, rng, "Relic", changes);
            ReplaceModels(inventory, shadow, player, rng, "Potion", changes);
            ReplaceCards(inventory, shadow, "CharacterCardEntries", changes);
            ReplaceCards(inventory, shadow, "ColorlessCardEntries", changes);
            var nextRng = GameApi.Call(rngSet, "ToSerializable");
            foreach (var c in changes)
            {
                GameApi.Set(c.Entry, c.Property, c.After);
                GameApi.Write(c.Entry, "_cost", c.CostAfter);
            }
            state.Rng = nextRng;
            if (changes.Count > 0) state.Changed = true;
            committed = true;
            foreach (var c in changes)
            {
                try
                {
                    if (c.Property == "Model")
                    {
                        var save = GameApi.Get(GameApi.Type("Saves.SaveManager"), "Instance");
                        GameApi.Call(save, c.Entry.GetType().Name == "MerchantRelicEntry" ? "MarkRelicAsSeen" : "MarkPotionAsSeen", c.After);
                    }
                    GameApi.Call(c.Entry, "OnMerchantInventoryUpdated");
                }
                catch (Exception ex) { MerchantBlacklistLog.Warn("Replacement display update failed: " + ex.GetBaseException().Message); }
            }
            MerchantBlacklistLog.Info($"Filtered local inventory: replacements={changes.Count}.");
            return changes.Count > 0;
        }
        catch
        {
            foreach (var c in changes)
            {
                GameApi.Set(c.Entry, c.Property, c.Before);
                GameApi.Write(c.Entry, "_cost", c.CostBefore);
            }
            throw;
        }
        finally
        {
            GameApi.Call(rngSet, "LoadFromSerializable", vanillaRng);
            var retained = committed ? changes.Where(c => c.Property == "CreationResult")
                .Select(c => GameApi.Get(c.After, "Card")).ToHashSet() : new HashSet<object>();
            foreach (var card in GameApi.Items(GameApi.Read(run, "_allCards")))
                if (!cardsBefore.Contains(card) && !retained.Contains(card)) GameApi.Call(run, "RemoveCard", card);
        }
    }

    private static bool IsBanned(string kind, object model) => model != null && (kind switch
    {
        "Relic" => BlacklistStore.IsRelicBanned(GameApi.Id(model)),
        "Potion" => BlacklistStore.IsPotionBanned(GameApi.Id(model)),
        _ => BlacklistStore.IsCardBanned(GameApi.Id(model))
    });
    private static bool IsBannedEntry(object entry)
    {
        if (!(bool)GameApi.Get(entry, "IsStocked")) return false;
        var kind = entry.GetType().Name;
        return kind == "MerchantCardEntry"
            ? IsBanned("Card", GameApi.Get(GameApi.Get(entry, "CreationResult"), "Card"))
            : IsBanned(kind == "MerchantRelicEntry" ? "Relic" : "Potion", GameApi.Get(entry, "Model"));
    }

    private static object[] RelicOptions(object player)
    {
        var db = GameApi.Type("Models.ModelDb");
        var shared = db.GetMethod("RelicPool").MakeGenericMethod(GameApi.Type("Models.RelicPools.SharedRelicPool")).Invoke(null, null);
        var charPools = GameApi.Items(GameApi.Get(db, "CharacterRelicPools")).ToHashSet();
        var pools = GameApi.Items(GameApi.Get(db, "AllRelicPools"))
            .Where(p => p.GetType().Assembly != db.Assembly && !charPools.Contains(p))
            .Concat(new[] { GameApi.Get(GameApi.Get(player, "Character"), "RelicPool"), shared });
        var owned = GameApi.Items(GameApi.Get(player, "Relics")).Select(GameApi.Id).ToHashSet();
        return pools.Distinct().SelectMany(p => GameApi.Items(GameApi.Call(p, "GetUnlockedRelics", GameApi.Get(player, "UnlockState"))))
            .Where(r => !owned.Contains(GameApi.Id(r)) && (bool)GameApi.Get(r, "IsAllowedInShops")
                && (bool)GameApi.Call(r, "IsAllowed", GameApi.Get(player, "RunState")))
            .DistinctBy(GameApi.Id).ToArray();
    }

    private static void ReplaceModels(object inventory, object shadow, object player, object rng, string kind, List<Change> changes)
    {
        var original = GameApi.Items(GameApi.Get(inventory, kind + "Entries"));
        var copies = GameApi.Items(GameApi.Get(shadow, kind + "Entries"));
        if (!copies.Any(IsBannedEntry)) return;
        var options = (kind == "Relic" ? RelicOptions(player) : GameApi.Items(GameApi.PotionOptions(player)))
            .Where(m => !IsBanned(kind, m)).ToArray();
        for (int i = 0; i < copies.Length; i++)
        {
            var entry = copies[i];
            if (!IsBannedEntry(entry)) continue;
            var before = GameApi.Get(entry, "Model");
            var used = copies.Where((_, index) => index != i).Select(e => GameApi.Get(e, "Model"))
                .Where(m => m != null).Select(GameApi.Id).ToHashSet();
            var candidates = options.Where(m => !used.Contains(GameApi.Id(m))
                && GameApi.Get(m, "Rarity").Equals(GameApi.Get(before, "Rarity"))).ToArray();
            if (candidates.Length == 0) continue;
            var model = candidates[(int)GameApi.Call(rng, "NextInt", candidates.Length)];
            GameApi.Set(entry, "Model", GameApi.Call(model, "ToMutable"));
            GameApi.Call(entry, "CalcCost");
            Add(original[i], entry, "Model", changes);
        }
    }

    private static void ReplaceCards(object inventory, object shadow, string group, List<Change> changes)
    {
        var original = GameApi.Items(GameApi.Get(inventory, group));
        var copies = GameApi.Items(GameApi.Get(shadow, group));
        for (int i = 0; i < copies.Length; i++)
        {
            var entry = copies[i];
            if (!IsBannedEntry(entry)) continue;
            var before = GameApi.Get(entry, "CreationResult");
            var cost = GameApi.Read(entry, "_cost");
            var poolField = GameApi.Field(entry.GetType(), "_cardPool");
            var nativePool = poolField.GetValue(entry);
            var pool = GameApi.Items(nativePool).Where(c => !IsBanned("Card", c)).ToArray();
            if (pool.Length == 0) continue;
            var array = Array.CreateInstance(GameApi.Type("Models.CardModel"), pool.Length);
            for (int j = 0; j < pool.Length; j++) array.SetValue(pool[j], j);
            try
            {
                poolField.SetValue(entry, array);
                if (GameApi.UsesMerchantPurchaseSync) GameApi.Call(entry, "Populate", shadow);
                else GameApi.Call(entry, "Populate");
                if (IsBanned("Card", GameApi.Get(GameApi.Get(entry, "CreationResult"), "Card")))
                    throw new InvalidOperationException("Card hook returned a blacklisted card.");
                Add(original[i], entry, "CreationResult", changes);
            }
            catch (Exception ex) when (ex.GetBaseException() is InvalidOperationException || ex.GetBaseException() is ArgumentException)
            {
                GameApi.Set(entry, "CreationResult", before);
                GameApi.Write(entry, "_cost", cost);
                MerchantBlacklistLog.Warn("Card kept: no permitted replacement for this slot. " + ex.GetBaseException().Message);
            }
            finally { poolField.SetValue(entry, nativePool); }
        }
    }

    private static void Add(object original, object copy, string property, List<Change> changes)
    {
        if (GameApi.Property(original.GetType(), property).GetSetMethod(true) == null)
            throw new MissingMethodException(original.GetType().Name, property + " setter");
        changes.Add(new Change(original, property, GameApi.Get(original, property), GameApi.Get(copy, property),
            (int)GameApi.Read(original, "_cost"), (int)GameApi.Read(copy, "_cost")));
    }
}
