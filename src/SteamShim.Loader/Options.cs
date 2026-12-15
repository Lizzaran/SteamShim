namespace SteamShim.Loader;

internal sealed partial class Options
{
    public bool Help;
    public string? ParseError;

    public string? TargetExe;

    // Raw value of the last '--dll' argument (kept verbatim, e.g. for error messages).
    public string? DllPath;
    public string GameArgs = "";
    public string? WorkDir;
    public string? LogFile;
    public string? IniPath;
    public string? MethodName;
    public string BootstrapName = "SteamShim_Attach";
    public string SpoofParent = "explorer.exe";

    public bool DebugFollow;
    public bool Verify;
    public bool Verbose;
    public bool Quiet;
    public bool Hidden;
    public bool NoWait;
    public bool Minimize;

    public bool RemoveSteamAppId;
    public int PollMs = 25;
    public int LingerSec = 5;
    public int AttachPid;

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
    /// True if the started exe itself is injected (no '--inject' given, or the
    /// started exe matches the inject pattern itself).
    /// </summary>
    public bool InjectsStartedExe()
    {
        if (InjectNames.Count == 0)
        {
            return true;
        }
        string startedName = Path.GetFileName(TargetExe ?? "");
        return Wildcard.AnyMatch(InjectNames, startedName);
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
        && !SpoofParent.Equals("off", StringComparison.OrdinalIgnoreCase)
        && !SpoofParent.Equals("aus", StringComparison.OrdinalIgnoreCase);
}
