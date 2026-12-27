using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using OpenMix.Importer;

/// <summary>First run: no game content yet. Serves setup.html, which collects the user's own APK and OBB (uploaded
/// from disk or pulled from their phone over adb), runs the importer, then restarts OpenMix into the game.</summary>
static class SetupMode
{
    static readonly object Lock = new();
    static readonly List<string> Log = new();
    static string _state = "idle";          // idle | pulling | importing | done | failed
    static bool _restart;
    static bool _installingAdb;

    // Official Android platform-tools (adb). Apache-2.0; downloaded from Google only when the user asks.
    // Pinned to r35.0.0 and verified by SHA-256 — the same release the installer bundles as its optional adb component.
    const string PlatformToolsUrl = "https://dl.google.com/android/repository/platform-tools_r35.0.0-windows.zip";
    const string PlatformToolsSha256 = "7AB78A8F8B305AE4D0DE647D99C43599744DE61A0838D3A47BDA0CDFFEFEE87E";
    const string PlatformToolsMacUrl = "https://dl.google.com/android/repository/platform-tools_r35.0.0-darwin.zip";
    const string PlatformToolsMacSha256 = "85C75AC31556DC95712CF1BDEC592098E6C5067DC485356591D85932178BF8CD";
    static bool IsMac => OperatingSystem.IsMacOS();
    static string AdbExe => OperatingSystem.IsWindows() ? "adb.exe" : "adb";

    static string ImportDir => Path.Combine(Path.GetDirectoryName(ContentPaths.Default)!, "import");
    static string ApkPath => Path.Combine(ImportDir, "game.apk");
    static string ObbPath => Path.Combine(ImportDir, "game.obb");
    // Writable regardless of where OpenMix is installed, and it survives the setup restart.
    static string AdbDir => Path.Combine(Path.GetDirectoryName(ContentPaths.Default)!, "platform-tools");

    static void Say(string s) { lock (Lock) { Log.Add(s); if (Log.Count > 400) Log.RemoveAt(0); } Console.WriteLine("setup: " + s); }

    public static Task RunAsync(int port, bool noWindow, string[] args, Action<string, IHostApplicationLifetime> window)
    {
        Directory.CreateDirectory(ImportDir);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>(), ContentRootPath = ContentPaths.WebRoot() });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://localhost:{port}");
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 2L * 1024 * 1024 * 1024);
        var app = builder.Build();
        HostGuard.Use(app, allowPhoneRoutes: false);
        app.UseStaticFiles();
        app.MapGet("/", () => Results.Redirect("/setup.html"));
        app.MapGet("/table.html", () => Results.Redirect("/setup.html"));

        app.MapGet("/api/setup/status", () =>
        {
            MaybeRefreshPhone();
            lock (Lock) return Results.Json(new
            {
                state = _state, log = Log.TakeLast(60).ToArray(),
                apk = File.Exists(ApkPath) ? new FileInfo(ApkPath).Length : 0,
                obb = File.Exists(ObbPath) ? new FileInfo(ObbPath).Length : 0,
                assetStudio = AssetStudio() != null && ContentPaths.Il2CppDumper() != null, adb = Adb() != null, content = ContentPaths.Default,
                adbInstalling = _installingAdb, phone = _phone,
            });
        });

        // the file's bytes as the request body (setup.html sends the File object directly)
        app.MapPost("/api/setup/upload/{kind}", async (string kind, HttpRequest req) =>
        {
            if (kind is not ("apk" or "obb")) return Results.BadRequest();
            var dst = kind == "apk" ? ApkPath : ObbPath;
            await using (var f = File.Create(dst)) await req.Body.CopyToAsync(f);
            if (!LooksLikeZip(dst)) { File.Delete(dst); return Results.BadRequest(new { error = $"That file isn't an {kind.ToUpper()} (not a zip archive)." }); }
            Say($"got the {kind.ToUpper()} ({new FileInfo(dst).Length / 1048576} MB)");
            return Results.Ok();
        });

        app.MapPost("/api/setup/adb", () =>
        {
            lock (Lock)
            {
                if (_installingAdb) return Results.Conflict();
                if (_state is "pulling" or "importing") return Results.Conflict();
                _state = "pulling";
            }
            _ = Task.Run(() =>
            {
                try { PullFromPhone(); lock (Lock) _state = "idle"; }
                catch (Exception e) { Say("phone: " + e.Message); lock (Lock) _state = "idle"; }
            });
            return Results.Ok();
        });

        // Download and install Android platform-tools (adb) so "Copy from my phone" works. User-initiated only.
        app.MapPost("/api/setup/install-adb", () =>
        {
            lock (Lock)
            {
                if (Adb() != null) return Results.Ok();   // already have it
                if (_installingAdb || _state is "pulling" or "importing") return Results.Conflict();
                _installingAdb = true;
            }
            _phone = "unknown";
            _ = Task.Run(async () =>
            {
                try { await InstallAdbAsync(); }
                catch (Exception e) { Say("adb install failed: " + e.Message); }
                finally { lock (Lock) _installingAdb = false; _phone = "unknown"; }
            });
            return Results.Ok();
        });

        app.MapPost("/api/setup/start", () =>
        {
            var studio = AssetStudio();
            if (!File.Exists(ApkPath) || !File.Exists(ObbPath)) return Results.BadRequest(new { error = "Add both the APK and the OBB first." });
            if (studio == null || ContentPaths.Il2CppDumper() == null) return Results.BadRequest(new { error = "OpenMix's tools folder is incomplete (AssetStudioModCLI or Il2CppDumper is missing). Reinstall OpenMix." });
            lock (Lock) { if (_state is "pulling" or "importing") return Results.Conflict(); _state = "importing"; }
            _ = Task.Run(() =>
            {
                try
                {
                    var work = Path.Combine(Path.GetTempPath(), "OpenMix-import-" + Environment.ProcessId);
                    new OpenMix.Importer.Importer(new ImportOptions(ApkPath, ObbPath, ContentPaths.Default, work) { AssetStudio = studio, Il2CppDumper = ContentPaths.Il2CppDumper() }, Say).Run();
                    lock (Lock) _state = "done";
                }
                catch (Exception e) { Say("import failed: " + e.Message); lock (Lock) _state = "failed"; }
            });
            return Results.Ok();
        });

        app.MapPost("/api/setup/finish", (IHostApplicationLifetime life) =>
        {
            lock (Lock) if (_state != "done") return Results.BadRequest();
            _restart = true;
            // macOS: closing the window ends this process, so launch the replacement before stopping (see below).
            if (OperatingSystem.IsMacOS()) StartMacReplacement(args);
            _ = Task.Run(async () => { await Task.Delay(300); life.StopApplication(); });
            return Results.Ok();
        });

        Say("waiting for your game files");
        Console.WriteLine($"Setup: {HostGuard.WindowUrl($"http://localhost:{port}/setup.html")}");
        // Blocking waits keep this method on the caller's thread (the process main thread), because the Photino
        // window must be created there on macOS. Setup's background work already runs on its own tasks/threads.
        if (noWindow) app.RunAsync().GetAwaiter().GetResult();
        else
        {
            app.StartAsync().GetAwaiter().GetResult();
            window(HostGuard.WindowUrl($"http://localhost:{port}/setup.html"), app.Lifetime);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { app.StopAsync(stop.Token).GetAwaiter().GetResult(); } catch { }
        }
        // Windows only: on macOS the process ends when the setup window closes (AppKit terminates an app when its
        // last window closes), so the replacement was already launched by StartMacReplacement from /api/setup/finish.
        if (_restart && !OperatingSystem.IsMacOS())
        {
            try { File.Delete(ApkPath); File.Delete(ObbPath); } catch { }
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process.Start(psi);
        }
        Environment.Exit(0);
        return Task.CompletedTask;
    }

    /// <summary>macOS setup → game hand-off. StopApplication closes the only window, and Photino's macOS app delegate
    /// terminates the process when its last window closes, so the relaunch can't happen after window(...) returns as
    /// on Windows. Instead: remove the uploaded archives, start the replacement now (LaunchServices inside
    /// OpenMix.app, else the same executable directly) with --wait-pid so it lets this process release the HTTP port
    /// first, and let /api/setup/finish stop this instance. The new instance finds the imported content and starts
    /// the game.</summary>
    static void StartMacReplacement(string[] args)
    {
        try { File.Delete(ApkPath); File.Delete(ObbPath); } catch { }
        try
        {
            var exe = Environment.ProcessPath!;
            var bundle = MacAppBundle(exe);
            var psi = bundle != null ? new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false } : new ProcessStartInfo(exe) { UseShellExecute = false };
            if (bundle != null) { psi.ArgumentList.Add("-n"); psi.ArgumentList.Add("-a"); psi.ArgumentList.Add(bundle); psi.ArgumentList.Add("--args"); }
            psi.ArgumentList.Add("--wait-pid"); psi.ArgumentList.Add(Environment.ProcessId.ToString());
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            // `open` reporting failure (bundle moved, LaunchServices refused): the setup instance still stops below
            // (closing its window ends the process), so say what happened — relaunching manually lands in the game.
            if (bundle != null && p != null && p.WaitForExit(5000) && p.ExitCode != 0)
                Say($"couldn't start OpenMix automatically (open exit code {p.ExitCode}); open OpenMix again from Applications");
        }
        catch (Exception e)
        {
            Say($"couldn't start OpenMix automatically ({e.Message}); open OpenMix again from Applications");
        }
    }

    /// <summary>The .app bundle containing a running executable, if it lives at …/X.app/Contents/MacOS/X.</summary>
    static string? MacAppBundle(string exe)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var dir = new DirectoryInfo(Path.GetDirectoryName(exe)!);
        if (dir.Name != "MacOS" || dir.Parent?.Name != "Contents") return null;
        var app = dir.Parent.Parent;
        return app != null && app.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? app.FullName : null;
    }

    static bool LooksLikeZip(string f)
    {
        using var s = File.OpenRead(f); var b = new byte[4];
        return s.Read(b, 0, 4) == 4 && b[0] == 'P' && b[1] == 'K';
    }

    static string? AssetStudio() => ContentPaths.AssetStudio();

    static string? Adb()
    {
        foreach (var p in new[]
        {
            Environment.GetEnvironmentVariable("OPENMIX_ADB"),                                   // development override
            Path.Combine(AdbDir, AdbExe),                                                        // installed by setup
            OpenMix.Importer.ToolPaths.Find($"platform-tools/{AdbExe}"),                         // bundled (Windows tools\, macOS Resources/tools)
        })
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))   // already on PATH
            if (dir.Trim().Length > 0 && File.Exists(Path.Combine(dir.Trim(), AdbExe))) return Path.Combine(dir.Trim(), AdbExe);
        return null;
    }

    /// <summary>Downloads Google's official Android platform-tools and keeps adb (plus its DLLs on Windows) in
    /// OpenMix's data folder. Only ever called from the user's click on "Install adb".</summary>
    static async Task InstallAdbAsync()
    {
        Directory.CreateDirectory(AdbDir);
        var zip = Path.Combine(AdbDir, "platform-tools.zip.tmp");
        try
        {
            var url = IsMac ? PlatformToolsMacUrl : PlatformToolsUrl;
            var wantSha = IsMac ? PlatformToolsMacSha256 : PlatformToolsSha256;
            // OPENMIX_ADB_ZIP lets a developer point at a local zip instead of downloading (offline tests).
            var preset = Environment.GetEnvironmentVariable("OPENMIX_ADB_ZIP");
            if (preset is { Length: > 0 } && File.Exists(preset)) { Say("installing adb from a local platform-tools zip…"); File.Copy(preset, zip, true); }
            else
            {
                Say("downloading Android platform-tools from Google…");
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenMix-setup");
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(zip);
                await src.CopyToAsync(dst);
            }

            var len = new FileInfo(zip).Length;
            if (len < 1_000_000 || len > 200_000_000) throw new InvalidOperationException("the download didn't look right (unexpected size).");
            if (!LooksLikeZip(zip)) throw new InvalidOperationException("the download isn't a zip archive.");
            await using (var fs = File.OpenRead(zip))
            {
                var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs));
                if (!hash.Equals(wantSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("the download didn't match the expected adb release (checksum mismatch).");
            }

            Say($"extracting adb ({len / 1048576} MB)…");
            var want = OperatingSystem.IsWindows()
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "NOTICE.txt", "source.properties" }
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "adb", "NOTICE.txt", "source.properties" };
            var root = Path.GetFullPath(AdbDir);
            using (var za = ZipFile.OpenRead(zip))
                foreach (var e in za.Entries)
                {
                    var rel = e.FullName.Replace('\\', '/');
                    if (!rel.StartsWith("platform-tools/", StringComparison.OrdinalIgnoreCase)) continue;
                    var name = Path.GetFileName(rel);
                    if (name.Length == 0 || !want.Contains(name)) continue;
                    var dest = Path.GetFullPath(Path.Combine(root, name));
                    if (Path.GetDirectoryName(dest) != root) continue;   // guard against a crafted entry path
                    e.ExtractToFile(dest, overwrite: true);
                }

            var adb = Path.Combine(AdbDir, AdbExe);
            if (!File.Exists(adb)) throw new InvalidOperationException($"{AdbExe} wasn't in the download.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(adb, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var ver = RunAdbSafe(adb, 8000, "version");
            if (!ver.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("adb didn't start after install.");
            Say("adb is ready: " + (ver.Split('\n').FirstOrDefault()?.Trim() ?? "installed") + " — you can now copy from your phone");
        }
        finally { try { File.Delete(zip); } catch { } }
    }

    // Live phone detection for the setup page, refreshed in the background so /status never blocks on adb.
    static volatile string _phone = "unknown";   // unknown | no-adb | none | unauthorized | offline | ready
    static long _phoneTicks;
    static int _phoneBusy;

    static void MaybeRefreshPhone()
    {
        if (Adb() == null) { _phone = "no-adb"; return; }
        bool fresh = _phone is "ready" or "unauthorized" or "offline" or "none"
                     && DateTime.UtcNow.Ticks - Interlocked.Read(ref _phoneTicks) < TimeSpan.FromSeconds(3).Ticks;
        if (fresh) return;
        if (Interlocked.CompareExchange(ref _phoneBusy, 1, 0) != 0) return;   // one refresh at a time
        _ = Task.Run(() =>
        {
            try { _phone = DetectPhone(); }
            catch { _phone = "unknown"; }
            finally { Interlocked.Exchange(ref _phoneTicks, DateTime.UtcNow.Ticks); Interlocked.Exchange(ref _phoneBusy, 0); }
        });
    }

    static string DetectPhone()
    {
        var adb = Adb(); if (adb == null) return "no-adb";
        var lines = RunAdbSafe(adb, 6000, "devices").Split('\n').Skip(1)
            .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("*")).ToList();
        if (lines.Any(l => l.EndsWith("\tdevice") || l.EndsWith(" device"))) return "ready";
        if (lines.Any(l => l.Contains("unauthorized"))) return "unauthorized";
        if (lines.Any(l => l.Contains("offline"))) return "offline";
        return "none";
    }

    /// <summary>Runs adb with a timeout and never throws; returns stdout+stderr (used for detection and version checks).</summary>
    static string RunAdbSafe(string adb, int timeoutMs, params string[] a)
    {
        try
        {
            var psi = new ProcessStartInfo(adb) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var x in a) psi.ArgumentList.Add(x);
            using var p = Process.Start(psi)!;
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return ""; }
            return (so.Result + "\n" + se.Result).Replace("\r", "");
        }
        catch { return ""; }
    }

    /// <summary>Copies the installed DropMix app and its OBB off the user's phone (USB debugging on, adb only, no root).</summary>
    static void PullFromPhone()
    {
        var adb = Adb() ?? throw new InvalidOperationException("adb isn't installed (Android platform-tools).");
        var serials = RunAdb(adb, "devices").Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.EndsWith("\tdevice") || l.EndsWith(" device"))
            .Select(l => l.Split('\t', ' ')[0]).ToList();
        if (serials.Count == 0) throw new InvalidOperationException("no phone found. Plug it in, turn on USB debugging and allow this computer.");
        // one phone can show up twice (USB and wireless debugging): group by its hardware serial number
        var phones = serials.GroupBy(s => Shell(adb, s, "getprop", "ro.serialno").Trim()).ToList();
        if (phones.Count > 1) throw new InvalidOperationException("more than one phone is connected; unplug the others.");
        var dev = phones[0].First();

        var paths = Shell(adb, dev, "pm", "path", "com.hasbro.dropmix").Split('\n')
            .Select(l => l.Trim()).Where(l => l.StartsWith("package:")).Select(l => l[8..]).ToList();
        var apk = paths.FirstOrDefault(p => p.EndsWith("/base.apk")) ?? paths.FirstOrDefault()
                  ?? throw new InvalidOperationException("DropMix isn't installed on this phone.");
        Say("copying DropMix from the phone…");
        RunAdb(adb, "-s", dev, "pull", apk, ApkPath);
        string? obb = null;
        foreach (var dir in new[] { "/sdcard/Android/obb/com.hasbro.dropmix", "/sdcard/Download/Android/obb/com.hasbro.dropmix" })
        {
            string list; try { list = Shell(adb, dev, "ls", dir + "/"); } catch { continue; }
            var name = list.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("main.") && l.EndsWith(".obb")).OrderByDescending(l => l).FirstOrDefault();
            if (name != null) { obb = dir + "/" + name; break; }
        }
        if (obb == null) throw new InvalidOperationException("the DropMix OBB isn't on this phone (open DropMix once so it downloads).");
        Say("copying the OBB…");
        RunAdb(adb, "-s", dev, "pull", obb, ObbPath);
        Say("got both files from the phone");
    }

    static string Shell(string adb, string dev, params string[] cmd) => RunAdb(adb, new[] { "-s", dev, "shell" }.Concat(cmd).ToArray());

    static string RunAdb(string adb, params string[] a)
    {
        var psi = new ProcessStartInfo(adb) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var x in a) psi.ArgumentList.Add(x);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"adb {a[0]} failed: {(e.Trim().Length > 0 ? e.Trim() : o.Trim())}");
        return o.Replace("\r", "");
    }
}
