using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SteamShim.Launcher.Library;

/// <summary>Result of the static folder analysis ( no launch yet ).</summary>
public sealed record AutoConfigPlan(
    GameRecord Record,
    string Engine,
    bool RemoveSteamAppId,
    IReadOnlyList<string> Notes
);

/// <summary>Evidence-collecting result of a live launch probe.</summary>
public sealed record ProbeResult(bool Passed, IReadOnlyList<string> Evidence)
{
    /// <summary>
    /// True when HideModule suppressed the diagnostic trace. The probe then
    /// falls back to loader health plus target liveness and cannot confirm
    /// CreateInterface activity.
    /// </summary>
    public bool TraceSuppressed { get; init; }
}

/// <summary>
/// Automatic per-game configuration. Analyze() derives the complete INI from
/// the game folder alone: executable ranking, engine fingerprint ( GoldSrc
/// gets the steam_appid.txt relaunch trap handling ), AppID import from an
/// existing SteamShim.ini or steam_appid.txt, existing-INI import.
/// TestLaunchAsync() then proves the plan with a REAL launch through the
/// loader: attach, CreateInterface activity and process liveness are read
/// back from the shim debug trace. With HideModule enabled the diagnostic
/// trace is not enabled by default ( explicit opt-in:
/// STEAMSHIM_PROBE_TRACE=1 ); the probe then verifies loader health and
/// target liveness instead and marks the result as trace-suppressed.
/// </summary>
public static class GameAutoConfig
{
    private const int DefaultProbeSeconds = 25;

    public static AutoConfigPlan Analyze(string folder, string? preferredExe = null) =>
        Analyze(folder, preferredExe, null);

    /// <summary>
    /// Analysis with an optional candidate list the caller already scanned.
    /// The wizard uses this to avoid walking a large installation twice.
    /// </summary>
    internal static AutoConfigPlan Analyze(
        string folder,
        string? preferredExe,
        IList<ExeCandidate>? candidates
    )
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The game folder does not exist: '{folder}'.");
        }

        var notes = new List<string>();
        var existingIni = GameScanner.ImportExistingIni(folder);
        candidates ??= GameScanner.ScanExecutables(folder);
        ExeCandidate? best;
        if (!string.IsNullOrWhiteSpace(preferredExe))
        {
            // An explicit wizard choice beats every heuristic and an older
            // INI value. A vanished selection is an error, not a reason to
            // silently configure a different executable.
            best = ResolveExecutable(folder, preferredExe)
                ?? throw new InvalidOperationException(
                    $"The selected executable no longer exists: '{preferredExe}'."
                );
            notes.Add($"Using the selected executable '{Path.GetFileName(best.Path)}'.");
        }
        else
        {
            var configuredRaw = existingIni is null ? null : GetKey(existingIni, "Loader", "Exe");
            var configured = ResolveExecutable(folder, configuredRaw);
            if (configured is not null)
            {
                // A shipped configuration is the strongest evidence of which
                // executable belongs to the game. It also stops a helper or a
                // launcher wrapper from replacing a deliberate choice.
                best = configured;
                notes.Add(
                    $"Using the executable configured in SteamShim.ini ({Path.GetFileName(best.Path)})."
                );
            }
            else
            {
                best = candidates.FirstOrDefault();
                if (best is not null && !string.IsNullOrWhiteSpace(configuredRaw))
                {
                    notes.Add(
                        $"The configured executable '{configuredRaw.Trim()}' is missing - using the best executable found instead."
                    );
                }
            }
        }

        if (best is null)
        {
            throw new InvalidOperationException(
                "No x64/x86 executable found in the game folder - pick the executable manually."
            );
        }

        // Use the full scanner result when possible so the UI receives the
        // same icon/size/score evidence it lists.
        best = candidates.FirstOrDefault(candidate => PathEquals(candidate.Path, best.Path)) ?? best;

        var title = GameScanner.SuggestTitle(best.Path);
        var (engine, engineNotes) = DetectEngine(folder, best.Path);
        notes.AddRange(engineNotes);

        // AppID priority: an existing SteamShim.ini is the strongest evidence
        // ( it is the shipped configuration ), then steam_appid.txt.
        long appId = 0;
        if (existingIni is not null)
        {
            appId = GameScanner.ReadAppId(existingIni);
            var idText = appId > 0 ? appId.ToString() : "not set";
            notes.Add($"Imported the existing SteamShim.ini (AppID {idText}).");
        }

        if (appId <= 0)
        {
            var steamAppIdFile = GameScanner.FindSteamAppIdFile(folder, best.Path);
            appId = GameScanner.DetectAppId(folder, best.Path);
            if (appId > 0 && steamAppIdFile is not null)
            {
                var relative = Path.GetRelativePath(folder, steamAppIdFile);
                notes.Add($"Imported AppID {appId} from '{relative}'.");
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
                    var siblingIni = GameScanner.ImportExistingIni(sibling);
                    appId = GameScanner.ReadAppId(siblingIni);
                    if (appId > 0)
                    {
                        notes.Add(
                            $"Imported AppID {appId} from the sibling fix package '{Path.GetFileName(sibling)}'."
                        );
                        existingIni ??= siblingIni;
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
        // for the run ( RemoveSteamAppId ) is the proven cure. The same trap
        // file is honored by every Steam SDK title, so an existing file next
        // to the selected executable enables the defense for other engines
        // as well. The option only moves an already existing file; the AppID is
        // delivered through the emulation.
        var exeDirectory = Path.GetDirectoryName(best.Path)!;
        var hasSteamAppIdTrap = File.Exists(Path.Combine(exeDirectory, "steam_appid.txt"));
        var removeSteamAppId = engine == "GoldSrc" || hasSteamAppIdTrap;
        if (engine == "GoldSrc")
        {
            notes.Add("GoldSrc detected: RemoveSteamAppId enabled ( Steam relaunch trap ).");
        }
        else if (hasSteamAppIdTrap)
        {
            notes.Add(
                "steam_appid.txt detected next to the executable: RemoveSteamAppId enabled ( Steam relaunch trap )."
            );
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
        // editor does not touch; otherwise a neutral default. Only real header
        // lines count - a section name inside a comment must not divert the
        // correction.
        var iniText = existingIni ?? GameRunner.DefaultIni(record);
        var textLines = iniText.Replace("\r\n", "\n").Split('\n');
        bool HasHeader(string name) => textLines.Any(line => IsSectionHeader(line.Trim(), name));
        if (!HasHeader("Loader"))
        {
            iniText += "\r\n[Loader]\r\nMethod=auto\r\nVerify=true\r\n";
        }
        const string loaderSection = "Loader";

        // An imported INI may predate the AppID or use a placeholder. Fill
        // only a missing/invalid RealAppId from stronger filesystem evidence;
        // an explicitly configured nonzero value always stays authoritative.
        if (
            appId > 0
            && (
                !ProfileNumbers.TryId(GetKey(iniText, "Main", "RealAppId"), out var configuredAppId)
                || configuredAppId <= 0
            )
        )
        {
            iniText = UpsertKey(iniText, "Main", "RealAppId", appId.ToString());
        }

        // Preserve an existing 'Exe' that already denotes the detected
        // executable; only a missing or stale value is (re)written, always
        // as a path the loader resolves - a bare file name would break
        // nested executables ( Binaries\Win64\Game.exe ).
        if (!GameRunner.ExeValueMatches(GetKey(iniText, loaderSection, "Exe"), folder, best.Path))
        {
            iniText = UpsertKey(iniText, loaderSection, "Exe", GameRunner.LoaderExeValue(record));
        }
        if (removeSteamAppId)
        {
            iniText = UpsertKey(iniText, loaderSection, "RemoveSteamAppId", "true");
        }
        else if (IniSchema.FromIni(GetKey(iniText, loaderSection, "RemoveSteamAppId")))
        {
            // An existing opt-in stays effective even when the engine could
            // not be identified. The plan reports the real configuration,
            // not just the engine-based recommendation.
            removeSteamAppId = true;
        }

        record.IniText = iniText;
        return new AutoConfigPlan(record, engine, removeSteamAppId, notes);
    }

    /// <summary>
    /// Applies the editable wizard fields ( AppID and selected DLC ) to a plan
    /// INI without rebuilding the text. Only the touched keys change, so
    /// comments, encoding and unrelated imported settings survive.
    /// </summary>
    internal static string ApplyFormValues(string iniText, long appId, IEnumerable<DlcRecord>? dlc = null)
    {
        if (appId != 0)
        {
            LibraryImport.ValidateGameId(appId);
            iniText = UpsertKey(iniText, "Main", "RealAppId", appId.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var entry in dlc ?? [])
        {
            LibraryImport.ValidateEntry(entry);
            var id = entry.AppId.ToString(CultureInfo.InvariantCulture);
            IniDocument.ValidateEntry("DLC", id, entry.Name);
            iniText = UpsertKey(iniText, "DLC", id, IniDocument.WriteValue(entry.Name));
        }

        return iniText;
    }

    /// <summary>
    /// Live probe: launches the game through the loader with the plan's INI
    /// and evaluates the trace. Processes identified only by name are never
    /// stopped or minimized. A game can remain open after the probe.
    /// </summary>
    public static async Task<ProbeResult> TestLaunchAsync(
        GameRecord game,
        string bundleFolder,
        int seconds = DefaultProbeSeconds,
        CancellationToken cancel = default
    )
    {
        var evidence = new List<string>();
        if (!Directory.Exists(game.Folder))
        {
            return new ProbeResult(false, [$"Game folder missing: '{game.Folder}'."]);
        }
        if (string.IsNullOrWhiteSpace(game.Exe) || !File.Exists(game.Exe))
        {
            return new ProbeResult(false, [$"Game executable missing: '{game.Exe}'."]);
        }

        var loaderPath = Path.Combine(bundleFolder, "SteamShim.Loader.exe");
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

        // Only replace missing user files. Never overwrite an edit made during the test.
        var snapshots = new List<(string Path, byte[] Content)>();
        foreach (
            var path in Directory.EnumerateFiles(
                game.Folder,
                "steam_appid.txt",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                }
            )
        )
        {
            snapshots.Add((path, File.ReadAllBytes(path)));
        }

        var tracePath = Path.Combine(Path.GetTempPath(), $"steamshim-probe-{Guid.NewGuid():N}.log");
        var gameProcessName = Path.GetFileNameWithoutExtension(game.Exe);
        Process? loader = null;
        var console = new ProcessOutputPump();
        // A game instance the user already had open is NOT evidence that this
        // probe launched anything. Remember the pre-existing PIDs and only
        // count a newly appearing process with the launched name.
        var baseline = ProcessIds(gameProcessName);
        seconds = Math.Max(1, seconds);
        bool traceSuppressed = ShouldSuppressProbeTrace(game.IniText);
        try
        {
            using var map = IniMap.Create(IniMap.NewName(), game.IniText);
            var start = new ProcessStartInfo
            {
                FileName = loaderPath,
                // --minimize: the game starts minimized without stealing
                // focus ( the desktop stays usable during test launches ).
                // The probe always starts the loader windowless, even when
                // the user profile asks for a visible loader console.
                Arguments = $"--exe=\"{game.Exe}\" --dll=\"{dllPath}\" --minimize --ini-map={map.Name}",
                WorkingDirectory = game.Folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (traceSuppressed)
            {
                // HideModule mode: do not create the probe trace or export its
                // product-named environment variables to the game. Remove any
                // inherited values too; the loader sets its own fresh channels.
                foreach (
                    string name in new[]
                    {
                        "SHIM_DEBUG_LOG",
                        "SHIM_COMPAT_REPORT_DIR",
                        "SHIM_TRACE",
                        "SHIM_TEST_LOG",
                        "STEAMSHIM_QUIET",
                        "STEAMSHIM_CLIENT_PATH",
                        "STEAMSHIM_READY_EVENT",
                        "STEAMSHIM_EARLY_CLOAK",
                        "STEAMSHIM_INI_MAP",
                    }
                )
                {
                    start.Environment.Remove(name);
                }
            }
            else
            {
                start.Environment["SHIM_DEBUG_LOG"] = tracePath;
                start.Environment["STEAMSHIM_QUIET"] = "1";
            }
            loader = Process.Start(start);
            if (loader is not null)
            {
                GameRunner.WaitForLoaderIniMap(map, loader);
            }
            if (loader is null)
            {
                return new ProbeResult(false, ["The loader process did not start."]);
            }

            if (baseline.Count > 0)
            {
                evidence.Add(
                    $"Ignoring {baseline.Count} process(es) named '{gameProcessName}' that were already running before the probe."
                );
            }

            // Drain the redirected pipes asynchronously: an unread full pipe
            // could block the loader for the whole probe window. The buffered
            // tail also surfaces early loader exits ( e.g. a bad command
            // line ) in the evidence where the trace alone stays silent.
            console.Attach(loader);

            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, cancel);
                if (loader.HasExited && FindNewProcessId(gameProcessName, baseline) is null)
                {
                    break;
                }
            }

            var alive = FindNewProcessId(gameProcessName, baseline) is not null;

            if (traceSuppressed)
            {
                bool loaderExited = loader.HasExited;
                int loaderExitCode = loaderExited ? loader.ExitCode : 0;
                var result = EvaluateSuppressedTrace(alive, loaderExited, loaderExitCode, gameProcessName);
                var fallbackEvidence = result.Evidence.ToList();
                AddConsoleEvidence(fallbackEvidence, console);
                return new ProbeResult(result.Passed, fallbackEvidence) { TraceSuppressed = true };
            }

            if (File.Exists(tracePath))
            {
                // The game's shim holds the trace open for its lifetime - the
                // probe reads TOLERANTLY ( shared access ) and never lets a
                // read hiccup become an unhandled exception.
                var trace = await ReadTraceTolerantAsync(tracePath, cancel);
                if (trace is null)
                {
                    AddAliveEvidence(evidence, alive, gameProcessName);
                    evidence.Add("Shim trace could not be read ( still locked ).");
                    AddConsoleEvidence(evidence, console);
                    return new ProbeResult(false, evidence);
                }

                var result = EvaluateTrace(trace, alive, gameProcessName);
                if (!result.Passed)
                {
                    var failedEvidence = result.Evidence.ToList();
                    AddConsoleEvidence(failedEvidence, console);
                    return new ProbeResult(false, failedEvidence);
                }

                return result;
            }

            AddAliveEvidence(evidence, alive, gameProcessName);
            evidence.Add("No shim trace written - the DLL may not have been injected.");
            AddConsoleEvidence(evidence, console);
            return new ProbeResult(false, evidence);
        }
        finally
        {
            // A name and start time do not prove ownership of a user's process.
            try
            {
                loader?.Kill(entireProcessTree: true);
            }
            catch
            {
                // The loader may have exited on its own.
            }

            loader?.Dispose();
            foreach (var (path, content) in snapshots)
            {
                if (!File.Exists(path))
                {
                    using var output = new FileStream(
                        path,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None
                    );
                    output.Write(content);

                    // A killed loader leaves the moved-aside copy: the next
                    // run's File.Move( -> .steamshim-bak ) would collide with the
                    // stale backup, leaving the GoldSrc relaunch trap armed.
                    TryDelete(path + ".steamshim-bak");
                }
            }

            TryDelete(tracePath);
        }
    }

    /// <summary>
    /// Evaluates a shim trace plus process liveness. Extracted from the live
    /// probe so the verdict rules stay testable without launching a game.
    /// FATAL markers only: the shim is deliberately fault-tolerant ( e.g. the
    /// original steamclient first-load hiccup is a known recoverable
    /// condition - the matrix games run green with it ). A failed ATTACH or a
    /// failed CreateInterface chain is fatal.
    /// </summary>
    internal static ProbeResult EvaluateTrace(string trace, bool alive, string gameProcessName)
    {
        var evidence = new List<string>();
        AddAliveEvidence(evidence, alive, gameProcessName);
        var attachOk = trace.Contains("AttachCore: initialization ok", StringComparison.Ordinal);
        var ciCount = CountOccurrences(trace, "CreateInterface: requested");
        var errorLines = trace
            .Split('\n')
            .Where(line => line.Contains("ERROR", StringComparison.Ordinal))
            .Take(3)
            .Select(line => line.Trim())
            .ToList();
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

        return new ProbeResult(alive && attachOk && ciCount > 0 && !fatal, evidence);
    }

    /// <summary>
    /// HideModule engages the shim's stealth mode. The launcher probe must then
    /// not create SHIM_DEBUG_LOG and must not pass STEAMSHIM_QUIET to the game
    /// by default; both are product-named traces. Explicit opt-in for a
    /// diagnostic run is STEAMSHIM_PROBE_TRACE=1 ( this intentionally exposes
    /// the trace to the game ).
    /// </summary>
    internal static bool ShouldSuppressProbeTrace(
        string? iniText,
        Func<string, string?>? readEnvironment = null
    )
    {
        if (!IniSchema.FromIni(GetKey(iniText ?? "", "Misc", "HideModule")))
        {
            return false;
        }

        Func<string, string?> read = readEnvironment ?? Environment.GetEnvironmentVariable;
        string? optIn = read("STEAMSHIM_PROBE_TRACE");
        return !(optIn?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on");
    }

    /// <summary>
    /// Fallback verdict when HideModule suppressed the trace. The loader waits
    /// for the shim's readiness handshake before it reports success, so a
    /// running loader ( or a clean loader exit ) plus a live target is the
    /// strongest signal available without a debug trace. CreateInterface
    /// activity is deliberately reported as unverified.
    /// </summary>
    internal static ProbeResult EvaluateSuppressedTrace(
        bool alive,
        bool loaderExited,
        int loaderExitCode,
        string gameProcessName
    )
    {
        var evidence = new List<string>
        {
            "HideModule=true: SHIM_DEBUG_LOG/STEAMSHIM_QUIET were not set; trace verification is suppressed.",
        };
        AddAliveEvidence(evidence, alive, gameProcessName);
        evidence.Add(
            loaderExited ? $"Loader exited with code {loaderExitCode}." : "Loader is still running."
        );
        bool loaderOk = !loaderExited || loaderExitCode == 0;
        evidence.Add(
            alive && loaderOk
                ? "Attach/liveness check passed ( CreateInterface was not trace-verified )."
                : "Attach/liveness check failed."
        );
        return new ProbeResult(alive && loaderOk, evidence) { TraceSuppressed = true };
    }

    private static void AddAliveEvidence(List<string> evidence, bool alive, string gameProcessName) =>
        evidence.Add(
            alive ? $"Game process '{gameProcessName}' is running." : "Game process is NOT running."
        );

    private static HashSet<int> ProcessIds(string name)
    {
        var ids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                ids.Add(process.Id);
            }
            finally
            {
                process.Dispose();
            }
        }

        return ids;
    }

    private static int? FindNewProcessId(string name, HashSet<int> baseline)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (!baseline.Contains(process.Id))
                {
                    return process.Id;
                }
            }
            finally
            {
                process.Dispose();
            }
        }

        return null;
    }

    /// <summary>Appends the loader's console tail to the evidence when a probe fails.</summary>
    private static void AddConsoleEvidence(List<string> evidence, ProcessOutputPump console)
    {
        var tail = console.Tail(8);
        if (tail.Length == 0)
        {
            return;
        }

        evidence.Add("Loader console ( last lines ):");
        foreach (var line in tail.Split('\n'))
        {
            evidence.Add($"  {line}");
        }
    }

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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best effort - the file is in %TEMP% anyway.
        }
    }

    private static (string Engine, List<string> Notes) DetectEngine(string folder, string exePath)
    {
        var notes = new List<string>();
        var executableDirectory = Path.GetDirectoryName(exePath) ?? folder;
        var exeName = Path.GetFileNameWithoutExtension(exePath);

        // GoldSrc: hl.exe plus the classic 'valve' folder with liblist.gam.
        if (
            exeName.Equals("hl", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(executableDirectory, "valve", "liblist.gam"))
        )
        {
            notes.Add("Engine: GoldSrc ( hl.exe + valve/liblist.gam ).");
            return ("GoldSrc", notes);
        }

        if (
            File.Exists(Path.Combine(executableDirectory, "UnityPlayer.dll"))
            || Directory.Exists(GetUnityDataFolder(executableDirectory, exeName))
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

        if (
            File.Exists(Path.Combine(executableDirectory, "gameinfo.txt"))
            || exeName.Equals("hl2", StringComparison.OrdinalIgnoreCase)
        )
        {
            notes.Add("Engine: Source ( gameinfo.txt / hl2.exe ).");
            return ("Source", notes);
        }

        if (
            HasPckFiles(executableDirectory)
            || File.Exists(Path.Combine(executableDirectory, exeName + ".pck"))
        )
        {
            notes.Add("Engine: Godot ( .pck data pack ).");
            return ("Godot", notes);
        }

        if (File.Exists(Path.Combine(executableDirectory, "data.win")))
        {
            notes.Add("Engine: GameMaker ( data.win ).");
            return ("GameMaker", notes);
        }

        if (
            new[] { "Game.rgss2a", "Game.rgss3a", "RGSS300.dll", "RGSS301.dll" }.Any(file =>
                File.Exists(Path.Combine(executableDirectory, file))
            )
        )
        {
            notes.Add("Engine: RPG Maker ( RGSS runtime ).");
            return ("RPG Maker", notes);
        }

        notes.Add("Engine: unrecognized - neutral defaults applied.");
        return ("Unknown", notes);
    }

    private static bool HasPckFiles(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*.pck").Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string GetUnityDataFolder(string folder, string exeName) =>
        Path.Combine(folder, exeName + "_Data");

    /// <summary>
    /// Resolves an INI/manual executable value the same way the loader does:
    /// relative paths are anchored at the selected game folder.
    /// </summary>
    private static ExeCandidate? ResolveExecutable(string folder, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            var raw = value.Trim().Trim('"');
            var path = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(folder, raw));
            if (
                !File.Exists(path)
                || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            )
            {
                return null;
            }

            var arch = GameScanner.ReadArchitecture(path);
            if (arch.Length == 0)
            {
                return null;
            }

            var size = new FileInfo(path).Length;
            return new ExeCandidate
            {
                Path = path,
                Arch = arch,
                SizeBytes = size,
                HasIcon = false,
            };
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
                        or PathTooLongException
            )
        {
            return null;
        }
    }

    private static bool PathEquals(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Reads one key of a loader section from raw INI text ( null when absent ).</summary>
    private static string? GetKey(string iniText, string section, string key)
    {
        string? value = null;
        var inSection = false;
        foreach (var line in iniText.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                inSection = IsSectionHeader(trimmed, section);
                continue;
            }

            if (inSection && IsKeyLine(trimmed, key, out var separator))
            {
                // LAST occurrence wins - the same rule IniFile.Get / LoaderIni
                // apply ( duplicate keys and duplicate same-named sections
                // included ), so this check can never read a different value
                // than the loader will later use.
                value = trimmed[(separator + 1)..].Trim();
            }
        }

        return value;
    }

    /// <summary>A section header line naming the given section ( inline comments tolerated ).</summary>
    private static bool IsSectionHeader(string trimmed, string section)
    {
        if (!trimmed.StartsWith('['))
        {
            return false;
        }

        var end = trimmed.IndexOf(']');
        return end > 1
            && trimmed.AsSpan(1, end - 1).Trim().Equals(section, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Any section header line - the boundary that ends a key search.</summary>
    private static bool IsAnySectionHeader(string trimmed) =>
        trimmed.StartsWith('[') && trimmed.IndexOf(']') > 1;

    /// <summary>A 'key=value' line whose key matches EXACTLY ( case-insensitive, spaces tolerated ).</summary>
    private static bool IsKeyLine(string trimmed, string key, out int separator)
    {
        separator = trimmed.IndexOf('=');
        return separator > 0
            && trimmed.AsSpan(0, separator).Trim().Equals(key, StringComparison.OrdinalIgnoreCase);
    }

    private static string UpsertKey(string iniText, string section, string key, string value)
    {
        var lines = iniText.Replace("\r\n", "\n").Split('\n').ToList();
        // Last occurrence wins in the loader ( IniFile.Get scans backwards ),
        // so upsert the LAST matching key line / append to the LAST matching
        // section: writing the first duplicate would leave the loader reading
        // the later one.
        var lastSection = -1;
        var lastKey = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsSectionHeader(lines[i].Trim(), section))
            {
                continue;
            }

            lastSection = i;
            for (var j = i + 1; j < lines.Count && !IsAnySectionHeader(lines[j].Trim()); j++)
            {
                if (IsKeyLine(lines[j].Trim(), key, out _))
                {
                    lastKey = j;
                }
            }
        }

        if (lastKey >= 0)
        {
            lines[lastKey] = $"{key}={value}";
            return string.Join("\r\n", lines);
        }

        if (lastSection >= 0)
        {
            var insert = lastSection + 1;
            while (insert < lines.Count && !IsAnySectionHeader(lines[insert].Trim()))
            {
                insert++;
            }

            lines.Insert(insert, $"{key}={value}");
            return string.Join("\r\n", lines);
        }

        if (lines.Count > 0 && lines[^1].Trim().Length > 0)
        {
            lines.Add("");
        }

        lines.Add($"[{section}]");
        lines.Add($"{key}={value}");
        return string.Join("\r\n", lines);
    }
}

/// <summary>
/// Asynchronously drains a process's redirected stdout/stderr pipes into a
/// bounded tail buffer. Without the drain a chatty child blocks once the
/// OS pipe buffer fills; the reader callbacks keep the pipes empty.
/// </summary>
internal sealed class ProcessOutputPump
{
    private const int BufferLimit = 64 * 1024;

    private readonly object gate = new();
    private readonly StringBuilder buffer = new();

    public void Attach(Process process)
    {
        process.OutputDataReceived += (_, eventArgs) => Append(eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => Append(eventArgs.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    /// <summary>The buffered tail, oldest line first.</summary>
    public string Tail(int maxLines)
    {
        lock (gate)
        {
            var lines = buffer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return string.Join("\n", lines.TakeLast(Math.Max(1, maxLines)));
        }
    }

    private void Append(string? line)
    {
        if (line is null)
        {
            return; // End of stream.
        }

        lock (gate)
        {
            buffer.Append(line).Append('\n');
            if (buffer.Length > BufferLimit)
            {
                buffer.Remove(0, buffer.Length - BufferLimit);
            }
        }
    }
}
