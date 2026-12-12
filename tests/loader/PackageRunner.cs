using Godot;
using HarmonyLib;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;
using Environment = System.Environment;
using File = System.IO.File;
using Path = System.IO.Path;

public partial class PackageRunner : Node
{
    private int _assertions;
    private Assembly _impl;
    private string _expected;
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private void Check(bool condition, string description) { _assertions++; if (!condition) throw new Exception(description); }
    private Type ModType(string name) => _impl.GetType("MerchantBlacklist." + name, true);
    private object Call(string name, string method, params object[] args) => ModType(name).GetMethod(method, Flags).Invoke(null, args);
    private static object Read(object target, string field) => target.GetType().GetField(field, Flags).GetValue(target);
    private async Task Frame() => await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    public override async void _Ready()
    {
        try
        {
            TestMode.IsOn = true;
            typeof(ModManager).GetProperty("State").SetValue(null, ModManagerState.Initialized);
            var init = typeof(ModelDb).GetMethods().Single(m => m.Name == "Init");
            init.Invoke(null, init.GetParameters().Length == 0 ? Array.Empty<object>() : new object[] {
                typeof(AbstractModel).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(AbstractModel))).ToArray() });
            SaveManager.Instance.InitProfileId(1); SaveManager.Instance.InitProgressData();
            Check(ProjectSettings.LoadResourcePack(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_GAME_PACK"), false), "game resource pack");
            Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(typeof(ModelDb).Assembly);
            SaveManager.Instance.InitSettingsDataForTest();
            SaveManager.Instance.SettingsSave.Language = "eng";
            MegaCrit.Sts2.Core.Localization.LocManager.Initialize();

            var package = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_TEST_PACKAGE");
            _expected = Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_EXPECTED_VERSION");
            var context = AssemblyLoadContext.GetLoadContext(typeof(PackageRunner).Assembly);
            Check(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name.StartsWith("MerchantBlacklist.Impl")), "implementation not preloaded by test harness");
            var loader = context.LoadFromAssemblyPath(Path.Combine(package, "MerchantBlacklist.dll"));
            var entry = loader.GetTypes().Single(t => t.GetCustomAttribute<ModInitializerAttribute>() != null);
            var initialize = entry.GetMethod(entry.GetCustomAttribute<ModInitializerAttribute>().initializerMethod);
            initialize.Invoke(null, null);
            _impl = context.Assemblies.Single(a => a.GetName().Name == "MerchantBlacklist.Impl");
            Check(Environment.GetEnvironmentVariable("AMS_LOADER_SELECTED_VERSION") == _expected, "expected compatible version chosen");
            Check(Path.GetFullPath(_impl.Location) == Path.Combine(package, "bin", _expected, "MerchantBlacklist.Impl.dll"), "implementation came from selected package directory");
            for (int i = 0; i < 5; i++) await Frame();
            Check((bool)ModType("MerchantBlacklistMod").GetField("_initialized", Flags).GetValue(null), "deferred initialization ran without test-side EnsureInitialized");
            var inputs = GetTree().Root.GetChildren().Where(n => n.Name == "MerchantBlacklistInput").ToArray();
            Check(inputs.Length == 1 && inputs[0].IsNodeReady(), "one ready input node");
            Check(inputs[0].HasMethod("_Process"), "Godot registered managed input callback");
            inputs[0].Call("_Process", 0.0);
            initialize.Invoke(null, null); Call("MerchantBlacklistMod", "Initialize");
            for (int i = 0; i < 3; i++) await Frame();
            Check(GetTree().Root.GetChildren().Count(n => n.Name == "MerchantBlacklistInput") == 1, "repeat initialization keeps one input node");
            var patch = Harmony.GetPatchInfo(typeof(MerchantInventory).GetMethod("CreateForNormalMerchant"));
            Check(patch.Postfixes.Count(p => p.PatchMethod.DeclaringType.Assembly == _impl) == 1, "one creation patch after repeated entry");

            var player = Player.CreateForNewRun<Ironclad>(UnlockState.all, 11);
            var run = RunState.CreateForTest(new[] { player }, seed: "BLACKLIST-PACKAGE");
            player.PopulateRelicGrabBagIfNecessary(run.Rng.UpFront); player.Gold = 5000; LocalContext.NetId = 11;
            typeof(RunManager).GetProperty("State", Flags).SetValue(RunManager.Instance, run);
            var ascension = typeof(MegaCrit.Sts2.Core.Entities.Ascension.AscensionManager);
            var old = ascension.GetConstructor(new[] { typeof(int) });
            typeof(RunManager).GetProperty("AscensionManager", Flags).SetValue(RunManager.Instance, old != null ? old.Invoke(new object[] { 0 }) : Activator.CreateInstance(ascension, run.GameMode, 0));
            run.PushRoom(new MerchantRoom());
            var inventory = MerchantInventory.CreateForNormalMerchant(player);
            string relic = inventory.RelicEntries[0].Model.Id.Entry, potion = inventory.PotionEntries[0].Model.Id.Entry, card = inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry;
            Call("Core.BlacklistStore", "AddRelic", relic); Call("Core.BlacklistStore", "AddPotion", potion); Call("Core.BlacklistStore", "AddCard", card);
            Check((bool)Call("Core.InventoryFilter", "TryApply", inventory), "packaged filter changes real inventory");
            Check(inventory.RelicEntries[0].Model.Id.Entry != relic, "packaged relic filtering");
            Check(inventory.PotionEntries[0].Model.Id.Entry != potion, "packaged potion filtering");
            Check(inventory.CharacterCardEntries[0].CreationResult.Card.Id.Entry != card, "packaged card filtering");

            var atlasType = typeof(ModelDb).Assembly.GetType("MegaCrit.Sts2.Core.Assets.AtlasResourceLoader");
            using var atlas = atlasType == null ? null : (ResourceFormatLoader)Activator.CreateInstance(atlasType);
            if (atlas != null) ResourceLoader.AddResourceFormatLoader(atlas, true);
            var panel = (CanvasLayer)Call("UI.BlacklistPanel", "EnsureCreated");
            Call("UI.BlacklistPanel", "ShowPanel");
            await ToSignal(GetTree().CreateTimer(2), SceneTreeTimer.SignalName.Timeout);
            Check(panel.IsNodeReady() && ((Control)Read(panel, "_window")).Visible, "deferred Godot panel open callback");
            Check((int)Read(panel, "_attachedCells") > 0, "asynchronous panel contents populated");
            var tab = panel.GetType().GetNestedType("Tab", BindingFlags.NonPublic);
            panel.GetType().GetMethod("_SwitchTab", Flags).Invoke(panel, new[] { Enum.Parse(tab, "Cards") });
            await ToSignal(GetTree().CreateTimer(1), SceneTreeTimer.SignalName.Timeout);
            var rows = (System.Collections.IDictionary)Read(panel, "_assigned");
            Check(rows.Count > 0, "card tab callbacks populate virtual rows");
            LayerRegression(panel, relic, potion, card);
            ShotRegression(panel);
            Call("UI.BlacklistPanel", "HidePanel"); await Frame(); await Frame();
            Check(!((Control)Read(panel, "_window")).Visible, "deferred panel close callback");
            if (atlas != null) ResourceLoader.RemoveResourceFormatLoader(atlas);
            Write(true, null);
        }
        catch (Exception ex) { GD.PrintErr(ex); Write(false, ex.ToString()); }
    }
    private void Write(bool pass, string error)
    {
        var report = new { pass, assertions = _assertions, expected = _expected, implementation = _impl?.Location, error };
        File.WriteAllText(Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_TEST_REPORT"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        GetTree().Quit(pass ? 0 : 1);
    }
}
