using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace OpenMix.Importer;

/// <summary>Exports the game's sprites, textures and text assets with AssetStudioModCLI (MIT) and places each one
/// the game uses at its path under the content root, following <c>Resources/content_manifest.tsv</c>. The
/// manifest lists only names and asset IDs (source serialized file + PathID) for DropMix 1.9.0, nothing from the game.</summary>
public static class AssetExport
{
    static readonly Regex Exported = new(@"^(?<name>.*) @(?<pid>-?\d+)(?<ext>\.\w+)$", RegexOptions.Compiled);

    /// <summary>Returns (placed, missing) counts.</summary>
    public static (int placed, int missing) Run(string assetStudio, string apkData, string obbData, string work, string contentRoot, Action<string> log)
    {
        // One folder holding the OBB's serialized files next to the APK's, so cross-file references resolve.
        var combined = Path.Combine(work, "combined");
        Directory.CreateDirectory(combined);
        foreach (var f in Directory.EnumerateFiles(obbData)) LinkOrCopy(f, Path.Combine(combined, Path.GetFileName(f)));
        foreach (var f in Directory.EnumerateFiles(apkData))
        {
            var dst = Path.Combine(combined, Path.GetFileName(f));
            if (!File.Exists(dst)) LinkOrCopy(f, dst);
        }

        var outDir = Path.Combine(work, "export");
        RunTool(assetStudio, log, combined, "-t", "tex2d,sprite,textAsset,font", "--image-format", "png",
                "-g", "fileName", "-f", "assetName_pathID", "-o", outDir, "--log-level", "warning");

        // index the export: "<source>_export/<name> @<pathid>.<ext>"
        var index = new Dictionary<(string, string), string>();
        foreach (var dir in Directory.EnumerateDirectories(outDir))
        {
            var src = Path.GetFileName(dir);
            if (src.EndsWith("_export")) src = src[..^7];
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var m = Exported.Match(Path.GetFileName(f));
                if (m.Success) index[(src, m.Groups["pid"].Value)] = f;
            }
        }
        log($"exported {index.Count} assets");

        int placed = 0; var missing = new List<string>();
        foreach (var (dest, src, pid) in Manifest())
        {
            if (!index.TryGetValue((src, pid), out var from)) { missing.Add(dest); continue; }
            var to = Path.Combine(contentRoot, dest.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: true);
            placed++;
        }
        log($"placed {placed} files" + (missing.Count > 0 ? $", {missing.Count} not found (e.g. {string.Join(", ", missing.Take(3))})" : ""));

        var ui = Path.Combine(contentRoot, "assets_raw");
        CropFxPictograms(Path.Combine(ui, "obb_ui"), log);
        TintPointer(ui, log);
        CancelButton(ui, log);
        CopySystemArial(ui, log);
        return (placed, missing.Count);
    }

    public static IEnumerable<(string dest, string src, string pid)> Manifest()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenMix.Importer.Resources.content_manifest.tsv")!;
        using var r = new StreamReader(s);
        string? line;
        while ((line = r.ReadLine()) != null)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var p = line.Split('\t');
            if (p.Length >= 3) yield return (p[0], p[1], p[2]);
        }
    }

    /// <summary>FX cards show their pictogram cropped to its contents (fx_X.png → fxp_X.png, 6 px margin).</summary>
    static void CropFxPictograms(string dir, Action<string> log)
    {
        int n = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "fx_*.png").OrderBy(f => f, StringComparer.Ordinal))
        {
            using var im = SKBitmap.Decode(f);
            if (im == null) continue;
            var box = AlphaBounds(im, 8);
            if (box == null) continue;
            const int pad = 6;
            int l = Math.Max(0, box.Value.Left - pad), t = Math.Max(0, box.Value.Top - pad);
            int r = Math.Min(im.Width, box.Value.Right + pad), btm = Math.Min(im.Height, box.Value.Bottom + pad);
            using var crop = new SKBitmap();
            if (!im.ExtractSubset(crop, SKRectI.Create(l, t, r - l, btm - t))) continue;
            SavePng(crop, Path.Combine(dir, "fxp_" + Path.GetFileNameWithoutExtension(f)[3..] + ".png"));
            n++;
        }
        log($"cropped {n} FX pictograms");
    }

    static SKRectI? AlphaBounds(SKBitmap im, int threshold)
    {
        int l = im.Width, t = im.Height, r = -1, btm = -1;
        var px = im.Pixels;
        for (int y = 0; y < im.Height; y++)
        {
            int o = y * im.Width;
            for (int x = 0; x < im.Width; x++)
                if (px[o + x].Alpha > threshold) { if (x < l) l = x; if (x > r) r = x; if (y < t) t = y; if (y > btm) btm = y; }
        }
        return r < 0 ? null : new SKRectI(l, t, r + 1, btm + 1);
    }

    static void SavePng(SKBitmap bitmap, string path)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    /// <summary>The wheel's pointer is the EQ notch sprite tinted yellow.</summary>
    static void TintPointer(string ui, Action<string> log)
    {
        var src = Path.Combine(ui, "obb_ui", "wheel_pointer_notch.png");
        if (!File.Exists(src)) return;
        using var im = SKBitmap.Decode(src);
        if (im == null) return;
        var px = im.Pixels;
        for (int i = 0; i < px.Length; i++)
        {
            var c = px[i];
            px[i] = new SKColor((byte)(c.Red * 255 / 255), (byte)(c.Green * 246 / 255), (byte)(c.Blue * 30 / 255), c.Alpha);
        }
        im.Pixels = px;
        SavePng(im, Path.Combine(ui, "obb_ui", "wheel_pointer_yellow.png"));
        log("tinted the wheel pointer");
    }

    /// <summary>The wheel's Spinner_Cancel glyph is one 256² cell of the FX sprite sheet (column 7, row 4 from the top).</summary>
    static void CancelButton(string ui, Action<string> log)
    {
        var sheet = Path.Combine(ui, "fx_sprite_sheet.png");
        if (!File.Exists(sheet)) return;
        using var im = SKBitmap.Decode(sheet);
        if (im == null || im.Width < 2048 || im.Height < 1280) return;
        using var cell = new SKBitmap();
        if (!im.ExtractSubset(cell, SKRectI.Create(1792, 1024, 256, 256))) return;
        SavePng(cell, Path.Combine(ui, "obb_ui", "wheel_cancel_dm_button.png"));
        log("cut the wheel's cancel button");
    }

    /// <summary>The game's fallback UI font is Arial, which ships with the OS (Windows: C:\Windows\Fonts, macOS:
    /// /System/Library/Fonts/Supplemental).</summary>
    static void CopySystemArial(string ui, Action<string> log)
    {
        string[] dirs = OperatingSystem.IsMacOS()
            ? new[] { "/System/Library/Fonts/Supplemental", "/Library/Fonts", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts") }
            : new[] { Environment.GetFolderPath(Environment.SpecialFolder.Fonts) };
        var arial = dirs.Where(d => !string.IsNullOrEmpty(d)).Select(d => Path.Combine(d, "arial.ttf")).FirstOrDefault(File.Exists);
        if (arial != null) { File.Copy(arial, Path.Combine(ui, "Arial.ttf"), true); log("using the system's Arial"); }
    }

    static void LinkOrCopy(string from, string to)
    {
        if (File.Exists(to)) return;
        if (OperatingSystem.IsWindows()) { if (!CreateHardLink(to, from, IntPtr.Zero)) File.Copy(from, to); }
        else if (link(from, to) != 0) File.Copy(from, to);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("libc", SetLastError = true)]
    static extern int link(string oldpath, string newpath);

    internal static void RunTool(string exe, Action<string> log, params string[] args)
    {
        // Framework-dependent .NET tools (.dll: the portable AssetStudioModCLI and Il2CppDumper on macOS) run through
        // the dotnet muxer, rolled forward onto OpenMix's private runtime when one is bundled.
        bool isDll = exe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var muxer = isDll ? DotnetMuxer() : exe;
        var psi = new ProcessStartInfo(muxer) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        // AssetStudioModCLI creates its cache folder ("temp") in the current directory. A windowed app launched from
        // Finder/LaunchServices has "/" as its working directory, where that fails (Read-only file system: /temp/),
        // so tools run from a writable temp folder.
        psi.WorkingDirectory = Path.Combine(Path.GetTempPath(), "OpenMix-tool-work");
        Directory.CreateDirectory(psi.WorkingDirectory);
        if (isDll) psi.ArgumentList.Add(exe);
        foreach (var a in args) psi.ArgumentList.Add(a);
        var dotnetRoot = isDll ? Path.GetDirectoryName(muxer) : ToolPaths.FindDir("dotnet");
        if (!string.IsNullOrEmpty(dotnetRoot) && Directory.Exists(Path.Combine(dotnetRoot, "host", "fxr"))) psi.Environment["DOTNET_ROOT"] = dotnetRoot;
        if (isDll) psi.Environment["DOTNET_ROLL_FORWARD"] = "LatestMajor";   // Il2CppDumper targets net7
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        string? line; string last = "";
        while ((line = p.StandardOutput.ReadLine()) != null) if (line.Trim().Length > 0) last = line.Trim();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(exe)} failed ({p.ExitCode}): {err.Result.Trim()} {last}");
        if (last.Length > 0) log(last);
    }

    /// <summary>The dotnet muxer used for framework-dependent tools: OpenMix's private runtime copy
    /// (tools/dotnet) when installed, else whichever `dotnet` is on PATH (development).</summary>
    static string DotnetMuxer()
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        // "dotnet" = tools/dotnet (Windows installer and the macOS bundle, see installer/mac/build.sh).
        var privateMuxer = ToolPaths.Find($"dotnet/{name}");
        if (privateMuxer != null) return privateMuxer;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var cand = Path.Combine(dir.Trim(), name);
            if (dir.Trim().Length > 0 && File.Exists(cand)) return cand;
        }
        throw new FileNotFoundException($"{name} wasn't found: put a .NET runtime in OpenMix's tools/dotnet folder or install .NET on PATH.");
    }
}
