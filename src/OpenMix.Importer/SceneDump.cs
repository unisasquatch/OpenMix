using System.IO.Compression;
using System.Text.Json.Nodes;

namespace OpenMix.Importer;

/// <summary>Dumps the game's scene objects (MonoBehaviours) to JSON so OpenMix can read its walkthrough, guide and mode
/// settings from the user's own copy. Il2CppDumper (MIT) builds type stubs from the user's libil2cpp.so and
/// global-metadata.dat; AssetStudioModCLI then dumps every MonoBehaviour with those types.
/// Output: &lt;work&gt;/scene/&lt;serialized file&gt;_export/&lt;Class&gt; @&lt;PathID&gt;.json</summary>
public static class SceneDump
{
    public static string Run(string apkPath, string apkData, string combinedDir, string work, string assetStudio, string il2cppDumper, Action<string> log)
    {
        var il2 = Path.Combine(work, "il2cpp");
        Directory.CreateDirectory(il2);
        var so = Path.Combine(il2, "libil2cpp.so");
        using (var z = ZipFile.OpenRead(apkPath))
        {
            var e = z.GetEntry("lib/arm64-v8a/libil2cpp.so") ?? z.GetEntry("lib/armeabi-v7a/libil2cpp.so")
                    ?? throw new InvalidDataException("libil2cpp.so not found in the APK.");
            e.ExtractToFile(so, true);
        }
        var meta = Path.Combine(apkData, "Managed", "Metadata", "global-metadata.dat");
        var stubs = Path.Combine(il2, "out");
        Directory.CreateDirectory(stubs);
        AssetExport.RunTool(EnsureNonInteractive(il2cppDumper, il2), log, so, meta, stubs);
        var dummy = Path.Combine(stubs, "DummyDll");
        if (!Directory.Exists(dummy)) throw new InvalidOperationException("Il2CppDumper didn't produce type stubs.");

        var outDir = Path.Combine(work, "scene");
        AssetExport.RunTool(assetStudio, log, combinedDir, "-m", "jsonDump", "-t", "monoBehaviour", "--assembly-folder", dummy,
                            "-g", "fileName", "-f", "assetName_pathID", "-o", outDir, "--log-level", "warning");
        log($"scene objects dumped: {Directory.EnumerateFiles(outDir, "*.json", SearchOption.AllDirectories).Count()}");
        return outDir;
    }

    /// <summary>The stock Il2CppDumper config.json ends with "Press any key to exit..." (RequireAnyKey), which throws
    /// when there is no console (e.g. the windowed app, or a redirected stdin) — after the dump already succeeded.
    /// The bundled tool is configured at build time (installer/mac/build.sh, like installer/build.ps1); for a tool
    /// folder supplied by the user, run a patched copy from the work directory instead of editing theirs.</summary>
    static string EnsureNonInteractive(string il2cppDumper, string work)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(il2cppDumper))!;
            var configPath = Path.Combine(dir, "config.json");
            if (!File.Exists(configPath)) return il2cppDumper;
            if (JsonNode.Parse(File.ReadAllText(configPath)) is not JsonObject config) return il2cppDumper;
            if (config["RequireAnyKey"] is not JsonValue req || !req.TryGetValue<bool>(out bool needKey) || !needKey) return il2cppDumper;
            var copy = Path.Combine(work, "il2cpp-tool");
            if (!Directory.Exists(copy))
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var to = Path.Combine(copy, Path.GetRelativePath(dir, f));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(f, to);
                }
            }
            config["RequireAnyKey"] = false;
            File.WriteAllText(Path.Combine(copy, "config.json"), config.ToJsonString());
            return Path.Combine(copy, Path.GetFileName(il2cppDumper));
        }
        catch { return il2cppDumper; }   // best effort; an unusable config will surface from the tool itself
    }
}
