using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Loader;

internal static unsafe partial class Program
{
    private static string? ResolveTargetExe(Options o, Logger log)
    {
        if (string.IsNullOrWhiteSpace(o.TargetExe))
        {
            log.Error("No target exe specified ('--exe' or INI key 'Exe').");
            return null;
        }
        string? path = ResolveExistingFile(
            o.TargetExe,
            new[] { Environment.CurrentDirectory, AppContext.BaseDirectory }
        );
        if (path is null)
        {
            log.Error($"Target exe not found: '{o.TargetExe}'.");
            return null;
        }
        return path;
    }

    private static List<string>? ResolveDll(Options o, string workDir, string exeDir, Logger log)
    {
        // One search order for the default DLL AND for '--dll' ( L7 ): game
        // folder, folder of the started exe, current directory, loader folder.
        string[] searchDirs = { workDir, exeDir, Environment.CurrentDirectory, AppContext.BaseDirectory };
        if (o.DllFiles.Count > 0)
        {
            return ResolveDllList(o.DllFiles, searchDirs, log);
        }
        string? def = ResolveExistingFile("SteamShim.dll", searchDirs);
        if (def is null)
        {
            log.Error(
                "No DLL specified and no 'SteamShim.dll' found in the game folder - please pass --dll."
            );
            return null;
        }
        log.Detail($"No --dll given - using default: {def}");
        return new List<string> { def };
    }

    /// <summary>
    /// Resolves raw DLL specifications ('--dll', each separable by ';') one by one
    /// to absolute paths. Missing files are collected and named in ONE error
    /// message; if any DLL is missing the whole thing fails.
    /// </summary>
    private static List<string>? ResolveDllList(List<string> rawDlls, string[] searchDirs, Logger log)
    {
        var resolved = new List<string>(rawDlls.Count);
        var missing = new List<string>();
        foreach (string raw in rawDlls)
        {
            string? p = ResolveExistingFile(raw, searchDirs);
            if (p is null)
            {
                missing.Add(raw);
            }
            else
            {
                resolved.Add(p);
            }
        }
        if (missing.Count > 0)
        {
            log.Error($"DLL not found: {string.Join("; ", missing.Select(m => $"'{m}'"))}.");
            return null;
        }
        return resolved;
    }

    private static string? ResolveExistingFile(string? raw, string[] searchDirs)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        try
        {
            if (Path.IsPathRooted(raw))
            {
                return File.Exists(raw) ? Path.GetFullPath(raw) : null;
            }
            foreach (string d in searchDirs)
            {
                string candidate = Path.Combine(d, raw);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }
        catch
        {
            // Invalid path -> counts as not found.
        }
        return null;
    }

    /// <summary>
    /// Configuration candidates (in this order): --ini, SteamShim.ini next to the
    /// loader, SteamShim.ini in the working directory, &lt;loader name&gt;.ini next to
    /// the loader.
    /// </summary>
    private static string? FindConfigPath(Options? o = null)
    {
        if (o?.IniPath is not null && File.Exists(o.IniPath))
        {
            return o.IniPath;
        }
        string exe = Environment.ProcessPath ?? "";
        string dir = Path.GetDirectoryName(exe) ?? "";
        if (string.IsNullOrEmpty(dir))
        {
            dir = AppContext.BaseDirectory;
        }
        string[] candidates =
        {
            Path.Combine(dir, "SteamShim.ini"),
            Path.Combine(Environment.CurrentDirectory, "SteamShim.ini"),
            Path.Combine(dir, Path.GetFileNameWithoutExtension(exe) + ".ini"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                return c;
            }
        }
        return null;
    }

    private static void ApplyIni(Options o)
    {
        if (o.IniMapName is not null)
        {
            if (o.IniPath is not null)
            {
                throw new FormatException("--ini and --ini-map cannot be combined.");
            }
            var map = IniMap.Open(o.IniMapName);
            activeIniMap = map;
            var text = map.ReadText();
            activeIniText = text;
            // The launcher is waiting only for this handshake before it can
            // release its own mapping handle. Normally we keep our handle so
            // the injected shim can read the same map; HideModule switches to
            // per-process mappings and may release this handoff earlier.
            map.MarkReady();
            map.MarkConsumed();
            var mapSections = LoaderIni.Parse(text);
            o.HideModule = SectionFlag(mapSections, "Misc", "HideModule");
            var mapLoaderSection = LoaderIni.GetLoaderSection(mapSections);
            if (mapLoaderSection is not null)
            {
                o.ApplyIni(mapLoaderSection);
            }
            return;
        }
        if (o.IniPath is not null && !File.Exists(o.IniPath))
        {
            // An explicitly requested configuration must never silently fall
            // back to some other auto-discovered INI.
            throw new FormatException($"--ini file not found: {o.IniPath}");
        }
        string? iniPath = FindConfigPath(o);
        if (iniPath is null)
        {
            return;
        }
        // Remember which file was ACTUALLY read: delegated sibling launches get
        // it passed as --ini so they see the very same configuration.
        o.EffectiveIniPath = iniPath;
        var sections = LoaderIni.Load(iniPath);
        o.HideModule = SectionFlag(sections, "Misc", "HideModule");
        var loaderSection = LoaderIni.GetLoaderSection(sections);
        if (loaderSection is null)
        {
            return;
        }
        o.ApplyIni(loaderSection);
    }

    private static bool SectionFlag(
        Dictionary<string, Dictionary<string, string>> sections,
        string section,
        string key
    )
    {
        return sections.TryGetValue(section, out var values)
            && values.TryGetValue(key, out string? raw)
            && Options.IsBoolValue(raw)
            && Options.ParseBool(raw);
    }

    private static HashSet<string> SelfNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string exe = Environment.ProcessPath ?? "";
        names.Add(Path.GetFileName(exe));
        names.Add(Path.GetFileName(InjectionService.SiblingPath(true)));
        names.Add(Path.GetFileName(InjectionService.SiblingPath(false)));
        return names;
    }

    private static string RebuildChildCommandLine(Options o)
    {
        string[] argv = Environment.GetCommandLineArgs();
        var sb = new StringBuilder();
        for (int i = 1; i < argv.Length; i++)
        {
            if (sb.Length > 0)
            {
                sb.Append(' ');
            }
            sb.Append(QuoteIfNeeded(argv[i]));
        }
        // L8: the auto-discovered configuration ( e.g. <loadername>.ini - a
        // candidate the sibling would never find on its own ) travels along
        // explicitly. A --ini from the original command line is already in argv.
        if (o.IniPath is null && o.EffectiveIniPath is not null)
        {
            if (sb.Length > 0)
            {
                sb.Append(' ');
            }
            sb.Append($"--ini \"{o.EffectiveIniPath}\"");
        }
        return sb.ToString();
    }

    public static string QuoteIfNeeded(string s)
    {
        if (s.Length == 0)
        {
            return "\"\"";
        }
        // Canonical Windows quoting: backslashes are only special before a
        // quote, so double the backslashes preceding an inner quote ( and the
        // trailing run before the closing quote ).
        bool needsQuote = false;
        foreach (char ch in s)
        {
            if (ch is ' ' or '\t' or '\n' or '\v' or '"')
            {
                needsQuote = true;
                break;
            }
        }
        if (!needsQuote)
        {
            return s;
        }
        var builder = new StringBuilder(s.Length + 2);
        builder.Append('"');
        int backslashes = 0;
        foreach (char ch in s)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                    backslashes = 0;
                }
                builder.Append(ch);
            }
        }
        if (backslashes > 0)
        {
            builder.Append('\\', backslashes * 2);
        }
        builder.Append('"');
        return builder.ToString();
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            @"SteamShim.Loader 1.0 - universal launch loader with DLL injection (NativeAOT/.NET)
====================================================================================

Starts a game exe and injects a DLL via LoadLibraryW while doing so - replaces
proxy solutions such as a modified winmm.dll. Configurable through the
SteamShim.ini ([Loader] section) or the command line.

USAGE
  SteamShim.Loader.exe <GameExe> [options]
  SteamShim.Loader.exe --exe <GameExe> [--inject <TargetExe>] [options]
  SteamShim.Loader.exe --attach <pid> --dll <Dll> [options]

EXAMPLES
  SteamShim.Loader.exe ""C:\Games\MyGame\MyGame.exe""
  SteamShim.Loader.exe Launcher.exe --inject CrashHandler.exe
  SteamShim.Loader.exe Game.exe --args -novid -windowed
  SteamShim.Loader.exe Game.exe --method hijack --verify --log loader.log
  SteamShim.Loader.exe --attach 4242 --dll LoaderTestDll.dll

INJECTION TARGETS
  Without --inject : the started exe itself receives the DLL (before its first
                      instruction).
  With --inject    : every NEW process matching the pattern gets the DLL
                      ('*' and '?' allowed, several separated by ';'). If the
                      pattern ALSO matches the started exe, that one is injected
                      directly before its first instruction AND the watcher
                      stays active for child processes; if not, the started exe
                      is only the launcher. Path patterns
                      (Binaries\Win64\Game.exe) are matched against the full
                      exe path, so they hit the started exe as well.

MAIN OPTIONS
  --exe <path>        Exe to start (default: INI key 'Exe')
  --dll <path(s)>     DLL(s) to inject: can be given multiple times and/or
                      separated by ';' (INI: Dll; default: SteamShim.dll in the
                      game folder). Mixed x64/x86 lists are allowed - wrong
                      bitness is filtered per target with a log hint, only an
                      empty remainder is an error.
  --inject <pattern>  Target exe(s) for the launcher case (INI: Inject)
  --skip <pattern>    Never inject processes with a matching name (also in
                      watch mode; default: UnityCrashHandler*, crashpad*,
                      steamerrorreporter*, conhost.exe). A pattern matching the
                      STARTED exe keeps IT un-injected too: it launches like a
                      launcher and only child processes are considered
  --method <name>     Injection method: auto (default) = loadlib, on failure
                      nt, apc, hijack - but a DEFINITIVE DLL load failure
                      (LoadLibraryW returns NULL in the target, e.g. a corrupt,
                      wrong-bitness or dependency-missing DLL) stops the chain
                      immediately and reports a failed injection. Or fixed:
                      loadlib | nt | apc | hijack (honored in the --debug loop
                      as well)
  --spoof-parent <x>  Spoof the parent process (default explorer.exe; 'off'
                      disables)
  --bootstrap <name>  Export the loader calls in the target after the DLL is
                      loaded. The default is SteamShim_Attach. Use 'off'
                      to skip the call.
  --args <text>       Everything after this is passed 1:1 to the game as its
                      command line ( '--args=<text>' passes the inline value
                      verbatim )
  --debug             Catch child processes before their first instruction
                      (debugger loop, earliest injection; omit for games with
                      anti-debug protection)
  --verify            After injection, check whether the DLL was really loaded
                      (a failed verification counts as failed injection)
  --attach <pid>      Inject into an ALREADY RUNNING process (requires --dll;
                      with --remove-steam-appid a steam_appid.txt next to the
                      target exe is guarded as well)
  --workdir <dir>     Working directory for the game process (INI: WorkDir)
  --no-wait           Exit right after the start (+ injection); rejected for
                      --debug and whenever the inject pattern does NOT match
                      the started exe ( nothing would be injected )
  --minimize          Start the game minimized without stealing focus
  --pollms <ms>       Watch poll interval in milliseconds, 10..5000 (INI:
                      PollMs)
  --linger <sec>      Seconds the loader stays after all processes exit (INI:
                      Linger)
  --show-console      Show the loader console window after the start
                      (INI: ShowConsole; default off = hidden)
  --hidden            Compatibility alias for the default hidden console
  --remove-steam-appid Move an EXISTING steam_appid.txt aside while the game
                      runs (GoldSrc games otherwise trigger a Steam relaunch
                      without emulation) and move it back afterwards (default
                      off; INI: RemoveSteamAppId)
  --verbose            Detailed output
  --quiet              Only print errors
  --log <file>        Additionally log to a file
  --ini <file>        Configuration file (default: SteamShim.ini next to the
                      loader; the actually used file is passed on to sibling
                      loaders)
  --ini-map <name>    Read the configuration from a named in-memory mapping
                      (used by launcher-managed starts; no INI file is written)

EXIT CODES: 0 ok (or the game's exit code), 2 usage (also for an
unreadable configuration file - access denied or a broken INI - so a clean
message replaces a crash before the logger exists), 3 launch failed,
4 injection failed (or a failed verification; in watch/debug mode also when
injection attempts happened and ALL of them failed), 99 unexpected error."
        );
    }
}
