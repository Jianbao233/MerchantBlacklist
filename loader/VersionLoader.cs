using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
#if !SELFTEST
using Godot;
using MegaCrit.Sts2.Core.Modding;
#endif

namespace ModVersionLoader;

/// <summary>
/// 版本启动器：让同一份 mod 包体在多个游戏版本上都能加载正确的实现。
///
/// 游戏只会加载 &lt;mod.path&gt;/&lt;manifest.id&gt;.dll，因此本启动器占据该位置，
/// 真正的实现放在 bin/&lt;版本目录&gt;/ 下，由本启动器按当前游戏版本挑选后加载。
/// 这样工坊条目只需要一份内容，不必按 Steam 分支绑定不同版本，
/// 也就不会出现「正式版收到 beta 包体」这类分发错位。
/// </summary>
#if !SELFTEST
[ModInitializer(nameof(Initialize))]
#endif
public static class VersionLoader
{
    private const string ImplAssemblySuffix = ".Impl";
    private const string EntryPointMethod = "Initialize";

    private static int _started;

    public static void Initialize()
    {
        if (System.Threading.Interlocked.Exchange(ref _started, 1) != 0)
            return;

        string modId = ResolveModId();
        string tag = $"[{modId}/Loader]";

        try
        {
            string modDir = ResolveModDirectory();
            Log($"{tag} mod dir: {modDir}");

            List<VersionDir> candidates = Discover(modDir);
            if (candidates.Count == 0)
            {
                LogError($"{tag} no implementation found under {Path.Combine(modDir, "bin")}; nothing to load.");
                return;
            }

            VersionDir? picked = Pick(candidates);
            if (picked == null)
            {
                LogError($"{tag} no usable implementation for game {Describe(GameVersion.Detect())}; " +
                         $"available: {string.Join(", ", candidates.Select(c => c.Name))}");
                return;
            }

            Log($"{tag} game {Describe(GameVersion.Detect())} -> {picked.Name} ({picked.ImplFileName})");

            // 把选择结果交给实现去记录：启动器自身的日志依赖 Godot 原生绑定，
            // 在游戏外调用会原生崩溃（try/catch 抓不住），而实现必定运行在游戏内。
            try
            {
                System.Environment.SetEnvironmentVariable(SelectedVersionEnvVar, picked.Name);
            }
            catch
            {
                // 环境变量只是日志辅助，失败不影响加载
            }

            Load(picked, tag);
        }
        catch (Exception ex)
        {
            LogError($"{tag} failed: {ex}");
        }
    }

    /// <summary>
    /// 启动器选中的版本目录名，通过环境变量传给实现，由实现打进游戏日志。
    /// 实现侧读取示例见 AutoModSubscriber 的 ModuleInit。
    /// </summary>
    internal const string SelectedVersionEnvVar = "AMS_LOADER_SELECTED_VERSION";

    // ---------------------------------------------------------------- discovery

    private sealed class VersionDir
    {
        public required string Name { get; init; }
        public Version? Version { get; init; }
        public required string Directory { get; init; }
        public required string ImplFileName { get; init; }
    }

    private static List<VersionDir> Discover(string modDir)
    {
        var result = new List<VersionDir>();
        string binDir = Path.Combine(modDir, "bin");
        if (!Directory.Exists(binDir))
            return result;

        foreach (string sub in Directory.GetDirectories(binDir))
        {
            string name = Path.GetFileName(sub);
            string? dll = Directory
                .EnumerateFiles(sub, "*.dll", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(f => f != null && f.EndsWith(ImplAssemblySuffix + ".dll", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (dll == null)
            {
                Log($"[Loader] skipping bin/{name}: no *{ImplAssemblySuffix}.dll");
                continue;
            }

            result.Add(new VersionDir
            {
                Name = name,
                Version = ParseFolderVersion(name),
                Directory = sub,
                ImplFileName = dll!,
            });
        }

        return result;
    }

    /// <summary>
    /// 目录名：“g” + 点分版本，如 g0.111.0 / g0.110.1。碰到第一个非版本字符即止，
    /// 因此 “g0.111.0-beta” 也能解析为 0.111.0。
    /// </summary>
    internal static Version? ParseFolderVersion(string folderName)
    {
        if (string.IsNullOrEmpty(folderName)) return null;
        if (folderName[0] != 'g' && folderName[0] != 'G') return null;

        string rest = folderName.Substring(1);
        var digits = new System.Text.StringBuilder();
        int dots = 0;
        foreach (char c in rest)
        {
            if (char.IsDigit(c)) { digits.Append(c); }
            else if (c == '.' && dots < 3 && digits.Length > 0) { digits.Append('.'); dots++; }
            else break;
        }

        string text = digits.ToString().TrimEnd('.');
        if (text.Length == 0) return null;

        // 归一化到 4 段，方便与游戏版本比较
        int missing = 3 - text.Count(c => c == '.');
        for (int i = 0; i < missing; i++) text += ".0";

        return Version.TryParse(text, out Version? parsed) ? parsed : null;
    }

    /// <summary>与 ParseFolderVersion 互逆的目录名。</summary>
    internal static string FolderNameFor(Version version)
    {
        return $"g{version.Major}.{version.Minor}.{(version.Build < 0 ? 0 : version.Build)}";
    }

    // ---------------------------------------------------------------- selection

    private static VersionDir? Pick(List<VersionDir> candidates)
    {
        Version? host = GameVersion.Detect();

        // 1) 精确命中游戏版本目录
        if (host != null)
        {
            string exact = FolderNameFor(host);
            VersionDir? hit = candidates.FirstOrDefault(c =>
                string.Equals(c.Name, exact, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }

        // 2) 不高于游戏版本中的最大者
        if (host != null)
        {
            VersionDir? floor = candidates
                .Where(c => c.Version != null && c.Version <= host)
                .OrderByDescending(c => c.Version)
                .FirstOrDefault();
            if (floor != null) return floor;
        }

        // 3) 显式兜底目录
        VersionDir? latest = candidates.FirstOrDefault(c =>
            string.Equals(c.Name, "latest", StringComparison.OrdinalIgnoreCase));
        if (latest != null) return latest;

        // 4) 游戏版本读不出来时，用可用的最高版本
        if (host == null)
        {
            return candidates
                .Where(c => c.Version != null)
                .OrderByDescending(c => c.Version)
                .FirstOrDefault()
                ?? candidates.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Last();
        }

        return null;
    }

    // ---------------------------------------------------------------- loading

    private static void Load(VersionDir picked, string tag)
    {
        string path = Path.Combine(picked.Directory, picked.ImplFileName);
        AssemblyLoadContext context =
            AssemblyLoadContext.GetLoadContext(typeof(VersionLoader).Assembly)
            ?? AssemblyLoadContext.Default;

        Assembly assembly = context.LoadFromAssemblyPath(path);

        MethodInfo? entry = FindEntryPoint(assembly);
        if (entry == null)
        {
            LogError($"{tag} {picked.ImplFileName} has no public static void {EntryPointMethod}(); not initializing.");
            return;
        }

        Log($"{tag} invoking {entry.DeclaringType?.FullName}.{EntryPointMethod}()");

        // 测试钩子：在游戏外验证「挑选 + 加载 + 定位入口」而不执行入口
        // （入口会调用 Godot 原生 API，脱离游戏进程无法运行）。
        if (System.Environment.GetEnvironmentVariable("AMS_LOADER_DRYRUN") == "1")
        {
            Log($"{tag} AMS_LOADER_DRYRUN=1, skipping entry point execution");
            return;
        }

        entry.Invoke(null, null);
    }

    /// <summary>
    /// 查找无参公开静态 Initialize()。
    /// 先只看已导出的类型（不需要解析全部依赖），失败再退回全量类型——
    /// 这样即使某个引用程序集暂时解析不到，也不会因为 GetTypes 抛异常而完全放弃。
    /// </summary>
    private static MethodInfo? FindEntryPoint(Assembly assembly)
    {
        MethodInfo? Search(IEnumerable<Type> types)
        {
            foreach (Type type in types)
            {
                MethodInfo? method;
                try
                {
                    method = type.GetMethod(EntryPointMethod,
                        BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                }
                catch
                {
                    continue;
                }
                if (method != null) return method;
            }
            return null;
        }

        try
        {
            MethodInfo? exported = Search(assembly.GetExportedTypes());
            if (exported != null) return exported;
        }
        catch (Exception ex)
        {
            LogError($"[Loader] enumerating exported types failed: {ex.Message}");
        }

        try
        {
            return Search(assembly.GetTypes());
        }
        catch (ReflectionTypeLoadException ex)
        {
            LogError($"[Loader] partial type load: {ex.Message}");
            return Search(ex.Types.Where(t => t != null)!);
        }
        catch (Exception ex)
        {
            LogError($"[Loader] enumerating types failed: {ex.Message}");
            return null;
        }
    }

    // ---------------------------------------------------------------- environment

    /// <summary>本启动器的文件名即 mod id（构建时 /p:LoaderAssemblyName=&lt;ModId&gt;）。</summary>
    private static string ResolveModId()
    {
        try
        {
            string location = typeof(VersionLoader).Assembly.Location;
            if (!string.IsNullOrEmpty(location))
            {
                string? name = Path.GetFileNameWithoutExtension(location);
                if (!string.IsNullOrEmpty(name)) return name!;
            }
        }
        catch
        {
            // fall through
        }
        return "ModVersionLoader";
    }

    private static string ResolveModDirectory()
    {
        string location = typeof(VersionLoader).Assembly.Location;
        if (string.IsNullOrEmpty(location))
            throw new InvalidOperationException("Loader assembly has no location on disk.");
        return Path.GetDirectoryName(location)
               ?? throw new InvalidOperationException("Could not resolve loader directory.");
    }

    private static string Describe(Version? version) => version?.ToString() ?? "unknown";

    // ---------------------------------------------------------------- logging

    // 走 Godot 日志：Console.WriteLine 不会被游戏捕获、写不进 godot.log，
    // 那样「挑了哪个实现」这行关键信息在真机上就看不见了。
    //
    // 但 GD.Print 在 Godot 原生运行时缺席时是**原生崩溃**（0xC0000005），
    // try/catch 抓不住 —— 必须先探测原生绑定是否已初始化，不能靠捕获异常兜底。
    // SELFTEST 构建（纯逻辑自检，不引用 Godot）下直接用控制台。
    internal static void Log(string message)
    {
#if SELFTEST
        Console.WriteLine(message);
#else
        if (GodotNativeAvailable) GD.Print(message);
        else Console.WriteLine(message);
#endif
    }

    internal static void LogError(string message)
    {
#if SELFTEST
        Console.Error.WriteLine(message);
#else
        if (GodotNativeAvailable) GD.PrintErr(message);
        else Console.Error.WriteLine(message);
#endif
    }

#if !SELFTEST
    private static readonly Lazy<bool> LazyGodotNativeAvailable = new(DetectGodotNative);

    /// <summary>
    /// Godot 的原生函数表是否已绑定。游戏里必然为 true；
    /// 脱离游戏进程（如自检 harness）时为 false，此时只能用控制台。
    /// </summary>
    private static bool GodotNativeAvailable => LazyGodotNativeAvailable.Value;

    private static bool DetectGodotNative()
    {
        try
        {
            Type? nativeFuncs = typeof(GD).Assembly.GetType("Godot.NativeInterop.NativeFuncs", false);
            if (nativeFuncs == null) return false;

            foreach (string field in new[]
                     {
                         "godotsharp_string_new_with_utf16_chars",
                         "godot_icall_String_new",
                         "ManagedStringToNative",
                     })
            {
                object? value = nativeFuncs.GetField(field,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (value != null) return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
#endif
}

/// <summary>
/// 探测当前游戏版本。只读游戏根目录的 release_info.json；
/// 读不到时退回游戏自己的版本 API（反射，避免编译期依赖）。
/// </summary>
internal static class GameVersion
{
    private static readonly Lazy<Version?> Lazy = new(DetectCore);

    internal static Version? Detect() => Lazy.Value;

    private static Version? DetectCore()
    {
        Version? fromFile = FromReleaseInfo();
        if (fromFile != null) return fromFile;

        Version? fromGame = FromGameApi();
        if (fromGame != null) return fromGame;

        VersionLoader.Log("[Loader] could not determine game version; falling back to newest implementation.");
        return null;
    }

    /// <summary>release_info.json 在游戏可执行文件旁边：{"version":"v0.111.0","branch":"v0.111.0",...}</summary>
    private static Version? FromReleaseInfo()
    {
        try
        {
            string? exeDir = Path.GetDirectoryName(System.Environment.ProcessPath);
            if (string.IsNullOrEmpty(exeDir)) return null;

            string path = Path.Combine(exeDir, "release_info.json");
            if (!File.Exists(path)) return null;

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("version", out JsonElement element)) return null;
            return Parse(element.GetString());
        }
        catch (Exception ex)
        {
            VersionLoader.LogError($"[Loader] reading release_info.json failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>MegaCrit.Sts2.Core.Nodes.NGame.GetGameVersion()（v0.111.0 存在）。</summary>
    private static Version? FromGameApi()
    {
        try
        {
            Type? nGame = Type.GetType("MegaCrit.Sts2.Core.Nodes.NGame, sts2", false);
            MethodInfo? method = nGame?.GetMethod("GetGameVersion", BindingFlags.Public | BindingFlags.Static);
            if (method?.Invoke(null, null) is string text) return Parse(text);
        }
        catch
        {
            // best effort only
        }
        return null;
    }

    /// <summary>去掉 v 前缀与 -suffix / +build，然后按 major.minor[.build[.revision]] 解析。</summary>
    internal static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = text!.Trim();

        int dash = s.IndexOf('-');
        if (dash >= 0) s = s.Substring(0, dash);
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s.Substring(0, plus);
        s = s.Trim();

        if (s.Length >= 2 && (s[0] == 'v' || s[0] == 'V') && char.IsDigit(s[1]))
            s = s.Substring(1);

        if (!Version.TryParse(s, out Version? parsed)) return null;

        // 归一化：补齐到 4 段，方便与目录版本比较
        return new Version(parsed.Major, parsed.Minor, parsed.Build < 0 ? 0 : parsed.Build,
            parsed.Revision < 0 ? 0 : parsed.Revision);
    }
}
