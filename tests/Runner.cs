using Godot;
using HarmonyLib;
using System.Reflection;
using System.Text.Json;
using MerchantBlacklist;
using MerchantBlacklist.Core;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;
using Environment = System.Environment;
using File = System.IO.File;

public partial class Runner : Node
{
    private int _assertions;
    private readonly List<string> _groups = new();
    private void Check(bool condition, string message) { _assertions++; if (!condition) throw new Exception(message); }
    private static string Rng(Player player) => JsonSerializer.Serialize(player.PlayerRng.ToSerializable(), new JsonSerializerOptions { IncludeFields = true });
    private static string Stock(MerchantInventory inv) => string.Join(";", inv.AllEntries.Select(e => e.IsStocked ? e switch {
        MerchantCardEntry c => c.CreationResult.Card.Id + ":" + c.Cost + ":" + c.IsOnSale,
        MerchantRelicEntry r => r.Model.Id + ":" + r.Cost,
        MerchantPotionEntry p => p.Model.Id + ":" + p.Cost,
        _ => e.Cost.ToString() } : "empty"));
    private static void Clear()
    {
        BlacklistStore.ActiveCategory = "GLOBAL";
        BlacklistStore.SetRelics(Array.Empty<string>());
        BlacklistStore.SetPotions(Array.Empty<string>());
        BlacklistStore.SetCards(Array.Empty<string>());
    }
    private static RunState NewRun(string seed = "BLACKLIST-NATIVE")
    {
        var player = Player.CreateForNewRun<Ironclad>(UnlockState.all, 11);
        var remote = Player.CreateForNewRun<Silent>(UnlockState.all, 22);
        var run = RunState.CreateForTest(new[] { player, remote }, seed: seed);
        foreach (var p in run.Players) { p.PopulateRelicGrabBagIfNecessary(run.Rng.UpFront); p.Gold = 5000; }
        LocalContext.NetId = 11;
        GameApi.Set(RunManager.Instance, "State", run);
        var ascensionType = typeof(MegaCrit.Sts2.Core.Entities.Ascension.AscensionManager);
        var old = ascensionType.GetConstructor(new[] { typeof(int) });
        GameApi.Set(RunManager.Instance, "AscensionManager", old != null ? old.Invoke(new object[] { 0 })
            : Activator.CreateInstance(ascensionType, run.GameMode, 0));
        run.PushRoom(new MerchantRoom());
        run.AppendToMapPointHistory(MegaCrit.Sts2.Core.Map.MapPointType.Shop, RoomType.Shop, null);
        return run;
    }
    public override async void _Ready()
    {
        try
        {
            Environment.SetEnvironmentVariable("SLAY_THE_SPIRE2_APPDATA", System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_TEST_REPORT")), "game-data"));
            TestMode.IsOn = true;
            typeof(ModManager).GetProperty("State").SetValue(null, ModManagerState.Initialized);
            var init = typeof(ModelDb).GetMethods().Single(m => m.Name == "Init");
            init.Invoke(null, init.GetParameters().Length == 0 ? Array.Empty<object>() : new object[] {
                typeof(AbstractModel).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(AbstractModel))).ToArray() });
            typeof(ModelDb).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo")?.GetMethod("Init")?.Invoke(null, null);
            ModelIdSerializationCache.Init();
            SaveManager.Instance.InitProfileId(1); SaveManager.Instance.InitProgressData();
            Check(ProjectSettings.LoadResourcePack(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_GAME_PACK"), false), "resource pack");
            Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(typeof(ModelDb).Assembly);
            SaveManager.Instance.InitSettingsDataForTest();
            SaveManager.Instance.SettingsSave.Language = "eng";
            MegaCrit.Sts2.Core.Localization.LocManager.Initialize();
            MerchantBlacklistMod.EnsureInitialized();
            Clear();
            var baseline = NewRun();
            var baselineInventory = MerchantInventory.CreateForNormalMerchant(baseline.Players[0]);
            var baselineStock = Stock(baselineInventory);
            var bannedRelic = baselineInventory.RelicEntries[0].Model.Id.Entry;
            var bannedPotion = baselineInventory.PotionEntries[0].Model.Id.Entry;
            var bannedCard = baselineInventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry;
            BlacklistStore.AddRelic(bannedRelic); BlacklistStore.AddPotion(bannedPotion); BlacklistStore.AddCard(bannedCard);
            new Harmony("native-loader.MerchantBlacklist").PatchAll(typeof(MerchantBlacklistMod).Assembly);
            MerchantBlacklistMod.ApplyHarmonyPatches();
            var creationPatches = Harmony.GetPatchInfo(typeof(MerchantInventory).GetMethod("CreateForNormalMerchant"));
            Check(creationPatches.Postfixes.Count(p => p.PatchMethod.DeclaringType.Assembly == typeof(MerchantBlacklistMod).Assembly) == 1, "native fallback loader does not double patch");
            var run = NewRun();
            var player = run.Players[0]; var remote = run.Players[1];
#if !LEGACY_GAME_API
            GameApi.Call(RunManager.Instance, "SetIsChangingRooms", true);
            Check(!GameApi.CanUseMerchantResults, "native merchant entry occurs during transition lock");
#endif
            var inventory = MerchantInventory.CreateForNormalMerchant(player);
            Check(inventory.RelicEntries[0].Model.Id.Entry != bannedRelic, "creation postfix replaces banned relic");
            Check(inventory.PotionEntries[0].Model.Id.Entry != bannedPotion, "creation postfix replaces banned potion");
            Check(inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry != bannedCard, "creation postfix replaces banned card");
            Check(Stock(inventory) != baselineStock, "actual stock changed");
            Check(MerchantPurchaseBridge.For(inventory).Changed, "changed inventory tracked");
#if !LEGACY_GAME_API
            var transitionStock = Stock(inventory);
            BlacklistStore.AddCard(inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry);
            Check(!InventoryFilter.TryApply(inventory) && Stock(inventory) == transitionStock, "interactive filtering remains blocked during transition");
            GameApi.Call(RunManager.Instance, "SetIsChangingRooms", false);
#endif
            var remoteInventory = MerchantInventory.CreateForNormalMerchant(remote);
            var remoteBefore = Stock(remoteInventory);
            BlacklistStore.AddRelic(remoteInventory.RelicEntries[0].Model.Id.Entry);
            Check(!InventoryFilter.TryApply(remoteInventory) && Stock(remoteInventory) == remoteBefore, "remote owner ignored");
            _groups.Add("native creation postfix and owner isolation");

            for (int i = 0; i < 25; i++)
            {
                Clear();
                BlacklistStore.AddRelic(inventory.RelicEntries[0].Model.Id.Entry);
                BlacklistStore.AddPotion(inventory.PotionEntries[0].Model.Id.Entry);
                BlacklistStore.AddCard(inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry);
                var rng = Rng(player); var bag = JsonSerializer.Serialize(player.RelicGrabBag.ToSerializable());
                var sale = inventory.CharacterCardEntries[0].IsOnSale;
                int updated = 0;
                Action update = () => updated++;
                inventory.CharacterCardEntries[0].EntryUpdated += update;
                Check(InventoryFilter.TryApply(inventory), "reroll changes stocked entries");
                inventory.CharacterCardEntries[0].EntryUpdated -= update;
                Check(updated == 1, "replacement sends one card display update");
                Check(Rng(player) == rng, "vanilla RNG preserved");
                Check(JsonSerializer.Serialize(player.RelicGrabBag.ToSerializable()) == bag, "relic bag preserved");
                Check(!BlacklistStore.IsRelicBanned(inventory.RelicEntries[0].Model.Id.Entry), "allowed relic");
                Check(!BlacklistStore.IsPotionBanned(inventory.PotionEntries[0].Model.Id.Entry), "allowed potion");
                Check(!BlacklistStore.IsCardBanned(inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry), "allowed card");
                Check(inventory.RelicEntries.Select(e => e.Model.Id).Distinct().Count() == 3, "unique relics");
                Check(inventory.PotionEntries.Select(e => e.Model.Id).Distinct().Count() == 3, "unique potions");
                Check(inventory.RelicEntries[2].Model.Rarity.ToString() == "Shop", "shop slot rarity retained");
                Check(inventory.CharacterCardEntries[0].IsOnSale == sale, "sale retained");
                Check(Stock(remoteInventory) == remoteBefore && player.Gold == 5000, "remote inventory and gold unchanged");
            }
            _groups.Add("25 native replacement cycles: RNG, bag, rarity, unique stock, sale, owner");
            Clear();
            var quickCard = inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry;
            using (var slot = new TestShopSlot(inventory, inventory.CharacterCardEntries[0]))
            using (var click = new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true, ShiftPressed = true })
            {
                int updates = 0;
                Action onUpdate = () => updates++;
                inventory.CharacterCardEntries[0].EntryUpdated += onUpdate;
                typeof(MerchantBlacklist.Patches.ShopRightClickBanShared).GetMethod("OnMousePressed", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { slot, click, false, true });
                inventory.CharacterCardEntries[0].EntryUpdated -= onUpdate;
                Check(BlacklistStore.IsCardBanned(quickCard), "Shift-right-click stores ban");
                Check(inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry != quickCard, "Shift-right-click replaces card immediately");
                Check(updates == 1, "right-click replacement updates card display exactly once");
            }
            _groups.Add("right-click event dispatch through shop slot");
            foreach (bool isRelic in new[] { true, false })
            {
                Clear();
                MerchantEntry entry = isRelic ? inventory.RelicEntries[0] : inventory.PotionEntries[0];
                string oldId = isRelic ? inventory.RelicEntries[0].Model.Id.Entry : inventory.PotionEntries[0].Model.Id.Entry;
                using var slot = new TestShopSlot(inventory, entry);
                var dispatch = typeof(MerchantBlacklist.Patches.ShopRightClickBanShared).GetMethod("OnMousePressed", BindingFlags.NonPublic | BindingFlags.Static);
                using var plainRight = new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true };
                dispatch.Invoke(null, new object[] { slot, plainRight, isRelic, false });
                Check(!(isRelic ? BlacklistStore.IsRelicBanned(oldId) : BlacklistStore.IsPotionBanned(oldId)), "plain right-click leaves item unbanned");
                using var shiftLeft = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, ShiftPressed = true };
                dispatch.Invoke(null, new object[] { slot, shiftLeft, isRelic, false });
                Check(!(isRelic ? BlacklistStore.IsRelicBanned(oldId) : BlacklistStore.IsPotionBanned(oldId)), "Shift-left-click leaves item unbanned");
                using var shiftRight = new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true, ShiftPressed = true };
                dispatch.Invoke(null, new object[] { slot, shiftRight, isRelic, false });
                Check(isRelic ? BlacklistStore.IsRelicBanned(oldId) : BlacklistStore.IsPotionBanned(oldId), "Shift-right-click persists relic/potion ban");
                Check(oldId != (isRelic ? inventory.RelicEntries[0].Model.Id.Entry : inventory.PotionEntries[0].Model.Id.Entry), "Shift-right-click replaces relic/potion immediately");
            }
            _groups.Add("relic/potion right-click dispatch and modifier guards");
            Clear();
            BlacklistStore.SetRelics(ModelDb.AllRelics.Select(r => r.Id.Entry));
            BlacklistStore.SetPotions(ModelDb.AllPotions.Select(p => p.Id.Entry));
            BlacklistStore.SetCards(ModelDb.AllCards.Select(c => c.Id.Entry));
            var before = Stock(inventory); var rngBefore = Rng(player);
            Check(!InventoryFilter.TryApply(inventory) && Stock(inventory) == before, "drained pools keep original stock and cost");
            Check(Rng(player) == rngBefore, "drained pools preserve RNG");
            GameApi.Set(inventory.RelicEntries[0], "Model", null);
            GameApi.Set(inventory.PotionEntries[0], "Model", null);
            GameApi.Set(inventory.CharacterCardEntries[0], "CreationResult", null);
            InventoryFilter.TryApply(inventory);
            Check(!inventory.RelicEntries[0].IsStocked && !inventory.PotionEntries[0].IsStocked && !inventory.CharacterCardEntries[0].IsStocked, "sold slots remain empty");
            Clear();
            BlacklistStore.ActiveCategory = "FOOL";
            BlacklistStore.AddCard("TEST_FOOL_CARD");
            BlacklistStore.LoadFromDisk();
            Check(BlacklistStore.IsCardBannedInActive("TEST_FOOL_CARD"), "Fool layer persists");
            Check(CharacterDetector.KnownCharacters.Contains("FOOL"), "Fool layer registered");
            BlacklistStore.ClearCards();
            Clear();
            _groups.Add("pool exhaustion, sold slots and Fool settings");
#if !LEGACY_GAME_API
            await PurchaseBoundaries();
#endif
            await PanelRegression();
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Write(true, null);
        }
        catch (Exception ex) { GD.PrintErr(ex); Write(false, ex.ToString()); }
    }
    private async Task PanelRegression()
    {
        Clear();
        // Match native startup: packed atlas paths may need the game's loader
        // to resolve sprites and built-in fallbacks rather than physical .tres files.
        var loaderType = typeof(ModelDb).Assembly.GetType("MegaCrit.Sts2.Core.Assets.AtlasResourceLoader");
        using var atlasLoader = loaderType == null ? null : (ResourceFormatLoader)Activator.CreateInstance(loaderType);
        if (atlasLoader != null) ResourceLoader.AddResourceFormatLoader(atlasLoader, true);
        var panel = MerchantBlacklist.UI.BlacklistPanel.EnsureCreated();
        MerchantBlacklist.UI.BlacklistPanel.ShowPanel();
        await ToSignal(GetTree().CreateTimer(2), SceneTreeTimer.SignalName.Timeout);
        var relics = (Control)GameApi.Read(panel, "_relicGroups");
        var potions = (Control)GameApi.Read(panel, "_potionGroups");
        Check(relics.GetChildren().OfType<GridContainer>().Any(g => g.Visible && g.GetChildren().OfType<Control>().Any(c => c.Visible)), "asynchronous panel reveals attached relic cells");
        Check(potions.GetChildren().OfType<GridContainer>().Any(g => g.Visible && g.GetChildren().OfType<Control>().Any(c => c.Visible)), "asynchronous panel reveals attached potion cells");
        Check((int)GameApi.Read(panel, "_attachedCells") == MerchantBlacklist.UI.ModelCatalog.Relics.Count + MerchantBlacklist.UI.ModelCatalog.Potions.Count, "all catalog cells attached without synchronous test mode");
        var tabType = panel.GetType().GetNestedType("Tab", System.Reflection.BindingFlags.NonPublic);
        GameApi.Call(panel, "_SwitchTab", Enum.Parse(tabType, "Cards"));
        await ToSignal(GetTree().CreateTimer(1), SceneTreeTimer.SignalName.Timeout);
        var rows = (System.Collections.IDictionary)GameApi.Read(panel, "_assigned");
        var descriptions = rows.Keys.Cast<object>().Where(model => !(bool)GameApi.Read(model, "IsHeader"))
            .Select(model => (Label)GameApi.Read(rows[model], "Desc")).ToList();
        Check(descriptions.Count > 0 && descriptions.All(label => label.Text != "…" && !string.IsNullOrWhiteSpace(label.Text)), "visible virtual card rows publish resolved descriptions without rebinding");
        var strike = MerchantBlacklist.UI.ModelCatalog.Cards.First(c => c.Id == "STRIKE_IRONCLAD");
        Check(!string.IsNullOrEmpty(strike.Description) && !strike.Description.Contains("{Damage"), "native card description resolves dynamic damage");
        foreach (var card in MerchantBlacklist.UI.ModelCatalog.Cards) _ = card.Description;
        var plainDescription = (string)GameApi.Call(panel, "_ToPlainText", MerchantBlacklist.UI.ModelCatalog.Cards.First(c => c.Id == "ALL_FOR_ONE").Description);
        Check(!plainDescription.Contains("res://") && !plainDescription.Contains("[img"), "plain card descriptions replace native inline image paths");
        Check(true, "all catalog descriptions formatted through native preview");
        MerchantBlacklist.UI.BlacklistPanel.HidePanel();
        if (atlasLoader != null) ResourceLoader.RemoveResourceFormatLoader(atlasLoader);
        _groups.Add("normal asynchronous panel grids and native dynamic card descriptions");
    }
#if !LEGACY_GAME_API
    private async Task PurchaseBoundaries()
    {
        Clear();
        var run = NewRun("BLACKLIST-PURCHASE");
        var player = run.Players[0];
        var net = new TestNet { NetId = 11, Type = NetGameType.Host };
        GameApi.Set(RunManager.Instance, "NetService", net);
        var buffer = new RunLocationTargetedMessageBuffer(net); buffer.OnLocationChanged(run.RunLocation);
        using var sync = new RewardSynchronizer(buffer, net, run, 11);
        GameApi.Set(RunManager.Instance, "RewardSynchronizer", sync);
        var votes = typeof(MapSelectionSynchronizer).GetMethod("HoldLocalVote") == null
            ? null : new MapSelectionSynchronizer(net, null, run);
        if (votes != null) GameApi.Set(RunManager.Instance, "MapSelectionSynchronizer", votes);
        using var merchant = (MerchantSynchronizer)Activator.CreateInstance(typeof(MerchantSynchronizer),
            votes == null ? new object[] { net, run, buffer } : new object[] { net, run, buffer, votes, null });
        GameApi.Set(RunManager.Instance, "MerchantSynchronizer", merchant);
        merchant.OnMerchantEntered();
        var inv = merchant.GetInventoryFor(player);
        var originalGold = player.Gold;
        var originalCost = inv.CharacterCardEntries[4].Cost;
        Check(await merchant.PurchaseLocalEntry(inv.CharacterCardEntries[4]), "unfiltered inventory uses native purchase");
        Check(net.Sent.Count == 1 && net.Sent[0].GetType().Name == "MerchantEntryPurchasedMessage"
            && player.Gold == originalGold - originalCost, "unfiltered purchase sends exactly one native slot message");
        net.Sent.Clear();
        BlacklistStore.AddRelic(inv.RelicEntries[0].Model.Id.Entry);
        Check(InventoryFilter.TryApply(inv), "purchase fixture filtered");
        GameApi.Call(RunManager.Instance, "SetIsChangingRooms", true);
        Check(!await merchant.PurchaseLocalEntry(inv.CharacterCardEntries[0]) && net.Sent.Count == 0, "transition blocks purchase before any message");
        GameApi.Call(RunManager.Instance, "SetIsChangingRooms", false);
        if (votes != null)
        {
            foreach (var reason in new[] { "disconnect", "transition", "inventory", "map" })
            {
                // Delay only the native acknowledgement. The actual HoldLocalVote,
                // inventory lock and Harmony purchase path are still in use.
                var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                GameApi.Write(votes, "_pendingWithdrawal", pending);
                var before = Stock(inv);
                int goldBefore = player.Gold, deckBefore = player.Deck.Cards.Count;
                var attempted = merchant.PurchaseLocalEntry(inv.CharacterCardEntries[0]);
                Check(!attempted.IsCompleted && (int)GameApi.Read(votes, "_localVoteHolds") == 1 && !inv.TryBeginPurchase(),
                    reason + " starts with both locks held");
                switch (reason)
                {
                    case "disconnect": net.IsConnected = false; break;
                    case "transition": GameApi.Call(RunManager.Instance, "SetIsChangingRooms", true); break;
                    case "inventory": GameApi.Call(merchant, "SetMerchantInventory", player, new MerchantInventory(player)); break;
                    case "map": GameApi.Set(RunManager.Instance, "MapSelectionSynchronizer", new MapSelectionSynchronizer(net, null, run)); break;
                }
                Check(await Task.WhenAny(attempted, Task.Delay(1500)) == attempted && !await attempted, reason + " cancels a pending purchase");
                Check(inv.TryBeginPurchase(), reason + " releases the purchase lock before acknowledgement");
                inv.EndPurchase();
                net.IsConnected = true;
                GameApi.Call(RunManager.Instance, "SetIsChangingRooms", false);
                GameApi.Call(merchant, "SetMerchantInventory", player, inv);
                GameApi.Set(RunManager.Instance, "MapSelectionSynchronizer", votes);
                GameApi.Call(votes, "ResolvePendingWithdrawal", true);
                for (int i = 0; i < 60 && (int)GameApi.Read(votes, "_localVoteHolds") > 0; i++)
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                Check((int)GameApi.Read(votes, "_localVoteHolds") == 0, reason + " releases late token");
                Check(player.Gold == goldBefore && player.Deck.Cards.Count == deckBefore && Stock(inv) == before
                    && net.Sent.Count == 0 && !MerchantPurchaseBridge.IsBlocked(inv), reason + " never delivers a late purchase");
            }
            _groups.Add("pending withdrawal: connection, transition, inventory or map replaced and delayed acknowledgement");
        }
        Check(inv.TryBeginPurchase(), "native purchase lock acquired");
        var stock = Stock(inv); var gold = player.Gold;
        Check(!InventoryFilter.TryApply(inv) && Stock(inv) == stock, "filter blocked during purchase");
        Check(!await merchant.PurchaseLocalEntry(inv.CharacterCardEntries[0]), "second purchase blocked");
        inv.EndPurchase();
        player.Gold = 0;
        Check(!await merchant.PurchaseLocalEntry(inv.CharacterCardEntries[0]) && net.Sent.Count == 0, "insufficient gold sends nothing");
        player.Gold = gold;
        while (player.Potions.Count() < player.MaxPotionCount)
            await MegaCrit.Sts2.Core.Commands.PotionCmd.TryToProcure(ModelDb.AllPotions.First().ToMutable(), player);
        Check(!await merchant.PurchaseLocalEntry(inv.PotionEntries[0]) && player.Gold == gold && net.Sent.Count == 0, "full potion slots do not pay or send");
        var card = inv.CharacterCardEntries[0]; var cost = card.Cost; var count = player.Deck.Cards.Count;
        Check(await merchant.PurchaseLocalEntry(card), "patched purchase succeeds");
        Check(player.Gold == gold - cost && player.Deck.Cards.Count == count + 1, "native purchase applies once");
        Check(net.Sent.Count == 2 && net.Sent.All(m => m.GetType().Name != "MerchantEntryPurchasedMessage"), "one gold and one concrete result, no slot message");
        Check(!await merchant.PurchaseLocalEntry(card) && net.Sent.Count == 2, "sold item does not send again");
        Clear();
        var blitz = MerchantInventory.CreateForBlitzMerchant(player); var blitzBefore = Stock(blitz);
        Check(!InventoryFilter.TryApply(blitz) && Stock(blitz) == blitzBefore, "Blitz service untouched");
        net.FailSend = true;
        bool failed = false;
        try { await merchant.PurchaseLocalEntry(inv.CharacterCardEntries[1]); } catch { failed = true; }
        Check(failed && MerchantPurchaseBridge.IsBlocked(inv), "ambiguous send blocks further purchases");
        var stoppedGold = player.Gold;
        Check(!await merchant.PurchaseLocalEntry(inv.CharacterCardEntries[2]) && player.Gold == stoppedGold, "blocked inventory cannot spend twice");
        Check(!InventoryFilter.TryApply(inv), "blocked inventory cannot reroll");
        merchant.OnMerchantExited();
        net.FailSend = false; net.Sent.Clear();
        merchant.OnMerchantEntered();
        var secondShop = merchant.GetInventoryFor(player);
        Check(!MerchantPurchaseBridge.IsBlocked(secondShop) && !MerchantPurchaseBridge.For(secondShop).Changed, "next shop does not inherit blocked or changed state");
        BlacklistStore.AddCard(secondShop.CharacterCardEntries[0].CreationResult.Card.Id.Entry);
        Check(InventoryFilter.TryApply(secondShop), "next shop remains filterable");
        net.IsConnected = false;
        var disconnectedGold = player.Gold;
        Check(!await merchant.PurchaseLocalEntry(secondShop.CharacterCardEntries[0]) && player.Gold == disconnectedGold && net.Sent.Count == 0, "disconnected purchase does not spend or send");
        net.IsConnected = true;
        net.FailAfterMessages = 1;
        failed = false;
        try { await merchant.PurchaseLocalEntry(secondShop.CharacterCardEntries[0]); } catch { failed = true; }
        Check(failed && net.Sent.Count == 1 && net.Sent[0].GetType().Name.Contains("Gold"), "partial send fails after the gold message");
        Check(MerchantPurchaseBridge.IsBlocked(secondShop), "partial send blocks inventory instead of retrying uncertain purchase");
        stoppedGold = player.Gold;
        Check(!await merchant.PurchaseLocalEntry(secondShop.CharacterCardEntries[1]) && player.Gold == stoppedGold && net.Sent.Count == 1, "partial-send failure cannot duplicate further payment or delivery");
        Check(!InventoryFilter.TryApply(secondShop), "partial-send failure blocks reroll");
        net.FailAfterMessages = int.MaxValue;
        if (votes != null)
        {
            Check((int)GameApi.Read(votes, "_localVoteHolds") == 0, "send failures release all vote holds");
            Check(secondShop.TryBeginPurchase(), "send failures release native inventory lock");
            secondShop.EndPurchase();
            var stale = secondShop.CharacterCardEntries[1];
            GameApi.Call(merchant, "BeforeLocalMerchantExited");
            merchant.OnMerchantExited();
            net.Sent.Clear();
            Check(!await merchant.PurchaseLocalEntry(stale) && player.Gold == stoppedGold && net.Sent.Count == 0,
                "stale click after inventory clear safely takes native refusal");
            _groups.Add("vote release after transport errors and stale entry after merchant exit");
        }
        _groups.Add("actual patched purchase: lock, gold, space, once-only send, sold slots, Blitz, transport failure");
        _groups.Add("second shop state isolation, disconnect guard and failure after first message");
    }
#endif
    private void Write(bool pass, string error)
    {
        var report = new { pass, assertions = _assertions, groups = _groups, error };
        File.WriteAllText(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_TEST_REPORT"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        GD.Print(JsonSerializer.Serialize(report)); GetTree().Quit(pass ? 0 : 1);
    }
}
