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

    private static List<string>? ResolveDll(Options o, string workDir, Logger log)
    {
        if (o.DllFiles.Count > 0)
        {
            return ResolveDllList(
                o.DllFiles,
                new[] { workDir, Environment.CurrentDirectory, AppContext.BaseDirectory },
                log
            );
        }
        string? def = ResolveExistingFile("SteamShim.dll", new[] { workDir, AppContext.BaseDirectory });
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
        string? iniPath = FindConfigPath(o);
        if (iniPath is null)
        {
            return;
        }
        var sections = LoaderIni.Load(iniPath);
        var loaderSection = LoaderIni.GetLoaderSection(sections);
        if (loaderSection is null)
        {
            return;
        }
        o.ApplyIni(loaderSection);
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

    private static string RebuildChildCommandLine()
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
        return sb.ToString();
    }

    public static string QuoteIfNeeded(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return s;
        }
        if (s.Contains(' ') && !(s.StartsWith('"') && s.EndsWith('"')))
        {
            return "\"" + s + "\"";
        }
        return s;
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            @"SteamShim.Loader 1.0 - universal launch loader with DLL injection (NativeAOT/.NET)
=====================================================================================

Starts a game exe and injects a DLL via LoadLibraryW while doing so - replaces
proxy solutions such as a modified winmm.dll. Configurable through the
SteamShim.ini ([Loader] section) or the command line.

USAGE
  SteamShim.Loader.exe <GameExe> [options]
  SteamShim.Loader.exe --exe <GameExe> [--inject <TargetExe>] [options]

EXAMPLES
  SteamShim.Loader.exe ""C:\Games\MyGame\MyGame.exe""
  SteamShim.Loader.exe Launcher.exe --inject CrashHandler.exe
  SteamShim.Loader.exe Game.exe --args -novid -windowed
  SteamShim.Loader.exe Game.exe --method hijack --verify --log loader.log

INJECTION TARGETS
  Without --inject : the started exe itself receives the DLL (before its first
                     instruction).
  With --inject    : the started exe is only the launcher; every new process
                     whose name matches the pattern gets injected ('*' and '?'
                     allowed, several separated by ';').

MAIN OPTIONS
  --exe <path>        Exe to start (default: INI key 'Exe')
  --dll <path(s)>     DLL(s) to inject: can be given multiple times and/or
                      separated by ';' (INI: Dll; default: SteamShim.dll in the
                      game folder)
  --inject <pattern>  Target exe(s) for the launcher case
  --method <name>     Injection method: auto (default) = loadlib, on failure
                      nt, apc, hijack - or fixed: loadlib | nt | apc | hijack
  --spoof-parent <x>  Spoof the parent process (default explorer.exe; 'off'
                      disables)
  --args <text>       Everything after this is passed 1:1 to the game as its
                      command line
  --debug              Catch child processes before their first instruction
                      (debugger loop, earliest injection; omit for games with
                      anti-debug protection)
  --verify             After injection, check whether the DLL was really loaded
  --skip <pattern>     Never inject processes with a matching name
  --no-wait            Exit right after the start (+ injection)
  --hidden             Hide the console window after the start (keeps running)
  --remove-steam-appid Move an EXISTING steam_appid.txt aside while the game
                      runs (GoldSrc games otherwise trigger a Steam relaunch
                      without emulation) and move it back afterwards (default
                      off; INI: RemoveSteamAppId)
  --verbose            Detailed output
  --quiet              Only print errors
  --log <file>         Additionally log to a file
  --ini <file>         Configuration file (default: SteamShim.ini next to the
                      loader)

EXIT CODES: 0 ok (or the game's exit code), 2 usage, 3 launch failed,
4 injection failed, 99 unexpected error."
        );
    }
}
