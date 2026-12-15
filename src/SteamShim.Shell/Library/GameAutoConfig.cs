using System.Diagnostics;

namespace SteamShim.Shell.Library;

/// <summary>Result of the static folder analysis ( no launch yet ).</summary>
public sealed record AutoConfigPlan(
    GameRecord Record,
    string Engine,
    bool RemoveSteamAppId,
    IReadOnlyList<string> Notes
);

/// <summary>Evidence-collecting result of a live launch probe.</summary>
public sealed record ProbeResult(bool Passed, IReadOnlyList<string> Evidence);

/// <summary>
/// Automatic per-game configuration. Analyze() derives the complete INI from
/// the game folder alone: executable ranking, engine fingerprint ( GoldSrc
/// gets the steam_appid.txt relaunch trap handling ), AppID import from an
/// existing SteamShim.ini or steam_appid.txt, existing-INI import.
/// TestLaunchAsync() then proves the plan with a REAL launch through the
/// loader: attach, CreateInterface activity and process liveness are read
/// back from the shim debug trace.
/// </summary>
public static class GameAutoConfig
{
    private const int DefaultProbeSeconds = 25;

    public static AutoConfigPlan Analyze(string folder)
    {
        var notes = new List<string>();
        var candidates = GameScanner.ScanExecutables(folder);
        var best = candidates.FirstOrDefault();
        if (best is null)
        {
            throw new InvalidOperationException(
                "No x64/x86 executable found in the game folder - pick the executable manually."
            );
        }

        var title = GameScanner.SuggestTitle(best.Path);
        var (engine, engineNotes) = DetectEngine(folder, best.Path);
        notes.AddRange(engineNotes);

        // AppID priority: an existing SteamShim.ini is the strongest evidence
        // ( it is the shipped configuration ), then steam_appid.txt.
        var existingIni = GameScanner.ImportExistingIni(folder);
        long appId = 0;
        if (existingIni is not null)
        {
            foreach (var line in existingIni.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("RealAppId", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(trimmed.Split('=', 2).Last().Trim(), out var parsed) && parsed > 0)
                    {
                        appId = parsed;
                        break;
                    }
                }
            }

            var idText = appId > 0 ? appId.ToString() : "not set";
            notes.Add($"Imported the existing SteamShim.ini (AppID {idText}).");
        }

        if (appId <= 0)
        {
            appId = GameScanner.DetectAppId(folder);
            if (appId > 0)
            {
                notes.Add($"Imported AppID {appId} from steam_appid.txt.");
            }
        }

        if (appId <= 0)
        {
            // Migration helper: many shipped fixes keep the real configuration
            // in a sibling folder ( "Fix Repair" ) while the game folder stays
            // clean - its SteamShim.ini still carries the correct RealAppId.
            var parent = Directory.GetParent(folder)?.FullName;
            if (parent is not null)
            {
                foreach (
                    var sibling in Directory
                        .EnumerateDirectories(parent)
                        .Where(d =>
                            Path.GetFileName(d).Contains("Fix Repair", StringComparison.OrdinalIgnoreCase)
                        )
                )
                {
                    var siblingIni = Path.Combine(sibling, "SteamShim.ini");
                    if (!File.Exists(siblingIni))
                    {
                        continue;
                    }

                    foreach (var line in File.ReadAllLines(siblingIni))
                    {
                        var trimmed = line.Trim();
                        if (!trimmed.StartsWith("RealAppId", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (
                            long.TryParse(trimmed.Split('=', 2).Last().Trim(), out var siblingAppId)
                            && siblingAppId > 0
                        )
                        {
                            appId = siblingAppId;
                            notes.Add(
                                $"Imported AppID {appId} from the sibling fix package '{Path.GetFileName(sibling)}'."
                            );
                            existingIni ??= File.ReadAllText(siblingIni);
                            break;
                        }
                    }

                    if (appId > 0)
                    {
                        break;
                    }
                }
            }
        }

        if (appId <= 0)
        {
            notes.Add("No AppID found - use the store search or enter it manually.");
        }

        // Engine-specific loader key. GoldSrc relaunches itself through Steam
        // when a shipped steam_appid.txt is present; moving that file aside
        // for the run ( RemoveSteamAppId ) is the proven cure. The historical
        // write option ( SteamAppIdFile ) was removed - it was a no-op here
        // because GoldSrc games SHIP the file.
        var removeSteamAppId = engine == "GoldSrc";
        if (removeSteamAppId)
        {
            notes.Add("GoldSrc detected: RemoveSteamAppId enabled ( Steam relaunch trap ).");
        }

        var record = new GameRecord
        {
            Title = title,
            Folder = folder,
            Exe = best.Path,
            Arch = best.Arch,
            AppId = appId,
        };

        // Base text: the imported INI stays authoritative for everything the
        // editor does not touch; otherwise a neutral default. The loader
        // section is named [Loader]; legacy texts with [SteamShim] keep their
        // section ( the loader honors it as a fallback ).
        var iniText = existingIni ?? GameRunner.DefaultIni(record);
        var loaderSection = iniText.Contains("[SteamShim]", StringComparison.OrdinalIgnoreCase)
            ? "SteamShim"
            : "Loader";
        if (
            !iniText.Contains("[Loader]", StringComparison.OrdinalIgnoreCase)
            && !iniText.Contains("[SteamShim]", StringComparison.OrdinalIgnoreCase)
        )
        {
            iniText += "\r\n[Loader]\r\nMethod=auto\r\nVerify=true\r\n";
        }

        iniText = UpsertKey(iniText, loaderSection, "Exe", Path.GetFileName(best.Path));
        if (removeSteamAppId)
        {
            iniText = UpsertKey(iniText, loaderSection, "RemoveSteamAppId", "true");
        }

        if (appId > 0 && existingIni is null)
        {
            iniText = UpsertKey(iniText, "Main", "RealAppId", appId.ToString());
        }

        record.IniText = iniText;
        return new AutoConfigPlan(record, engine, removeSteamAppId, notes);
    }

    /// <summary>
    /// Live probe: launches the game through the loader with the plan's INI
    /// and evaluates the shim trace. The probe is non-destructive: every
    /// steam_appid.txt in the game folder is snapshotted and restored, and
    /// the game is stopped afterwards.
    /// </summary>
    public static async Task<ProbeResult> TestLaunchAsync(
        GameRecord game,
        string bundleFolder,
        int seconds = DefaultProbeSeconds,
        CancellationToken cancel = default
    )
    {
        var evidence = new List<string>();
        // Time anchor for the cleanup contract: game processes by name are only
        // stopped when they started during THIS probe, never older instances.
        var probeStart = DateTime.UtcNow;
        var loaderPath = Path.Combine(bundleFolder, "SteamShimLoader.exe");
        if (!File.Exists(loaderPath))
        {
            return new ProbeResult(false, ["Bundle loader missing - build the launcher bundle first."]);
        }

        var dllName = game.Arch == "x86" ? Path.Combine("x86", "SteamShim.dll") : "SteamShim.dll";
        var dllPath = Path.Combine(bundleFolder, dllName);
        if (!File.Exists(dllPath))
        {
            return new ProbeResult(false, [$"Bundle shim missing: '{dllPath}'."]);
        }

        // The DLL reads the INI next to itself - mirror the per-game text.
        File.WriteAllText(Path.Combine(bundleFolder, "SteamShim.ini"), game.IniText);

        // Snapshot every steam_appid.txt so the probe never leaves state behind.
        var snapshots = new List<(string Path, string? Content)>();
        foreach (
            var path in Directory.EnumerateFiles(game.Folder, "steam_appid.txt", SearchOption.AllDirectories)
        )
        {
            snapshots.Add((path, File.Exists(path) ? File.ReadAllText(path) : null));
        }

        var tracePath = Path.Combine(Path.GetTempPath(), $"steamshim-probe-{Guid.NewGuid():N}.log");
        var gameProcessName = Path.GetFileNameWithoutExtension(game.Exe);
        Process? loader = null;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = loaderPath,
                // --minimize: the game starts minimized without stealing
                // focus ( the desktop stays usable during test launches );
                // --hidden: the loader console disappears right after the
                // launch. Both are diagnostics-neutral - the probe verdicts
                // come from the trace, not from windows.
                Arguments = $"--exe=\"{game.Exe}\" --dll=\"{dllPath}\" --minimize --hidden",
                WorkingDirectory = game.Folder,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["SHIM_DEBUG_LOG"] = tracePath;
            start.Environment["STEAMSHIM_QUIET"] = "1";
            loader = Process.Start(start);
            if (loader is null)
            {
                return new ProbeResult(false, ["The loader process did not start."]);
            }

            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, cancel);
                // Quiet fallback: engines that override the startup hint
                // ( Unity going fullscreen from saved player settings ) get
                // their window re-minimized so the desktop stays usable.
                if (GetProcess(gameProcessName) is { } candidate && candidate.MainWindowHandle != 0)
                {
                    if (!IsIconic(candidate.MainWindowHandle))
                    {
                        ShowWindow(candidate.MainWindowHandle, ShowWindowMinimize);
                    }
                }

                if (loader.HasExited && GetProcess(gameProcessName) is null)
                {
                    break;
                }
            }

            var gameProcess = GetProcess(gameProcessName);
            var alive = gameProcess is not null;
            evidence.Add(
                alive ? $"Game process '{gameProcessName}' is running." : "Game process is NOT running."
            );

            if (File.Exists(tracePath))
            {
                // The game's shim holds the trace open for its lifetime - the
                // probe reads TOLERANTLY ( shared access ) and never lets a
                // read hiccup become an unhandled exception.
                var trace = await ReadTraceTolerantAsync(tracePath, cancel);
                if (trace is null)
                {
                    evidence.Add("Shim trace could not be read ( still locked ).");
                    return new ProbeResult(false, evidence);
                }

                var attachOk = trace.Contains("AttachCore: initialization ok", StringComparison.Ordinal);
                var ciCount = CountOccurrences(trace, "CreateInterface: requested");
                var errorLines = trace
                    .Split('\n')
                    .Where(line => line.Contains("ERROR", StringComparison.Ordinal))
                    .Take(3)
                    .Select(line => line.Trim())
                    .ToList();
                // FATAL markers only: the shim is deliberately fault-tolerant
                // ( e.g. the original steamclient first-load hiccup is a known
                // recoverable condition - the matrix games run green with it ).
                // A failed ATTACH or a failed CreateInterface chain is fatal.
                var fatal =
                    trace.Contains("AttachCore error", StringComparison.Ordinal)
                    || trace.Contains("CreateInterface error", StringComparison.Ordinal);
                var persona = trace.Contains("GetPersonaName ->", StringComparison.Ordinal);
                evidence.Add(attachOk ? "Shim attach: ok." : "Shim attach: NOT confirmed.");
                evidence.Add($"CreateInterface requests: {ciCount}.");
                evidence.Add($"Shim errors in trace: {errorLines.Count} ( tolerated unless fatal ).");
                foreach (var line in errorLines)
                {
                    evidence.Add($"  error detail: {line}");
                }
                if (persona)
                {
                    evidence.Add("Persona resolved through the emulation.");
                }

                var passed = alive && attachOk && ciCount > 0 && !fatal;
                return new ProbeResult(passed, evidence);
            }

            evidence.Add("No shim trace written - the DLL may not have been injected.");
            return new ProbeResult(false, evidence);
        }
        finally
        {
            // Cleanup contract: only processes THIS probe started are stopped.
            // Killing by name could take down the user's other running game or
            // loader instance - so the loader is killed by its own PID ( its
            // process tree includes the game it started ), and a game process
            // by name is only touched when it started within the probe window.
            try
            {
                loader?.Kill(entireProcessTree: true);
            }
            catch
            {
                // The loader may have exited on its own.
            }

            foreach (var process in Process.GetProcessesByName(gameProcessName))
            {
                try
                {
                    if (process.StartTime >= probeStart)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Exited between enumeration and kill - nothing to do.
                }
            }

            loader?.Dispose();
            foreach (var (path, content) in snapshots)
            {
                if (content is null)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                else
                {
                    File.WriteAllText(path, content);
                }
            }

            TryDelete(tracePath);
        }
    }

    private static Process? GetProcess(string name) => Process.GetProcessesByName(name).FirstOrDefault();

    // Win32 helpers for the quiet fallback ( see TestLaunchAsync ).
    private const int ShowWindowMinimize = 6;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    /// <summary>
    /// Shared-access trace reader: the shim keeps its debug log open while
    /// the game runs, so the probe must tolerate the concurrent writer.
    /// Returns null when the file stays unreadable after brief retries.
    /// </summary>
    private static async Task<string?> ReadTraceTolerantAsync(string path, CancellationToken cancel)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                );
                using var reader = new StreamReader(stream);
                return await reader.ReadToEndAsync(cancel);
            }
            catch (IOException)
            {
                // The writer may hold the file exclusively for a moment.
                await Task.Delay(300, cancel);
            }
        }

        return null;
    }

    private static int CountOccurrences(string text, string marker)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += marker.Length;
        }

        return count;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best effort - the file is in %TEMP% anyway.
        }
    }

    private static (string Engine, List<string> Notes) DetectEngine(string folder, string exePath)
    {
        var notes = new List<string>();
        var exeName = Path.GetFileNameWithoutExtension(exePath);

        // GoldSrc: hl.exe plus the classic 'valve' folder with liblist.gam.
        if (
            exeName.Equals("hl", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(folder, "valve", "liblist.gam"))
        )
        {
            notes.Add("Engine: GoldSrc ( hl.exe + valve/liblist.gam ).");
            return ("GoldSrc", notes);
        }

        if (
            File.Exists(Path.Combine(folder, "UnityPlayer.dll"))
            || Directory.Exists(GetUnityDataFolder(folder, exeName))
        )
        {
            notes.Add("Engine: Unity.");
            return ("Unity", notes);
        }

        var binaries = Path.Combine(folder, "Binaries", "Win64");
        if (
            exePath.Contains("Binaries\\Win64\\", StringComparison.OrdinalIgnoreCase)
            || (Directory.Exists(binaries) && File.Exists(Path.Combine(binaries, "steam_api64.dll")))
        )
        {
            notes.Add("Engine: Unreal ( Win64 shipping layout ).");
            return ("Unreal", notes);
        }

        notes.Add("Engine: unrecognized - neutral defaults applied.");
        return ("Unknown", notes);
    }

    private static string GetUnityDataFolder(string folder, string exeName) =>
        Path.Combine(folder, exeName + "_Data");

    private static string UpsertKey(string iniText, string section, string key, string value)
    {
        var lines = iniText.Replace("\r\n", "\n").Split('\n').ToList();
        var sectionIndex = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Equals($"[{section}]", StringComparison.OrdinalIgnoreCase))
            {
                sectionIndex = i;
                break;
            }
        }

        if (sectionIndex < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0)
            {
                lines.Add("");
            }

            lines.Add($"[{section}]");
            lines.Add($"{key}={value}");
            return string.Join("\r\n", lines);
        }

        for (var i = sectionIndex + 1; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                lines.Insert(i, $"{key}={value}");
                return string.Join("\r\n", lines);
            }

            if (trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase) && trimmed.Contains('='))
            {
                lines[i] = $"{key}={value}";
                return string.Join("\r\n", lines);
            }
        }

        lines.Add($"{key}={value}");
        return string.Join("\r\n", lines);
    }
}
