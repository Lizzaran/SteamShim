using System.Diagnostics;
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
            appId = GameScanner.ReadAppId(existingIni);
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
        // editor does not touch; otherwise a neutral default. Section
        // detection follows the loader's merge priority ( LoaderIni.
        // GetLoaderSection ): [Loader] wins when both exist, a lone
        // [SteamShim] keeps its legacy section. Only real header lines
        // count - a section name inside a comment must not divert the
        // correction.
        var iniText = existingIni ?? GameRunner.DefaultIni(record);
        var textLines = iniText.Replace("\r\n", "\n").Split('\n');
        bool HasHeader(string name) => textLines.Any(line => IsSectionHeader(line.Trim(), name));
        var hasLoaderSection = HasHeader("Loader");
        var hasSteamShimSection = HasHeader("SteamShim");
        var loaderSection = hasLoaderSection || !hasSteamShimSection ? "Loader" : "SteamShim";
        if (!hasLoaderSection && !hasSteamShimSection)
        {
            iniText += "\r\n[Loader]\r\nMethod=auto\r\nVerify=true\r\n";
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

        if (appId > 0 && existingIni is null)
        {
            iniText = UpsertKey(iniText, "Main", "RealAppId", appId.ToString());
        }

        record.IniText = iniText;
        return new AutoConfigPlan(record, engine, removeSteamAppId, notes);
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
            var path in Directory.EnumerateFiles(game.Folder, "steam_appid.txt", SearchOption.AllDirectories)
        )
        {
            snapshots.Add((path, File.ReadAllBytes(path)));
        }

        var tracePath = Path.Combine(Path.GetTempPath(), $"steamshim-probe-{Guid.NewGuid():N}.log");
        var gameProcessName = Path.GetFileNameWithoutExtension(game.Exe);
        var bundleIni = Path.Combine(bundleFolder, "SteamShim.ini");
        Process? loader = null;
        var console = new ProcessOutputPump();
        try
        {
            loader = GameRunner.WithBundleIniLock(bundleFolder, () =>
            {
                // The DLL reads the INI next to itself - mirror the per-game
                // text under the bundle lock, then start the loader before a
                // concurrent launch or probe can replace the file.
                File.WriteAllText(bundleIni, game.IniText);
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
                return Process.Start(start);
            });
            if (loader is null)
            {
                return new ProbeResult(false, ["The loader process did not start."]);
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
                    AddConsoleEvidence(evidence, console);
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
                if (!passed)
                {
                    AddConsoleEvidence(evidence, console);
                }

                return new ProbeResult(passed, evidence);
            }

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
                    // run's File.Move( -> .ofbak ) would collide with the
                    // stale backup, leaving the GoldSrc relaunch trap armed.
                    TryDelete(path + ".ofbak");
                }
            }

            TryDelete(tracePath);
        }
    }

    private static Process? GetProcess(string name) => Process.GetProcessesByName(name).FirstOrDefault();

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
