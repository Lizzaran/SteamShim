namespace SteamShim.Loader;

internal sealed partial class Options
{
    public bool Help;
    public string? ParseError;

    public string? TargetExe;

    // Configuration file that was ACTUALLY read (set by ApplyIni; also handed to
    // delegated sibling launches so they see the same settings).
    public string? EffectiveIniPath;

    // Problems found while applying the INI ( invalid booleans/numbers ): the
    // logger does not exist yet at INI time, so Program prints these afterwards.
    public List<string> IniWarnings { get; } = new();

    public string GameArgs = "";
    public string? WorkDir;
    public string? LogFile;
    public string? IniPath;
    public string? IniMapName;
    public string? MethodName;
    public string BootstrapName = "SteamShim_Attach";
    public string SpoofParent = "explorer.exe";

    public bool DebugFollow;
    public bool Verify;
    public bool Verbose;
    public bool Quiet;
    public bool ShowConsole;
    public bool NoWait;
    public bool Minimize;

    public bool RemoveSteamAppId;
    public bool HideModule;
    public int PollMs = 25;
    public int LingerSec = 5;
    public int AttachPid;

    // Optional process identity for --attach (FILETIME creation time). Set by
    // sibling delegation so the helper cannot inject into a PID that was
    // reused after the caller identified the original process.
    public long AttachCreationTime;

    public List<string> InjectNames { get; } = new();
    public List<string> SkipNames { get; } = new();

    /// <summary>
    /// Raw DLL specifications (unresolved paths): '--dll' can be given multiple times
    /// and each value may additionally carry several DLLs separated by semicolons
    /// ('a.dll;b.dll'). Resolving them to absolute paths happens later in
    /// ProgramCli.ResolveDll.
    /// </summary>
    public List<string> DllFiles { get; } = new();

    internal HashSet<string> Provided { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Known helper processes that are never injected (extendable via --skip).
    public static readonly string[] DefaultSkipPatterns =
    {
        "UnityCrashHandler*.exe",
        "crashpad*.exe",
        "steamerrorreporter*.exe",
        "conhost.exe",
    };

    /// <summary>
    /// True if the started exe itself is injected (no '--inject' given, or an
    /// inject pattern matches the started exe). Path patterns such as
    /// 'Binaries\Win64\Game.exe' are also evaluated against the STARTED exe,
    /// not only against child processes.
    /// </summary>
    public bool InjectsStartedExe(string exeFullPath)
    {
        if (InjectNames.Count == 0)
        {
            return true;
        }
        return MatchesInjectProcess(Path.GetFileName(exeFullPath), exeFullPath);
    }

    /// <summary>
    /// Shared path-aware inject matching for start, watch and debug mode.
    /// Bare name patterns match the exe name; patterns containing a separator
    /// match the full image path ( absolute ) or any path tail ( e.g.
    /// 'Binaries\Win64\Game.exe' or 'tests\x64\Game.exe' ).
    /// </summary>
    internal bool MatchesInjectProcess(string name, string? fullPath)
    {
        if (Wildcard.AnyMatch(InjectNames, name))
        {
            return true;
        }
        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }
        string normalizedImage = fullPath.Replace('/', '\\');
        foreach (string pattern in InjectNames)
        {
            string rel = pattern.Replace('/', '\\');
            if (rel.IndexOf('\\') < 0)
            {
                continue;
            }
            if (Wildcard.Matches(rel, normalizedImage))
            {
                return true;
            }
            if (
                !Path.IsPathRooted(rel)
                && !rel.StartsWith('\\')
                && Wildcard.Matches("*\\" + rel, normalizedImage)
            )
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True if the started exe is on the skip list ( '--skip' or the built-in
    /// defaults ) - it is then launched WITHOUT injection, exactly like the
    /// launcher case; the watcher stays active for child processes.
    /// </summary>
    public bool SkipsStartedExe(string exeFullPath) =>
        SkipsProcess(Path.GetFileName(exeFullPath), exeFullPath);

    internal bool SkipsProcess(string name, string? fullPath)
    {
        if (Wildcard.AnyMatch(SkipNames, name) || Wildcard.AnyMatch(DefaultSkipPatterns, name))
            return true;
        if (string.IsNullOrEmpty(fullPath))
            return false;
        string normalizedImage = fullPath.Replace('/', '\\');
        foreach (string pattern in SkipNames)
        {
            string rel = pattern.Replace('/', '\\');
            if (rel.IndexOf('\\') < 0)
                continue;
            if (Wildcard.Matches(rel, normalizedImage))
                return true;
            if (
                !Path.IsPathRooted(rel)
                && !rel.StartsWith('\\')
                && Wildcard.Matches("*\\" + rel, normalizedImage)
            )
                return true;
        }
        return false;
    }

    public static string NormalizeMethodName(string raw)
    {
        string m = raw.Trim().ToLowerInvariant();
        return m switch
        {
            "auto" or "loadlib" or "nt" or "apc" or "hijack" => m,
            _ => throw new FormatException(
                $"Unknown injection method '{raw}' (allowed: auto, loadlib, nt, apc, hijack)."
            ),
        };
    }

    public InjectionMethod ResolveMethod() =>
        MethodName switch
        {
            "loadlib" => InjectionMethod.LoadLib,
            "nt" => InjectionMethod.NtThread,
            "apc" => InjectionMethod.Apc,
            "hijack" => InjectionMethod.Hijack,
            _ => InjectionMethod.Auto,
        };

    /// <summary>True if the target's parent process should be spoofed.</summary>
    public bool SpoofParentEnabled() =>
        !string.IsNullOrWhiteSpace(SpoofParent)
        && !SpoofParent.Equals("off", StringComparison.OrdinalIgnoreCase);
}
