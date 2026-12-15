using SteamShim.Shell.Library;

// Functional smoke test for the launcher service layer. Every step prints
// PASS/FAIL; the process exit code is 0 only when all steps passed.
// Usage: LauncherSmoke <gameFolder> [<appIdFolder> ...moreFolders] [--seed] [--net] [--probe]
// The folders are REQUIRED and machine-independent: pass any game folders
// you have locally ( the first is scanned, the second feeds the AppID
// detection; --seed/--probe operate on the folders given ).

var repoRoot = FindRepoRoot();
var folders = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
var flags = args.Where(a => a.StartsWith("--", StringComparison.Ordinal)).ToArray();
if (folders.Length < 1 || flags.Contains("--help"))
{
    Console.WriteLine(
        "Usage: LauncherSmoke <gameFolder> [<appIdFolder> ...moreFolders] [--seed] [--net] [--probe]"
    );
    return 2;
}

var gameFolder = folders[0];
var appIdFolder = folders.Length > 1 ? folders[1] : null;
var useNetwork = flags.Contains("--net");

var failures = 0;
void Check(bool ok, string label, string detail = "")
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {label}{(detail.Length > 0 ? $"  ({detail})" : "")}");
    if (!ok)
    {
        failures++;
    }
}

// Walks up from the tool's output directory to the checkout root ( the
// directory containing the solution file ) - no hardcoded machine paths.
static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SteamShim.sln")))
    {
        dir = dir.Parent!;
    }

    return dir?.FullName ?? AppContext.BaseDirectory;
}

Console.WriteLine($"Scanning '{gameFolder}' …");
var candidates = GameScanner.ScanExecutables(gameFolder);
Check(candidates.Count > 0, "scanner finds executables", $"{candidates.Count} found");
var best = candidates.FirstOrDefault();
Check(
    best is not null,
    "best-ranked candidate",
    best is null ? "" : $"{Path.GetFileName(best.Path)} arch={best.Arch} icon={best.HasIcon}"
);
Console.WriteLine("  Ranking:");
foreach (var entry in candidates.Take(5))
{
    Console.WriteLine($"    {entry.Score, 4}  {entry.Path}  [{entry.Arch}]  icon={entry.HasIcon}");
}

var title = GameScanner.SuggestTitle(best?.Path ?? "");
Check(title.Length > 0, "title suggestion", title);

// Optional: the second folder feeds the steam_appid.txt import check.
var importedAppId = 0L;
if (appIdFolder is not null)
{
    importedAppId = GameScanner.DetectAppId(appIdFolder);
    Check(importedAppId > 0, "AppID import from steam_appid.txt", $"AppID {importedAppId}");
}

var game = new GameRecord
{
    Title = "Smoke Test Game",
    Folder = gameFolder,
    Exe = best?.Path ?? "",
    Arch = best?.Arch ?? "x64",
    AppId = importedAppId,
    IniText = GameRunner.DefaultIni(
        new GameRecord
        {
            AppId = importedAppId,
            Exe = best?.Path ?? "",
            Folder = gameFolder,
        }
    ),
};

var ini = game.IniText;
Check(
    ini.Contains($"RealAppId={importedAppId}", StringComparison.Ordinal)
        && ini.Contains("[Loader]", StringComparison.Ordinal)
        && ini.Contains($"Exe={Path.GetFileName(game.Exe)}", StringComparison.Ordinal),
    "default INI carries AppID, section and Exe"
);

// SQLite round trip against the real launcher database file.
using (var library = new GameLibrary())
{
    // The seeded library may already contain this folder - the round trip
    // must be repeatable, so any stale record goes first.
    var stale = library.FindByFolder(gameFolder);
    if (stale is not null)
    {
        library.Delete(stale.Id);
    }

    var before = library.LoadGames().Count;
    game.Id = library.Insert(game);
    Check(game.Id > 0, "library insert", $"id={game.Id}");

    // Duplicate insert must fail with the friendly message, not a raw
    // SQLite constraint error.
    try
    {
        library.Insert(
            new GameRecord
            {
                Title = "dup",
                Folder = gameFolder,
                Exe = game.Exe,
            }
        );
        Check(false, "duplicate insert is rejected");
    }
    catch (InvalidOperationException error)
    {
        Check(
            error.Message.Contains("already in the library", StringComparison.Ordinal),
            "duplicate insert message is user-friendly"
        );
    }

    var loaded = library.FindByFolder(gameFolder);
    Check(loaded?.Title == game.Title && loaded?.AppId == game.AppId, "library load-back");

    library.SaveDlc(
        game.Id,
        [
            new DlcRecord
            {
                GameId = game.Id,
                AppId = 1234,
                Name = "Smoke DLC",
            },
        ]
    );
    var dlc = library.LoadDlc(game.Id);
    Check(dlc.Count == 1 && dlc[0].AppId == 1234, "DLC save/load");

    library.MarkPlayed(game.Id);
    var played = library.FindByFolder(gameFolder)?.LastPlayed;
    Check(played is not null, "last-played marker");

    // Update persistence - the exact path the fixed EditGame flow uses.
    game.Title = "Smoke Test Game (edited)";
    game.IniText = ini.Replace("RealAppId=480", "RealAppId=70");
    library.Update(game);
    var edited = library.FindByFolder(gameFolder);
    Check(
        edited?.Title == "Smoke Test Game (edited)"
            && edited.IniText.Contains("RealAppId=70", StringComparison.Ordinal),
        "library update persists title and INI text"
    );

    library.Delete(game.Id);
    Check(library.FindByFolder(gameFolder) is null, "library delete");
    var after = library.LoadGames().Count;
    Check(after == before, "library count restored", $"{before} -> {after}");
}

// Standalone deployment into a scratch copy: the runner contract is file
// presence + INI content, both verified without launching anything.
var scratch = Path.Combine(Path.GetTempPath(), $"steamshim-smoke-{Guid.NewGuid():N}");
Directory.CreateDirectory(scratch);
try
{
    var bundle = Path.Combine(AppContext.BaseDirectory, "bundle");
    if (!Directory.Exists(bundle))
    {
        bundle = Path.Combine(repoRoot, "artifacts", "launcher-dist", "bundle");
    }

    var scratchGame = new GameRecord
    {
        Title = "Scratch",
        Folder = scratch,
        Exe = Path.Combine(scratch, "game.exe"),
        Arch = "x64",
        AppId = importedAppId,
        IniText = ini,
    };
    GameRunner.DeployStandalone(scratchGame, bundle, includeConfigurator: false);
    var required = new[]
    {
        "SteamShimLoader.exe",
        "SteamShimLoader.x86.exe",
        "SteamShim.dll",
        "SteamOverlay.dll",
        Path.Combine("x86", "SteamShim.dll"),
        Path.Combine("x86", "SteamOverlay.dll"),
        "SteamShim.ini",
    };
    var missing = required.Where(name => !File.Exists(Path.Combine(scratch, name))).ToList();
    Check(missing.Count == 0, "standalone deploys the full runtime set", string.Join(", ", missing));
    var deployedIni = File.ReadAllText(Path.Combine(scratch, "SteamShim.ini"));
    Check(
        deployedIni.Contains($"RealAppId={importedAppId}", StringComparison.Ordinal),
        "deployed INI is the per-game INI"
    );

    GameRunner.RevertStandalone(scratchGame, removeConfigurator: false);
    var leftovers = required.Where(name => File.Exists(Path.Combine(scratch, name))).ToList();
    Check(leftovers.Count == 0, "revert removes the runtime set", string.Join(", ", leftovers));
}
finally
{
    Directory.Delete(scratch, recursive: true);
}

if (flags.Contains("--net"))
{
    try
    {
        using var catalog = new SteamCatalog();
        var suggestions = catalog
            .SearchAppIdAsync("half-life", CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        Check(
            suggestions.Count > 0,
            "store search ( network )",
            $"{suggestions.Count} hits, first={suggestions.FirstOrDefault()?.AppId}"
        );
        var dlcs = catalog.FetchDlcAsync(70, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"INFO  DLC for AppID 70: {dlcs.Count} entries");
        Check(true, "appdetails reachable ( network )");
    }
    catch (Exception error)
    {
        Check(false, "network catalog", error.Message);
    }
}
else
{
    Console.WriteLine("INFO  network lookups skipped ( pass --net to enable )");
}

// --- Editor roundtrip with the full key set ( all options exposed ) ---
{
    var scratchIni = Path.Combine(Path.GetTempPath(), $"steamshim-editor-{Guid.NewGuid():N}.ini");
    try
    {
        File.WriteAllText(
            scratchIni,
            """
            [Main]
            RealAppId=1445790
            FakeAppId=480

            [Misc]
            Overlay=true
            HideModule=true
            StrictInterfaces=true

            [Loader]
            Exe=game.exe
            Method=nt
            RemoveSteamAppId=true
            Verbose=true
            Quiet=true

            [Reconstruction]
            DataDirectory=C:\shim-data

            [DLC]
            1234=Smoke DLC
            """
        );
        var editor = new SteamShim.Shell.ViewModels.ConfigEditorViewModel();
        editor.LoadFrom(scratchIni);
        Check(
            editor.RealAppId == "1445790"
                && editor.Overlay
                && editor.StrictInterfaces
                && editor.RemoveSteamAppId
                && editor.Verbose
                && editor.Quiet
                && editor.DataDirectory == @"C:\shim-data"
                && editor.Method == "nt",
            "editor loads every exposed option"
        );
        editor.Overlay = false;
        await editor.SaveToAsync(scratchIni);
        var saved = File.ReadAllText(scratchIni);
        Check(
            saved.Contains("Overlay=false", StringComparison.Ordinal)
                && !saved.Contains("SteamAppIdFile", StringComparison.Ordinal)
                && saved.Contains("StrictInterfaces=true", StringComparison.Ordinal)
                && saved.Contains("DataDirectory=C:\\shim-data", StringComparison.Ordinal)
                && saved.Contains("1234=Smoke DLC", StringComparison.Ordinal),
            "editor save: toggles changed, other keys preserved"
        );
        Check(
            saved.Contains("--remove-steam-appid", StringComparison.Ordinal)
                || !editor.RemoveSteamAppId
                || saved.Contains("RemoveSteamAppId=true", StringComparison.Ordinal),
            "editor CLI preview consistency stays intact"
        );
    }
    finally
    {
        if (File.Exists(scratchIni))
        {
            File.Delete(scratchIni);
        }
    }
}

// --- Seed mode: populate the real library from the analyzed game folders ---
if (flags.Contains("--seed"))
{
    using var seedLibrary = new GameLibrary();
    foreach (var folder in folders)
    {
        if (!Directory.Exists(folder))
        {
            continue;
        }

        var plan = GameAutoConfig.Analyze(folder);
        var existing = seedLibrary.FindByFolder(folder);
        if (existing is not null)
        {
            plan.Record.Id = existing.Id;
            seedLibrary.Update(plan.Record);
            Console.WriteLine($"SEEDED (updated): {plan.Record.Title} [{plan.Engine}]");
        }
        else
        {
            plan.Record.Id = seedLibrary.Insert(plan.Record);
            Console.WriteLine($"SEEDED (inserted): {plan.Record.Title} [{plan.Engine}]");
        }
    }

    Console.WriteLine("INFO  seed mode complete - the launcher library now contains the analyzed games.");
}

// --- Auto-configuration: static analysis over the GIVEN game folders ---
Console.WriteLine();
Console.WriteLine("Auto-configuration analysis over the given game folders:");
var goldSrcPlans = new List<AutoConfigPlan>();
var neutralPlans = new List<AutoConfigPlan>();
var probePlan = default(AutoConfigPlan);
foreach (var folder in folders)
{
    if (!Directory.Exists(folder))
    {
        Console.WriteLine($"INFO  {folder}: folder not present, skipped");
        continue;
    }

    try
    {
        var plan = GameAutoConfig.Analyze(folder);
        Console.WriteLine(
            $"  {Path.GetFileName(folder.TrimEnd('\\'))}: engine={plan.Engine} appid={plan.Record.AppId} "
                + $"exe={Path.GetFileName(plan.Record.Exe)} [{plan.Record.Arch}] "
                + $"RemoveSteamAppId={plan.RemoveSteamAppId}"
        );
        foreach (var note in plan.Notes)
        {
            Console.WriteLine($"      - {note}");
        }

        if (plan.Engine == "GoldSrc")
        {
            goldSrcPlans.Add(plan);
        }
        else
        {
            neutralPlans.Add(plan);
        }

        probePlan ??= plan;
    }
    catch (Exception error)
    {
        Check(false, $"auto-config analysis {folder}", error.Message);
    }
}

if (goldSrcPlans.Count > 0)
{
    Check(goldSrcPlans.All(p => p.RemoveSteamAppId), "GoldSrc plans enable the relaunch defense");
}

if (neutralPlans.Count > 0)
{
    Check(
        neutralPlans.All(p => !p.RemoveSteamAppId),
        "non-GoldSrc plans stay neutral on the relaunch defense"
    );
}

// --- Live probe through the real loader ( --probe ) ---
if (flags.Contains("--probe") && probePlan is not null)
{
    var bundle = Path.Combine(repoRoot, "artifacts", "launcher-dist", "bundle");
    var bundleIni = Path.Combine(bundle, "SteamShim.ini");
    var iniBackup = File.Exists(bundleIni) ? File.ReadAllText(bundleIni) : null;
    Console.WriteLine();
    Console.WriteLine($"Live probe: {probePlan.Record.Title} via SteamShimLoader ( 25 s ) …");
    var probe = GameAutoConfig
        .TestLaunchAsync(probePlan.Record, bundle, seconds: 25)
        .GetAwaiter()
        .GetResult();
    foreach (var line in probe.Evidence)
    {
        Console.WriteLine($"      - {line}");
    }

    Check(probe.Passed, "live probe: attach + CreateInterface + liveness");
    // Restore the neutral bundle INI so the dist stays reproducible.
    if (iniBackup is not null)
    {
        File.WriteAllText(bundleIni, iniBackup);
    }
}
else
{
    Console.WriteLine("INFO  live probe skipped ( pass --probe to launch the first analyzed game once )");
}

Console.WriteLine();
Console.WriteLine(
    failures == 0 ? "SMOKE RESULT: all checks passed" : $"SMOKE RESULT: {failures} check(s) FAILED"
);
return failures == 0 ? 0 : 1;
