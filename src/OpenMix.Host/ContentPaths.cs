using OpenMix.Importer;

/// <summary>Where imported game content lives. Nothing from the original game ships with OpenMix: the importer
/// rebuilds it here from the user's own APK, OBB and cards.</summary>
public static class ContentPaths
{
    public static string Default => Environment.GetEnvironmentVariable("OPENMIX_CONTENT") is { Length: > 0 } dev ? dev
        : OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "OpenMix", "content")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMix", "content");

    /// <summary>AssetStudioModCLI (MIT): bundled in tools\AssetStudioCLI, or OPENMIX_ASSETSTUDIO for development.
    /// Windows runs the .exe build; macOS runs the portable .dll with the bundled dotnet runtime.</summary>
    public static string? AssetStudio() =>
        Environment.GetEnvironmentVariable("OPENMIX_ASSETSTUDIO") is { Length: > 0 } env && File.Exists(env) ? env
        : ToolPaths.Find($"AssetStudioCLI/{(OperatingSystem.IsWindows() ? "AssetStudioModCLI.exe" : "AssetStudioModCLI.dll")}");

    /// <summary>Folder holding wwwroot: next to the app when installed, else the working directory (development).</summary>
    public static string WebRoot() =>
        Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : Directory.GetCurrentDirectory();

    /// <summary>Il2CppDumper (MIT): bundled in tools\Il2CppDumper, or OPENMIX_IL2CPPDUMPER for development.</summary>
    public static string? Il2CppDumper() =>
        Environment.GetEnvironmentVariable("OPENMIX_IL2CPPDUMPER") is { Length: > 0 } env && File.Exists(env) ? env
        : ToolPaths.Find($"Il2CppDumper/{(OperatingSystem.IsWindows() ? "Il2CppDumper.exe" : "Il2CppDumper.dll")}");
}
