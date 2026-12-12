using Godot;
using HarmonyLib;
using System.Reflection;
using System.Text.Json;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Migrations;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Checksums;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Entities.Creatures;
using Environment = System.Environment;
using File = System.IO.File;
using Path = System.IO.Path;

// Two separate headless processes. Files are readiness/expected-result barriers only;
// all gameplay changes travel through the unmodified ENet transport and game receivers.
public partial class NativePeer : Node
{
    private INetGameService _net;
    private string _dir, _role;
    private int _assertions;
    private Assembly _mod, _refresh;
    private bool _resumed;
    private static object CreateAscension(RunState run) => new MegaCrit.Sts2.Core.Entities.Ascension.AscensionManager(run.GameMode, 0);
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static void Set(object target, string name, object value) => target.GetType().GetProperty(name, Flags).SetValue(target, value);
    private static string Snapshot(Player p) => JsonSerializer.Serialize(new {
        p.Gold,
        cards = p.Deck.Cards.Select(c => c.Id.Entry + ":" + c.CurrentUpgradeLevel).ToArray(),
        relics = p.Relics.Select(r => r.Id.Entry).ToArray(),
        potions = p.Potions.Select(p => p?.Id.Entry).ToArray(),
        hp = p.Creature.CurrentHp, maxHp = p.Creature.MaxHp, p.ExtraFields.CardShopRemovalsUsed
    });
    private static string Stock(MerchantInventory inventory) => string.Join(";", inventory.AllEntries.Select(e => e.IsStocked ? e switch {
        MerchantCardEntry card => card.CreationResult.Card.Id + ":" + card.Cost,
        MerchantRelicEntry relic => relic.Model.Id + ":" + relic.Cost,
        MerchantPotionEntry potion => potion.Model.Id + ":" + potion.Cost,
        _ => e.Cost.ToString() } : "empty"));
    private object ModCall(string type, string method, params object[] args) =>
        _mod.GetType("MerchantBlacklist.Core." + type).GetMethod(method, Flags).Invoke(null, args);
    private void Check(bool condition, string message) { _assertions++; if (!condition) throw new Exception(message); }
    private void Publish(string name, string contents)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path + ".tmp", contents);
        File.Move(path + ".tmp", path, true);
    }
    private async Task Until(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(description);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }
    private async Task<string> ReadPublished(string name)
    {
        string contents = null;
        await Until(() => {
            try { contents = File.ReadAllText(Path.Combine(_dir, name)); return true; }
            catch (System.IO.IOException) { return false; }
        }, "read published " + name);
        return contents;
    }
    public override void _Process(double delta) => _net?.Update();
    public override async void _Ready()
    {
        _dir = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_DIR");
        _role = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_ROLE");
        bool host = _role == "host";
        var modPath = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_MOD_DLL");
        bool otherRelics = bool.TryParse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_OTHER_RELICS"), out var allowOthers) && allowOthers;
        bool courier = bool.TryParse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_COURIER"), out var useCourier) && useCourier;
        bool effects = bool.TryParse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_EFFECTS"), out var useEffects) && useEffects;
        bool rejoin = bool.TryParse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_REJOIN"), out var useRejoin) && useRejoin;
        bool rejoinInShop = bool.TryParse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_REJOIN_IN_SHOP"), out var shopRejoin) && shopRejoin;
        bool combatRound = bool.TryParse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_COMBAT_ROUND"), out var playRound) && playRound;
        bool fool = bool.TryParse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_FOOL"), out var useFool) && useFool;
        bool installedHost = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_INSTALLED_ROLE") == "host";
        bool bothInstalled = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_BOTH_INSTALLED") == "True";
        bool isBuyer = host == installedHost;
        bool diskResume = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_DISK_RESUME") == "True";
        try
        {
            TestMode.IsOn = true;
            Environment.SetEnvironmentVariable("SLAY_THE_SPIRE2_APPDATA", Path.Combine(_dir, _role + "-settings"));
            typeof(ModManager).GetProperty("State").SetValue(null, ModManagerState.Initialized);
            var init = typeof(ModelDb).GetMethods().Single(m => m.Name == "Init");
            init.Invoke(null, init.GetParameters().Length == 0 ? Array.Empty<object>() : new object[] {
                typeof(AbstractModel).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(AbstractModel))).ToArray() });
            typeof(ModelDb).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo")?.GetMethod("Init")?.Invoke(null, null);
            ModelIdSerializationCache.Init();
            SaveManager.Instance.InitProfileId(1); SaveManager.Instance.InitProgressData();
            Check(ProjectSettings.LoadResourcePack(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_GAME_PACK"), false), "game PCK");
            Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(typeof(ModelDb).Assembly);
            SaveManager.Instance.InitSettingsDataForTest();
            SaveManager.Instance.SettingsSave.Language = "eng";
            MegaCrit.Sts2.Core.Localization.LocManager.Initialize();
            if (!string.IsNullOrEmpty(modPath))
            {
                var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(NativePeer).Assembly);
                var loader = context.LoadFromAssemblyPath(modPath);
                var refreshPath = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_REFRESH_DLL");
                bool reverse = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_REVERSE_LOAD") == "True";
                void LoadRefresh()
                {
                    if (string.IsNullOrEmpty(refreshPath)) return;
                    var refresh = context.LoadFromAssemblyPath(refreshPath);
                    var entry = refresh.GetTypes().Single(t => t.GetCustomAttribute<ModInitializerAttribute>() != null);
                    entry.GetMethod(entry.GetCustomAttribute<ModInitializerAttribute>().initializerMethod).Invoke(null, null);
                    _refresh = context.Assemblies.Single(a => a.GetName().Name == "RefreshShop.Impl");
                    _refresh.GetType("RefreshShop.RefreshShopConfig").GetMethod("SetCostFromRitsuLib", Flags).Invoke(null, new object[] { 0 });
                    _refresh.GetType("RefreshShop.RefreshShopConfig").GetMethod("SetRefillsPurchasedFromRitsuLib", Flags).Invoke(null, new object[] { true });
                }
                if (reverse) LoadRefresh();
                var modEntry = loader.GetTypes().Single(t => t.GetCustomAttribute<ModInitializerAttribute>() != null);
                var initialize = modEntry.GetMethod(modEntry.GetCustomAttribute<ModInitializerAttribute>().initializerMethod);
                initialize.Invoke(null, null);
                _mod = context.Assemblies.Single(a => a.GetName().Name == "MerchantBlacklist.Impl");
                Check(Path.GetFullPath(_mod.Location) == Path.Combine(Path.GetDirectoryName(modPath), "bin", "g0.113.0", "MerchantBlacklist.Impl.dll"), "real loader selects packaged implementation");
                var modType = _mod.GetType("MerchantBlacklist.MerchantBlacklistMod");
                await Until(() => (bool)modType.GetField("_initialized", Flags).GetValue(null), "delayed mod initialization");
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                Check(GetTree().Root.GetChildren().Any(n => n.Name == "MerchantBlacklistInput" && n.IsNodeReady()), "input node initialized through loader");
                initialize.Invoke(null, null);
                modType.GetMethod("Initialize", Flags).Invoke(null, null);
                var patches = Harmony.GetPatchInfo(typeof(MerchantInventory).GetMethod("CreateForNormalMerchant"));
                Check(patches.Postfixes.Count(p => p.PatchMethod.DeclaringType.Assembly == _mod) == 1, "repeated loader and implementation initialization does not duplicate patches");
                if (!reverse) LoadRefresh();
            }
            Check((_mod != null) == (isBuyer || bothInstalled), "mod presence matches installation scenario");
            Check(AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "MerchantBlacklist") == (_mod != null), "only configured processes load MerchantBlacklist");
            Check(AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "MerchantBlacklist.Impl") == (_mod != null), "only configured processes load implementation");

            MessageTypes.Initialize();
            ActionTypes.Initialize();
            var version = new PeerVersionInfo { version = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_VERSION"), idDatabaseHash = ModelIdSerializationCache.Hash,
                gameplayAffectingMods = new(), otherMods = _mod == null ? new() : new() { "MerchantBlacklist" } };
            ushort port = ushort.Parse(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_PORT"));
            if (host)
            {
                var server = new NetHostGameService(version); _net = server;
                Check(server.StartENetHost(port, 2) == null, "ENet host started");
                Publish("host-listening", "ready");
                await Until(() => server.ConnectedPeers.Count == 1, "host handshake");
                server.SetPeerReadyForBroadcasting(2);
            }
            else
            {
                var client = new NetClientGameService(version); _net = client;
                var transport = new ENetClient(client); client.Initialize(transport, PlatformType.None);
                Check(await transport.ConnectToHost(2, "127.0.0.1", port) == null, "ENet client connected");
                await Until(() => client.IsConnected, "client handshake");
            }
            var p1 = fool && installedHost ? Player.CreateForNewRun<Fool>(UnlockState.all, 1) : Player.CreateForNewRun<Ironclad>(UnlockState.all, 1);
            var p2 = fool && !installedHost ? Player.CreateForNewRun<Fool>(UnlockState.all, 2) : Player.CreateForNewRun<Silent>(UnlockState.all, 2);
            var run = RunState.CreateForTest(new[] { p1, p2 }, seed: "NATIVEENET");
            foreach (var player in run.Players) player.PopulateRelicGrabBagIfNecessary(run.Rng.UpFront);
            p1.Gold = p2.Gold = 2000;
            LocalContext.NetId = _net.NetId;
            Set(RunManager.Instance, "State", run);
            Set(RunManager.Instance, "AscensionManager", (MegaCrit.Sts2.Core.Entities.Ascension.AscensionManager)CreateAscension(run));
            Set(RunManager.Instance, "NetService", _net);
            run.PushRoom(new MerchantRoom());
            var buffer = new RunLocationTargetedMessageBuffer(_net);
            buffer.OnLocationChanged(run.RunLocation);
            using var sync = new RewardSynchronizer(buffer, _net, run, _net.NetId);
            Set(RunManager.Instance, "RewardSynchronizer", sync);
            using var choices = new PlayerChoiceSynchronizer(_net, run);
            Set(RunManager.Instance, "PlayerChoiceSynchronizer", choices);
            using var rewards = new RewardsSetSynchronizer(buffer, _net, run, _net.NetId);
            Set(RunManager.Instance, "RewardsSetSynchronizer", rewards);
            var selectors = new CardSelectorStack(run);
            Set(RunManager.Instance, "CardSelectorStack", selectors);
            var selector = new TestCardSelector();
            selector.PrepareToSelectCardRewardAtIndex(0);
            selector.PrepareToSelect(new[] { 0 });
            using var selectorScope = CardSelectorStack.SetTestSelector(selector);
            RewardsSet.testSelector = async set => {
                foreach (var reward in set.Rewards)
                {
                    if (reward is PotionReward && set.Player.Potions.Count() >= set.Player.MaxPotionCount)
                    { rewards.SkipLocalRewardsSet(); return; }
                    Check(await rewards.SelectLocalReward(reward), "native reward selection after relic acquisition");
                }
            };
            bool voteProtection = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_PEER_VOTE_PROTECTION") == "True";
            using var merchant = CreateMerchant(run, buffer, voteProtection);
            Set(RunManager.Instance, "MerchantSynchronizer", merchant);
            merchant.OnMerchantEntered();
            var inv1 = merchant.GetInventoryFor(p1);
            var inv2 = merchant.GetInventoryFor(p2);
            var active = installedHost ? p1 : p2;
            var other = installedHost ? p2 : p1;
            var bank = (MawBank)ModelDb.Relic<MawBank>().ToMutable();
            await RelicCmd.Obtain(bank, active);
            if (courier) await RelicCmd.Obtain(ModelDb.Relic<TheCourier>().ToMutable(), active);
            run.AppendToMapPointHistory(MapPointType.Shop, RoomType.Shop, null);
            buffer.OnLocationChanged(run.RunLocation);
            var untouched = Snapshot(other);
            var inventory = installedHost ? inv1 : inv2;
            var originalStock = Stock(inventory);
            Publish(_role + "-original-stock", originalStock);
            var foreignIds = other.Character.RelicPool.GetUnlockedRelics(active.UnlockState)
                .Select(relic => relic.Id).Except(active.Character.RelicPool.GetUnlockedRelics(active.UnlockState).Select(relic => relic.Id)).ToHashSet();
            MerchantRelicEntry foreignEntry = null;
            Publish(_role + "-ready", "ready");
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-ready" : "host-ready")), "receiver readiness");
            Check(originalStock == await ReadPublished(host ? "client-original-stock" : "host-original-stock"), "original inventories identical across peers");
            if (voteProtection)
            {
                await TestVoteProtection(merchant, inventory, active, other, isBuyer, bothInstalled);
                Write(true, null);
                return;
            }
            for (int step = 0; step < (effects ? 11 : 4); step++)
            {
                if (isBuyer)
                {
                    if (step == 0)
                    {
                        var oldCard = inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry;
                        var oldRelic = inventory.RelicEntries[0].Model.Id.Entry;
                        var oldPotion = inventory.PotionEntries[0].Model.Id.Entry;
                        ModCall("BlacklistStore", "AddCard", oldCard);
                        ModCall("BlacklistStore", "AddRelic", oldRelic);
                        ModCall("BlacklistStore", "AddPotion", oldPotion);
                        var rngBefore = JsonSerializer.Serialize(active.PlayerRng.ToSerializable(), new JsonSerializerOptions { IncludeFields = true });
                        Check((bool)ModCall("InventoryFilter", "TryApply", inventory), "blacklist replacements committed");
                        Check(inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry != oldCard, "blacklisted card replaced");
                        Check(inventory.RelicEntries[0].Model.Id.Entry != oldRelic, "blacklisted relic replaced");
                        Check(inventory.PotionEntries[0].Model.Id.Entry != oldPotion, "blacklisted potion replaced");
                        Check(active.Gold == 2000, "filter does not charge gold");
                        Check(rngBefore == JsonSerializer.Serialize(active.PlayerRng.ToSerializable(), new JsonSerializerOptions { IncludeFields = true }), "filter preserves native RNG");
                        Check(!(bool)ModCall("InventoryFilter", "TryApply", installedHost ? inv2 : inv1), "remote inventory is not filtered");
                        if (_refresh != null)
                        {
                            var priorCardCount = active.Deck.Cards.Count;
                            var priorGold = active.Gold;
                            var priorCost = inventory.CharacterCardEntries[1].Cost;
                            Check(await merchant.PurchaseLocalEntry(inventory.CharacterCardEntries[1]), "combined purchase before first refresh");
                            Check(active.Deck.Cards.Count == priorCardCount + 1 && active.Gold == priorGold - priorCost, "combined pre-refresh purchase occurs once");
                            Check(await (Task<bool>)_refresh.GetType("RefreshShop.ShopRefreshService").GetMethod("RefreshAsync", Flags).Invoke(null, new object[] { inventory }), "combined refresh committed");
                            Check(!(bool)ModCall("BlacklistStore", "IsCardBanned", inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry), "combined refresh respects card blacklist");
                            Check(!(bool)ModCall("BlacklistStore", "IsRelicBanned", inventory.RelicEntries[0].Model.Id.Entry), "combined refresh respects relic blacklist");
                            Check(!(bool)ModCall("BlacklistStore", "IsPotionBanned", inventory.PotionEntries[0].Model.Id.Entry), "combined refresh respects potion blacklist");
                        }
                    }
                    else
                    {
                        if (step >= 4 && step < 10)
                        {
                            var target = step == 4 ? ModelDb.Relic<Whetstone>().ToMutable()
                                : step == 5 ? ModelDb.Relic<MembershipCard>().ToMutable()
                                : step == 6 ? ModelDb.Relic<Strawberry>().ToMutable()
                                : step == 7 ? ModelDb.Relic<WarPaint>().ToMutable()
                                : step == 8 ? ModelDb.Relic<Orrery>().ToMutable() : ModelDb.Relic<Cauldron>().ToMutable();
                            Set(inventory.RelicEntries[0], "Model", target);
                            inventory.RelicEntries[0].CalcCost();
                        }
                        MerchantEntry item = step == 1 ? inventory.CharacterCardEntries[0] : step == 2 ? inventory.PotionEntries[0] : step == 3 ? foreignEntry ?? inventory.RelicEntries[0] : step == 10 ? inventory.CardRemovalEntry : inventory.RelicEntries[0];
                        Check(await merchant.PurchaseLocalEntry(item), "native purchase endpoint step " + step);
                        Check(item.IsStocked == (step != 10 && courier), "native restock or empty slot step " + step);
                    }
                    Publish("expected-" + step, Snapshot(active));
                    await Until(() => File.Exists(Path.Combine(_dir, "received-" + step)), "remote application step " + step);
                    Check(await ReadPublished("received-" + step) == Snapshot(active), "remote snapshot matches step " + step);
                }
                else
                {
                    await Until(() => File.Exists(Path.Combine(_dir, "expected-" + step)), "sender step " + step);
                    var expected = await ReadPublished("expected-" + step);
                    await Until(() => Snapshot(active) == expected, "native receiver snapshot step " + step);
                    Check(Snapshot(other) == untouched, "other player unchanged step " + step);
                    Check(AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "MerchantBlacklist.Impl") == bothInstalled, "receiver implementation presence matches scenario");
                    Publish("received-" + step, Snapshot(active));
                }
            }
            if (effects)
            {
                await Until(() => rewards.GetNextRewardIds().ElementAt(run.GetPlayerSlotIndex(active)) == 2
                    && rewards.IsRewardsSetCompleted(active, 1), "relic reward sets completed before transition");
                Check(true, "relic reward selection completed before transition");
            }
            if (rejoinInShop)
            {
                using var shopLobbyScope = new LobbyScope(new RunLobby(run.GameMode, _net, new LobbyListener(), run,
                    new[] { new RunLobbyPlayer { id = 1 }, new RunLobbyPlayer { id = 2 } }));
                await Rejoin(run, active, version, port, shopLobbyScope.Value, true);
                Write(true, null);
                return;
            }
            // Demonstrate the history limit using the real, unmodified exit routine.
            merchant.OnMerchantExited();
            var history = run.CurrentMapPointHistoryEntry.GetEntry(active.NetId);
            Publish(_role + "-history.json", JsonSerializer.Serialize(new {
                gainedCards = history.CardsGained.Select(c => c.Id.ToString()),
                cards = history.CardChoices.Select(c => new { id = c.Card.Id.ToString(), picked = c.wasPicked }),
                relics = history.RelicChoices.Select(c => new { id = c.choice.ToString(), picked = c.wasPicked }),
                potions = history.PotionChoices.Select(c => new { id = c.choice.ToString(), picked = c.wasPicked }),
                history.BoughtRelics, history.BoughtPotions, history.GoldSpent, history.GoldLost
            }));
            PublishHistoryText(run, history);
            // A purchase-only hook deliberately diverges while in the shop. The normal
            // map transition must converge full saved player state before saving.
            Check(bank.HasItemBeenBought == (isBuyer || effects), "real purchase hook state before transition");
            var lobby = new RunLobby(run.GameMode, _net, new LobbyListener(), run,
                new[] { new RunLobbyPlayer { id = 1 }, new RunLobbyPlayer { id = 2 } });
            using var stateSync = new CombatStateSynchronizer(_net, lobby, run);
            Publish(_role + "-transition-ready", "ready");
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-transition-ready" : "host-transition-ready")), "transition readiness");
            stateSync.StartSync();
            var wait = stateSync.WaitForSync();
            await Until(() => wait.IsCompleted, "native map transition sync");
            await wait;
            Check(active.Relics.OfType<MawBank>().Single().HasItemBeenBought, "native transition preserves purchase hook state");
            var saved = active.ToSerializable();
            var writer = new PacketWriter(); writer.Write(saved);
            var reader = new PacketReader(); reader.Reset(writer.Buffer.Take(writer.BytePosition).ToArray());
            var decodedSave = reader.Read<MegaCrit.Sts2.Core.Saves.Runs.SerializablePlayer>();
            Check(decodedSave.Gold == active.Gold && decodedSave.Deck.Count == active.Deck.Cards.Count, "native saved-player packet roundtrip");
            var saveBytes = Convert.ToBase64String(writer.Buffer.Take(writer.BytePosition).ToArray());
            Publish(_role + "-saved-player", saveBytes);
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-saved-player" : "host-saved-player")), "saved player comparison");
            Check(saveBytes == await ReadPublished(host ? "client-saved-player" : "host-saved-player"), "full saved player bytes agree after transition");
            if (diskResume)
            {
                RunManager.Instance.GenerateRooms();
                var map = new MockCraftedActMap(3, 3, new MapPoint(0, 0), new MapPoint(2, 2));
                map.Put(1, 1, MapPointType.Shop);
                run.Map = map;
                run.AddVisitedMapCoord(new MapCoord(1, 1));
            }
            var runSave = RunManager.Instance.ToSave(null);
            var runWriter = new PacketWriter(); runWriter.Write(runSave);
            var runReader = new PacketReader(); runReader.Reset(runWriter.Buffer.Take(runWriter.BytePosition).ToArray());
            var decodedRun = runReader.Read<SerializableRun>();
            var restoredRun = RunState.FromSerializable(decodedRun);
            var restoredPlayer = restoredRun.GetPlayer(active.NetId);
            Check(Snapshot(restoredPlayer) == Snapshot(active), "full run save restores acquired items/gold/HP");
            Check(restoredPlayer.Relics.OfType<MawBank>().Single().HasItemBeenBought, "full run save restores purchase hook state");
            Check(JsonSerializer.Serialize(restoredPlayer.PlayerRng.ToSerializable(), new JsonSerializerOptions { IncludeFields = true }) ==
                JsonSerializer.Serialize(active.PlayerRng.ToSerializable(), new JsonSerializerOptions { IncludeFields = true }), "full run save restores player RNG");
            if (diskResume)
            {
                merchant.Dispose(); sync.Dispose(); choices.Dispose(); rewards.Dispose();
                stateSync.Dispose(); lobby.Dispose();
                run = await ResumeFromDisk(runSave, active.NetId, isBuyer);
                active = run.GetPlayer(active.NetId);
                buffer = RunManager.Instance.RunLocationTargetedBuffer;
                lobby = RunManager.Instance.RunLobby;
            }
            // Build actual next-combat player state and card database. This covers
            // shuffled deck creation and the game's own checksum, not a full turn loop.
            var combat = new CombatState(combatRound ? ModelDb.Encounter<ToadpolesWeak>().ToMutable() : null, run);
            foreach (var player in run.Players) combat.AddPlayer(player);
            if (combatRound)
            {
                combat.Encounter.GenerateMonstersWithSlots(run);
                foreach (var (monster, slot) in combat.Encounter.MonstersWithSlots)
                    combat.AddCreature(combat.CreateCreature(monster, CombatSide.Enemy, slot));
            }
            CombatManager.Instance.SetUpCombat(combat);
            var checksum = NetFullCombatState.FromRun(run, null);
            var combatWriter = new PacketWriter(); combatWriter.Write(checksum);
            foreach (var player in run.Players)
            {
                Check(player.PlayerCombatState.DrawPile.Cards.Count == player.Deck.Cards.Count, "next combat contains full acquired deck");
                combatWriter.Write(NetFullCombatState.CombatPileState.From(player.PlayerCombatState.DrawPile));
            }
            var combatBytes = Convert.ToBase64String(combatWriter.Buffer.Take(combatWriter.BytePosition).ToArray());
            Publish(_role + "-combat-checksum", combatBytes);
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-combat-checksum" : "host-combat-checksum")), "next combat comparison");
            Check(combatBytes == await ReadPublished(host ? "client-combat-checksum" : "host-combat-checksum"), "native next combat checksum and complete draw piles agree");
            if (combatRound) await PlayCombatRound(run, combat, buffer);
            if (rejoin) await Rejoin(run, active, version, port, lobby, false);
            lobby.Dispose();
            Publish(_role + "-done", "ready");
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-done" : "host-done")), "completion barrier");
            Write(true, null);
        }
        catch (Exception ex) { GD.PrintErr(ex); Write(false, ex.ToString()); }
    }
    private sealed class LobbyListener : IRunLobbyListener
    {
        public ClientRejoinResponseMessage GetRejoinMessage() => RunManager.Instance.GetRejoinMessage();
        public void LocalPlayerDisconnected(NetErrorInfo info) { }
        public void RunAbandoned() { }
    }
    private sealed class LoadListener : ILoadRunLobbyListener
    {
        public void PlayerConnected(LoadRunLobbyPlayer player) { }
        public void RemotePlayerDisconnected(ulong playerId) { }
        public Task<bool> ShouldAllowRunToBegin() => Task.FromResult(true);
        public void BeginRun() { }
        public void PlayerReadyChanged(ulong playerId) { }
        public void LocalPlayerDisconnected(NetErrorInfo info) { }
    }
    private async Task<RunState> ResumeFromDisk(SerializableRun save, ulong buyerId, bool isBuyer)
    {
        string saveRoot = "user://resume-" + Path.GetFileName(Path.GetDirectoryName(_dir)) + "/" + Path.GetFileName(_dir) + "/" + _role;
        var store = new GodotFileIo(saveRoot);
        var saves = new RunSaveManager(1, store, new MigrationManager(store), true);
        await saves.SaveRun(save, true);
        string relativePath = RunSaveManager.GetRunSavePath(1, RunSaveManager.multiplayerRunSaveFileName);
        string absolutePath = ProjectSettings.GlobalizePath(store.GetFullPath(relativePath));
        Check(File.Exists(absolutePath) && new System.IO.FileInfo(absolutePath).Length > 0, "native multiplayer save exists on isolated disk");
        var loaded = new RunSaveManager(1, new GodotFileIo(saveRoot), new MigrationManager(new GodotFileIo(saveRoot)), true).LoadMultiplayerRunSave();
        Check(loaded.Status == ReadSaveStatus.Success, "native save reader loads disk JSON without repair or data loss");
        File.Copy(absolutePath, Path.Combine(_dir, _role + "-native-resume.save"), true);
        var restored = RunState.FromSerializable(loaded.SaveData);
        var before = RunManager.Instance.DebugOnlyGetState();
        foreach (var player in before.Players)
            Check(PlayerBytes(restored.GetPlayer(player.NetId)) == PlayerBytes(player), "disk reload preserves complete player state including RNG and relic fields");
        var isolatedSaveManager = new SaveManager(store, true);
        SaveManager.MockInstanceForTesting(isolatedSaveManager);
        isolatedSaveManager.InitProfileId(1);
        isolatedSaveManager.InitProgressData();
        isolatedSaveManager.InitSettingsDataForTest();
        var loadLobby = new LoadRunLobby(_net, new LoadListener(), loaded.SaveData);
        foreach (var player in restored.Players) loadLobby.Players.Add(new LoadRunLobbyPlayer { id = player.NetId, isReady = true });
        loadLobby.CleanUp(false);
        Set(RunManager.Instance, "State", null);
        await RunManager.Instance.SetUpSavedMultiplayer(restored, loadLobby);
        RunManager.Instance.Launch();
        await RunManager.Instance.GenerateMap();
        Check(restored.Map.GetPoint(new MapCoord(1, 1)).PointType == MapPointType.Shop, "saved map restored through native resume initialization");
        restored.PushRoom(new MerchantRoom());
        RunManager.Instance.RunLocationTargetedBuffer.OnLocationChanged(restored.RunLocation);
        var merchant = RunManager.Instance.MerchantSynchronizer;
        merchant.OnMerchantEntered();
        var buyer = restored.GetPlayer(buyerId);
        var inventory = merchant.GetInventoryFor(buyer);
        Publish(_role + "-resume-ready", "ready");
        await ReadPublished(_role == "host" ? "client-resume-ready" : "host-resume-ready");
        if (isBuyer)
        {
            var oldCard = inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry;
            ModCall("BlacklistStore", "AddCard", oldCard);
            Check((bool)ModCall("InventoryFilter", "TryApply", inventory), "restored run filters a new shop");
            Check(oldCard != inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry, "restored shop replaces newly banned card");
            int gold = buyer.Gold, cards = buyer.Deck.Cards.Count, cost = inventory.CharacterCardEntries[0].Cost;
            Check(await merchant.PurchaseLocalEntry(inventory.CharacterCardEntries[0]), "native resumed run purchases filtered card");
            Check(buyer.Gold == gold - cost && buyer.Deck.Cards.Count == cards + 1, "resumed purchase charges and delivers exactly once");
            Publish("resume-purchase", Snapshot(buyer));
            Check(await ReadPublished("resume-received") == Snapshot(buyer), "peer receives resumed purchase once");
        }
        else
        {
            var expected = await ReadPublished("resume-purchase");
            await Until(() => Snapshot(buyer) == expected, "receive resumed purchase");
            Check(Snapshot(buyer) == expected, "peer applies resumed native purchase");
            Publish("resume-received", Snapshot(buyer));
        }
        merchant.OnMerchantExited();
        Publish(_role + "-resume-sync-ready", "ready");
        await ReadPublished(_role == "host" ? "client-resume-sync-ready" : "host-resume-sync-ready");
        var stateSync = RunManager.Instance.CombatStateSynchronizer;
        stateSync.StartSync();
        var wait = stateSync.WaitForSync();
        await Until(() => wait.IsCompleted, "post-resume map transition sync");
        await wait;
        Publish(_role + "-resume-player", PlayerBytes(buyer));
        Check(PlayerBytes(buyer) == await ReadPublished(_role == "host" ? "client-resume-player" : "host-resume-player"), "complete player state agrees after resumed purchase and transition");
        _resumed = true;
        return restored;
    }
    private void PublishHistoryText(RunState run, PlayerMapPointHistoryEntry history)
    {
        using var tip = new NMapPointHistoryHoverTip();
        var rewardContainer = new Control(); tip.AddChild(rewardContainer);
        var skippedContainer = new Control(); tip.AddChild(skippedContainer);
        var action = new RichTextLabel(); tip.AddChild(action);
        var rewardRows = new List<RichTextLabel> { new(), new() };
        var skippedRows = new List<RichTextLabel> { new(), new() };
        foreach (var row in rewardRows) rewardContainer.AddChild(row);
        foreach (var row in skippedRows) skippedContainer.AddChild(row);
        var type = typeof(NMapPointHistoryHoverTip);
        foreach (var pair in new Dictionary<string, object> {
            ["_entry"] = run.CurrentMapPointHistoryEntry, ["_gameMode"] = run.GameMode,
            ["_rewardStatsContainer"] = rewardContainer, ["_skippedStatsContainer"] = skippedContainer,
            ["_rewardRows"] = rewardRows, ["_skippedRows"] = skippedRows, ["_actionStats"] = action })
            type.GetField(pair.Key, Flags).SetValue(tip, pair.Value);
        type.GetMethod("PopulateRewardAndSkippedEntries", Flags).Invoke(tip, new object[] { history });
        type.GetMethod("PopulateActionStats", Flags).Invoke(tip, new object[] { history });
        Publish(_role + "-history-ui.json", JsonSerializer.Serialize(new {
            obtained = rewardRows.Select(r => r.Text), skipped = skippedRows.Select(r => r.Text), actions = action.Text }));
        Check(rewardRows.Any(r => r.Text.Length > 0) && skippedRows.Any(r => r.Text.Length > 0), "native history formatter displays obtained and skipped lists");
        tip.Free();
    }
    private sealed class LobbyScope(RunLobby value) : IDisposable
    {
        public RunLobby Value => value;
        public void Dispose() => value.Dispose();
    }
    private static string PlayerBytes(Player player)
    {
        var writer = new PacketWriter(); writer.Write(player.ToSerializable());
        return Convert.ToBase64String(writer.Buffer.Take(writer.BytePosition).ToArray());
    }
    private async Task PlayCombatRound(RunState run, CombatState combat, RunLocationTargetedMessageBuffer buffer)
    {
        var queues = _resumed ? RunManager.Instance.ActionQueueSet : new ActionQueueSet(run.Players);
        var executor = _resumed ? RunManager.Instance.ActionExecutor : new ActionExecutor(queues);
        var actions = _resumed ? RunManager.Instance.ActionQueueSynchronizer : new ActionQueueSynchronizer(run, queues, buffer, _net);
        using var tracker = _resumed ? RunManager.Instance.ChecksumTracker : new ChecksumTracker(_net, run);
        tracker.IsEnabled = true;
        executor.Unpause();
        var checksums = new List<string>();
        tracker.ChecksumGenerated += (data, context, _) => checksums.Add(data.id + ":" + data.checksum + ":" + context);
        int receivedChecksums = 0;
        MessageHandlerDelegate<ChecksumDataMessage> observeChecksum = (_, _) => receivedChecksums++;
        if (_role == "host") _net.RegisterMessageHandler(observeChecksum);
        bool diverged = false;
        tracker.StateDiverged += (_, _) => diverged = true;
        Set(RunManager.Instance, "ActionQueueSet", queues);
        Set(RunManager.Instance, "ActionExecutor", executor);
        Set(RunManager.Instance, "ActionQueueSynchronizer", actions);
        Set(RunManager.Instance, "ChecksumTracker", tracker);
        run.PushRoom(new CombatRoom(combat));
        Publish(_role + "-combat-ready", "ready");
        await ReadPublished(_role == "host" ? "client-combat-ready" : "host-combat-ready");
        CombatManager.Instance.AfterCombatRoomLoaded();
        await Until(() => combat.Players.All(p => p.PlayerCombatState.Phase == PlayerTurnPhase.Play), "first player turn starts");
        Check(CombatManager.Instance.IsInProgress && combat.RoundNumber == 1, "native combat turn loop started");
        // Submit actual card actions in player order so every peer observes the
        // same completed actions before either player requests the end of turn.
        int played = 0;
        executor.AfterActionExecuted += action => { if (action is PlayCardAction) played++; };
        for (int slot = 0; slot < run.Players.Count; slot++)
        {
            var actor = run.Players[slot];
            if (actor.NetId == _net.NetId)
            {
                var target = combat.Enemies.First(e => e.IsAlive);
                var card = actor.PlayerCombatState.Hand.Cards.First(c => c.CanPlayTargeting(target));
                actions.RequestEnqueue(new PlayCardAction(card, target));
            }
            await Until(() => played > slot && !executor.IsRunning, "native card action slot " + slot);
        }
        Check(played == run.Players.Count, "both players execute a networked card play");
        actions.RequestEnqueue(new EndPlayerTurnAction(run.GetPlayer(_net.NetId), 1));
        await Until(() => combat.RoundNumber >= 2 && combat.Players.All(p => p.PlayerCombatState.Phase == PlayerTurnPhase.Play), "native enemy turn and second player turn");
        var state = NetFullCombatState.FromRun(run, null);
        var writer = new PacketWriter(); writer.Write(state);
        var bytes = Convert.ToBase64String(writer.Buffer.Take(writer.BytePosition).ToArray());
        Publish(_role + "-round-two", bytes);
        await Until(() => File.Exists(Path.Combine(_dir, _role == "host" ? "client-round-two" : "host-round-two")), "second turn checksum comparison");
        Check(bytes == await ReadPublished(_role == "host" ? "client-round-two" : "host-round-two"), "full native combat state agrees after enemy turn");
        var checkpointBytes = JsonSerializer.Serialize(checksums);
        Publish(_role + "-round-checkpoints", checkpointBytes);
        Check(checkpointBytes == await ReadPublished(_role == "host" ? "client-round-checkpoints" : "host-round-checkpoints"),
            "every native checksum checkpoint agrees throughout card plays and turn changes");
        if (_role == "host")
        {
            await Until(() => receivedChecksums >= checksums.Count, "host receives all native combat checksums");
            Check(receivedChecksums == checksums.Count, "host processes every client checksum before tracker disposal");
            Publish("host-checksums-drained", "ready");
            _net.UnregisterMessageHandler(observeChecksum);
        }
        else await ReadPublished("host-checksums-drained");
        Check(!diverged && tracker.NextId >= 2, "native checksum tracker finds no divergence over two turn starts");
        CombatManager.Instance.Reset(graceful: true);
        actions.Dispose();
    }
    private async Task Rejoin(RunState run, Player active, PeerVersionInfo version, ushort port, RunLobby lobby, bool inShop)
    {
        var before = PlayerBytes(active);
        var beforeSnapshot = Snapshot(active);
        Publish(_role + "-rejoin-ready", "ready");
        await Until(() => File.Exists(Path.Combine(_dir, _role == "host" ? "client-rejoin-ready" : "host-rejoin-ready")), "rejoin readiness");
        if (_role == "host")
        {
            await Until(() => !lobby.PlayerIds.Contains(2UL), "native lobby observes client disconnect");
            Check(((NetHostGameService)_net).ConnectedPeers.Count == 0, "client really disconnected");
            Publish("host-observed-disconnect", "ready");
            await Until(() => lobby.PlayerIds.Contains(2UL), "native lobby accepts client rejoin");
            Publish("host-rejoin-player", PlayerBytes(active));
            await Until(() => File.Exists(Path.Combine(_dir, "client-rejoin-result.json")), "client rejoin restoration");
            Check(before == PlayerBytes(active), "rejoin does not mutate host player state");
            Publish("host-rejoin-done", "ready");
        }
        else
        {
            _net.Disconnect(NetError.Quit);
            await Until(() => File.Exists(Path.Combine(_dir, "host-observed-disconnect")), "host disconnect observation");
            var client = new NetClientGameService(version); _net = client;
            Set(RunManager.Instance, "NetService", client);
            var transport = new ENetClient(client); client.Initialize(transport, PlatformType.None);
            ClientRejoinResponseMessage? response = null;
            InitialGameInfoMessage? initial = null;
            client.RegisterMessageHandler<InitialGameInfoMessage>((message, sender) => initial = message);
            client.RegisterMessageHandler<ClientRejoinResponseMessage>((message, sender) => response = message);
            Check(await transport.ConnectToHost(2, "127.0.0.1", port) == null, "rejoin ENet reconnect");
            await Until(() => client.IsConnected, "rejoin version handshake");
            await Until(() => initial.HasValue, "native initial run information");
            Check(initial.Value.sessionState == RunSessionState.Running && initial.Value.connectionFailureReason == null,
                "host identifies an existing player in the running session");
            client.SendMessage(default(ClientRejoinRequestMessage));
            await Until(() => response.HasValue, "native ClientRejoinResponseMessage");
            var restored = RunState.FromSerializable(response.Value.serializableRun).GetPlayer(active.NetId);
            Check(beforeSnapshot == Snapshot(restored), "rejoin preserves purchased deck/items/gold/HP");
            await Until(() => File.Exists(Path.Combine(_dir, "host-rejoin-player")), "host state for rejoin comparison");
            Check(PlayerBytes(restored) == await ReadPublished("host-rejoin-player"), "rejoined player fully agrees with host state");
            // A diagnostic rather than a successful-preservation assertion: in-shop
            // rejoin can lose purchase-only fields on a client-installed run.
            bool ownerStatePreserved = before == PlayerBytes(restored);
            if (!inShop) Check(ownerStatePreserved, "post-transition rejoin preserves complete owner state");
            Publish("client-rejoin-result.json", JsonSerializer.Serialize(new { inShop, ownerStatePreserved,
                ownsPlayer = active.NetId == client.NetId,
                bankBefore = active.Relics.OfType<MawBank>().Single().HasItemBeenBought,
                bankRestored = restored.Relics.OfType<MawBank>().Single().HasItemBeenBought,
                coreStatePreserved = beforeSnapshot == Snapshot(restored) }));
            await Until(() => File.Exists(Path.Combine(_dir, "host-rejoin-done")), "host rejoin completion");
        }
    }
    private void Write(bool pass, string error)
    {
        Publish(_role + "-result.json", JsonSerializer.Serialize(new { pass, role = _role, modLoaded = _mod != null,
            implementation = _mod?.Location, assertions = _assertions, transport = "native ENet loopback", error }, new JsonSerializerOptions { WriteIndented = true }));
        GetTree().Quit(pass ? 0 : 1);
    }
}
