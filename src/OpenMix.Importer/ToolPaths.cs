namespace OpenMix.Importer;

/// <summary>Where OpenMix keeps the bundled import tools (AssetStudioModCLI, Il2CppDumper, a private .NET runtime and
/// optionally adb). The Windows installer puts them in tools\ next to OpenMix. OpenMix.app on macOS keeps them in
/// Contents/Resources/tools: Contents/MacOS must hold only signed code, so resources can't live in the tools folder
/// next to the executable there.</summary>
public static class ToolPaths
{
    public static IEnumerable<string> Roots()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "tools");
        yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "tools"));
    }

    /// <summary>First existing file among the relative candidates (forward slashes) under the tools roots, or null.</summary>
    public static string? Find(params string[] relativeCandidates)
    {
        foreach (var root in Roots())
            foreach (var rel in relativeCandidates)
            {
                var p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(p)) return p;
            }
        return null;
    }

    /// <summary>First existing directory among the relative candidates (forward slashes) under the tools roots, or null.</summary>
    public static string? FindDir(params string[] relativeCandidates)
    {
        foreach (var root in Roots())
            foreach (var rel in relativeCandidates)
            {
                var p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(p)) return p;
            }
        return null;
    }
}
