using Godot;
using System.Reflection;

public partial class PackageRunner
{
    private void ShotRegression(CanvasLayer panel)
    {
        const string store = "Core.BlacklistStore";
        void Select(string layer) => ModType(store).GetProperty("ActiveCategory", Flags).SetValue(null, layer);
        string[] Cards() => ((IEnumerable<string>)Call(store, "SnapshotCards")).OrderBy(id => id).ToArray();
        string path = (string)Call(store, "GetSettingsPath");
        const string source = """
            {"schema_version":4,"global":{"cards":["RAPID_SHOT","CARD.RAPID_SHOT","TWIN_SHOT","MOD.RAPID_SHOT"]},
             "perCharacter":{"IRONCLAD":{"cards":["CARD.TWIN_SHOT","RAPID_SHOT","UNKNOWN"]},"SILENT":{"cards":["TWIN_SHOT"]}}}
            """;
        System.IO.File.WriteAllText(path, source);
        Call(store, "LoadFromDisk");
        Check(System.IO.File.ReadAllText(path) == source, "loading a previous configuration never overwrites it");
        var id = System.Environment.GetEnvironmentVariable("MERCHANTBLACKLIST_EXPECTED_SHOT");
        Select("GLOBAL");
        if (string.IsNullOrEmpty(id))
        {
            Check(Cards().Length == 4, "games without either card retain every unknown ID");
            Call(store, "SaveToDisk"); Call(store, "LoadFromDisk");
            Select("IRONCLAD");
            Check(Cards().SequenceEqual(new[] { "CARD.TWIN_SHOT", "RAPID_SHOT", "UNKNOWN" }), "old games preserve unknown character cards");
            return;
        }

        var alias = id == "TWIN_SHOT" ? "RAPID_SHOT" : "TWIN_SHOT";
        Check(MegaCrit.Sts2.Core.Models.ModelDb.AllCards.Any(c => c.Id.Entry == id), "expected shot exists in game models");
        Check(Cards().SequenceEqual(new[] { "MOD.RAPID_SHOT", id }), "global aliases coalesce without touching third party entries");
        Check(!(bool)Call(store, "AddCard", "CARD." + alias), "equivalent quick ban is idempotent");
        Select("IRONCLAD");
        Check(Cards().SequenceEqual(new[] { id, "UNKNOWN" }), "character aliases coalesce independently");
        Check((bool)Call(store, "IsCardBannedInActive", alias), "editor resolves the alternate spelling");
        Select("GLOBAL");
        Check(!(bool)Call(store, "ToggleCard", alias), "toggling alias removes current global ID");
        Check((bool)Call(store, "IsCardBanned", id), "current character still filters the renamed card");
        Select("SILENT");
        Check((bool)Call(store, "IsCardBannedForActive", "CARD." + alias), "selected character resolves full alias");
        Call(store, "SetCards", (object)new[] { id, "CARD." + alias, "THIRD_PARTY" });
        Check(Cards().SequenceEqual(new[] { id, "THIRD_PARTY" }.OrderBy(value => value)), "batch update deduplicates aliases");
        object Panel(string method, params object[] args) => panel.GetType().GetMethod(method, Flags).Invoke(panel, args);
        Panel("_SwitchTab", Enum.Parse(panel.GetType().GetNestedType("Tab", BindingFlags.NonPublic), "Cards"));
        Panel("_OnClearPressed");
        ((Action)Read(panel, "_confirmAction"))();
        Check(Cards().Length == 0, "clear migrated layer");
        Panel("_UndoLast");
        Call(store, "LoadFromDisk");
        Check(Cards().Contains(id) && Cards().Contains("THIRD_PARTY") && Cards().Length == 2, "undo and reload restore canonical and unknown entries");
        Select("GLOBAL");
        Check(Cards().SequenceEqual(new[] { "MOD.RAPID_SHOT" }), "character undo leaves global state alone");
        System.IO.File.WriteAllText(path, """{"schema_version":2,"blacklisted_cards":["RAPID_SHOT","TWIN_SHOT"]}""");
        Call(store, "LoadFromDisk");
        Check(Cards().SequenceEqual(new[] { id }), "flat configuration migration");
    }

    private void LayerRegression(CanvasLayer panel, string relic, string potion, string card)
    {
        var store = ModType("Core.BlacklistStore");
        void Layer(string value) => store.GetProperty("ActiveCategory", Flags).SetValue(null, value);
        string[] Snapshot(string plural) => ((System.Collections.IEnumerable)Call("Core.BlacklistStore", "Snapshot" + plural)).Cast<string>().OrderBy(x => x).ToArray();
        var kindType = panel.GetType().GetNestedType("Kind", BindingFlags.NonPublic);
        var tabType = panel.GetType().GetNestedType("Tab", BindingFlags.NonPublic);
        object Panel(string method, params object[] args) => panel.GetType().GetMethod(method, Flags).Invoke(panel, args);
        foreach (var (singular, plural, id) in new[] { ("Relic", "Relics", relic), ("Potion", "Potions", potion), ("Card", "Cards", card) })
        {
            foreach (var layer in new[] { "GLOBAL", "IRONCLAD", "SILENT" }) { Layer(layer); Call("Core.BlacklistStore", "Clear" + plural); }
            var kind = Enum.Parse(kindType, singular);
            Layer("GLOBAL"); Call("Core.BlacklistStore", "Add" + singular, id);
            Layer("IRONCLAD"); Call("Core.BlacklistStore", "Add" + singular, "RUNTIME_ONLY_" + singular);
            Layer("SILENT");
            Check(!(bool)Panel("_OwnBanned", kind, id), singular + " inherited global ban is not owned by selected layer");
            Check((bool)Panel("_ActiveBanned", kind, id) && (bool)Panel("_IsInherited", kind, id), singular + " global inheritance displayed");
            Check(!(bool)Panel("_ActiveBanned", kind, "RUNTIME_ONLY_" + singular), singular + " panel does not read running character instead of selected character");
            Check((bool)Call("Core.BlacklistStore", "Is" + singular + "Banned", "RUNTIME_ONLY_" + singular), singular + " runtime filtering still uses running character");
            Call("Core.BlacklistStore", "Add" + singular, "SELECTED_ONLY_" + singular);
            Check((bool)Panel("_ActiveBanned", kind, "SELECTED_ONLY_" + singular), singular + " panel displays selected character own ban");
            Check(!(bool)Call("Core.BlacklistStore", "Is" + singular + "Banned", "SELECTED_ONLY_" + singular), singular + " editing another character does not affect runtime filtering");
            Panel("_ToggleBan", kind, id);
            Check(!Snapshot(plural).Contains(id), singular + " clicking inherited ban does not create character ban");
            Panel("_Bulk", kind, false);
            Check(!Snapshot(plural).Contains(id), singular + " bulk allow does not create inherited character ban");
            Panel("_Bulk", kind, true);
            Check(!Snapshot(plural).Contains(id), singular + " bulk ban leaves inherited entries read-only");
            Call("Core.BlacklistStore", "Clear" + plural);
            Call("Core.BlacklistStore", "Add" + singular, "SELECTED_ONLY_" + singular);
            Call("Core.BlacklistStore", "Add" + singular, id);
            Call("Core.BlacklistStore", "Add" + singular, "ABSENT_MOD_" + singular);
            var expected = Snapshot(plural);
            Panel("_SwitchTab", Enum.Parse(tabType, plural));
            Panel("_OnClearPressed");
            ((Action)Read(panel, "_confirmAction"))();
            Check(Snapshot(plural).Length == 0, singular + " clear removes complete selected set");
            Layer("IRONCLAD"); Panel("_UndoLast");
            Check((string)store.GetProperty("ActiveCategory", Flags).GetValue(null) == "IRONCLAD", singular + " undo preserves browsing selection");
            Layer("SILENT");
            Check(Snapshot(plural).SequenceEqual(expected), singular + " undo restores overlapping global and unknown mod IDs");
            Layer("GLOBAL"); Check(Snapshot(plural).SequenceEqual(new[] { id }), singular + " character clear and undo never mutate global layer");
            foreach (var layer in new[] { "GLOBAL", "IRONCLAD", "SILENT" }) { Layer(layer); Call("Core.BlacklistStore", "Clear" + plural); }
        }
        Layer("GLOBAL");
    }
}
