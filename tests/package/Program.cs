using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

string package = Path.GetFullPath(args[0]);
string sdk = Path.GetFullPath(args[1]);
string fallback = Path.GetFullPath(args[2]);
string expected = args[3];
int assertions = 0;
void Check(bool condition, string message)
{
    assertions++;
    if (!condition) throw new Exception(message);
}
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    foreach (string directory in new[] { sdk, fallback })
    {
        string path = Path.Combine(directory, name.Name + ".dll");
        if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
    }
    return null;
};
using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "mod_manifest.json")));
string version = manifest.RootElement.GetProperty("version").GetString()!;
Check(manifest.RootElement.GetProperty("min_game_version").GetString() == "0.107.1", "minimum version");
Check(!manifest.RootElement.GetProperty("affects_gameplay").GetBoolean(), "single-install handshake");
var loader = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(package, "MerchantBlacklist.dll"));
Check(loader.GetName().Version == Version.Parse(version + ".0"), "loader version matches manifest");
var entry = loader.GetTypes().Single(t => t.GetCustomAttributesData().Any(a => a.AttributeType.FullName == "MegaCrit.Sts2.Core.Modding.ModInitializerAttribute"));
var attribute = entry.GetCustomAttributesData().Single(a => a.AttributeType.Name == "ModInitializerAttribute");
string method = (string)attribute.ConstructorArguments[0].Value!;
Environment.SetEnvironmentVariable("AMS_LOADER_DRYRUN", "1");
entry.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
var impl = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "MerchantBlacklist.Impl");
if (expected == "none")
{
    Check(impl == null, "unsupported old game must not load implementation");
}
else
{
    Check(impl != null, "implementation loaded");
    Check(Environment.GetEnvironmentVariable("AMS_LOADER_SELECTED_VERSION") == expected, "selected version");
    Check(Path.GetFullPath(impl!.Location) == Path.Combine(package, "bin", expected, "MerchantBlacklist.Impl.dll"), "loaded expected path");
    Check(impl.GetName().Version == Version.Parse(version + ".0"), "implementation version matches manifest");
    Check(impl.GetType("MerchantBlacklist.MerchantBlacklistMod", true)!.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static) != null, "implementation public initializer");
    var metadata = impl.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
    string providerName = metadata.Single(a => a.Key == "RitsuLib.ModSettingsInterop.ProviderType").Value!;
    var provider = impl.GetType(providerName, true)!;
    foreach (string name in new[] { "CreateRitsuLibSettingsSchema", "GetRitsuLibSettingValue", "SetRitsuLibSettingValue", "SaveRitsuLibSettings" })
        Check(provider.GetMethod(name, BindingFlags.Public | BindingFlags.Static) != null, "settings binding " + name);
    var schema = provider.GetMethod("CreateRitsuLibSettingsSchema")!.Invoke(null, null)!;
    Check((string)schema.GetType().GetProperty("modId")!.GetValue(schema)! == "MerchantBlacklist", "settings schema retains mod id");
    Check(metadata.Any(a => a.Key == "RitsuLib.ModSettingsMirror.Mod.MerchantBlacklist.DisableSources" && a.Value == "ModConfig"), "settings duplicate-source suppression");
    entry.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
    Check(AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "MerchantBlacklist.Impl") == 1, "idempotent loader");
}
Console.WriteLine(JsonSerializer.Serialize(new { pass = true, assertions, expected, version, sdk }));
