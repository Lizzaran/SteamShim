namespace SteamShim.Loader;

internal sealed partial class Options
{
    /// <summary>
    /// Applies the '[SteamShim]' section of an (SteamShim-)INI. CLI arguments always
    /// win over the corresponding INI keys.
    /// </summary>
    public void ApplyIni(Dictionary<string, string> ini)
    {
        bool Has(string key) => ini.TryGetValue(key, out string? v) && v.Trim().Length > 0;
        string Get(string key) => ini[key].Trim().Trim('"');
        // Bools: an invalid value is NOT silently false - it is reported to the
        // user via IniWarnings once the logger exists ( see Program.Run ).
        bool Bool(string key, string iniName)
        {
            string raw = Get(key);
            if (!IsBoolValue(raw))
            {
                IniWarnings.Add(
                    $"INI key '{iniName}': invalid boolean value '{raw}' - counted as false "
                        + "(allowed: true/false, 1/0, yes/no, on/off, ja)."
                );
            }
            return ParseBool(raw);
        }

        if (!Provided.Contains("exe") && Has("exe"))
            TargetExe = Get("exe");
        if (!Provided.Contains("dll") && Has("dll"))
        {
            AddDlls(DllFiles, Get("dll"));
        }
        if (!Provided.Contains("args") && Has("args"))
            GameArgs = Get("args");
        if (!Provided.Contains("workdir") && Has("workdir"))
            WorkDir = Get("workdir");
        if (!Provided.Contains("log") && Has("log"))
            LogFile = Get("log");
        if (!Provided.Contains("method") && Has("method"))
            MethodName = NormalizeMethodName(Get("method"));
        if (!Provided.Contains("bootstrap") && Has("bootstrap"))
            BootstrapName = Get("bootstrap");
        if (!Provided.Contains("spoofparent") && Has("spoofparent"))
            SpoofParent = Get("spoofparent");
        if (!Provided.Contains("inject") && Has("inject"))
            AddPatterns(InjectNames, Get("inject"));
        if (!Provided.Contains("skip") && Has("skip"))
            AddPatterns(SkipNames, Get("skip"));
        if (!Provided.Contains("debug") && Has("debug"))
            DebugFollow = Bool("debug", "Debug");
        if (!Provided.Contains("verify") && Has("verify"))
            Verify = Bool("verify", "Verify");
        if (!Provided.Contains("verbose") && Has("verbose"))
            Verbose = Bool("verbose", "Verbose");
        if (!Provided.Contains("quiet") && Has("quiet"))
            Quiet = Bool("quiet", "Quiet");
        if (!Provided.Contains("hidden") && Has("hidden"))
            Hidden = Bool("hidden", "Hidden");
        if (!Provided.Contains("minimize") && Has("minimize"))
            Minimize = Bool("minimize", "Minimize");
        if (!Provided.Contains("nowait") && Has("nowait"))
            NoWait = Bool("nowait", "NoWait");
        if (!Provided.Contains("removesteamappid") && Has("removesteamappid"))
        {
            RemoveSteamAppId = Bool("removesteamappid", "RemoveSteamAppId");
        }
        if (!Provided.Contains("pollms") && Has("pollms"))
        {
            if (int.TryParse(Get("pollms"), out int pm))
            {
                PollMs = Math.Clamp(pm, 10, 5000);
            }
            else
            {
                IniWarnings.Add(
                    $"INI key 'PollMs': invalid number '{Get("pollms")}' - default {PollMs} stays."
                );
            }
        }
        if (!Provided.Contains("linger") && Has("linger"))
        {
            if (int.TryParse(Get("linger"), out int lg))
            {
                LingerSec = Math.Clamp(lg, 0, 3600);
            }
            else
            {
                IniWarnings.Add(
                    $"INI key 'Linger': invalid number '{Get("linger")}' - default {LingerSec} stays."
                );
            }
        }
    }

    internal static int ParseInt(string value, string optionName)
    {
        if (!int.TryParse(value, out int n))
        {
            throw new FormatException($"Option '{optionName}' expects a number, got: '{value}'.");
        }
        return n;
    }

    // Accepted truthy values: true/1/ja/yes/on (case-insensitive). 'ja' is kept for
    // compatibility with existing SteamShim.ini files.
    internal static bool ParseBool(string v) =>
        v.Equals("true", StringComparison.OrdinalIgnoreCase)
        || v.Equals("1", StringComparison.OrdinalIgnoreCase)
        || v.Equals("ja", StringComparison.OrdinalIgnoreCase)
        || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
        || v.Equals("on", StringComparison.OrdinalIgnoreCase);

    // Every value the INI grammar accepts as a boolean ( truthy OR falsy ).
    internal static bool IsBoolValue(string v) =>
        ParseBool(v)
        || v.Equals("false", StringComparison.OrdinalIgnoreCase)
        || v.Equals("0", StringComparison.OrdinalIgnoreCase)
        || v.Equals("no", StringComparison.OrdinalIgnoreCase)
        || v.Equals("off", StringComparison.OrdinalIgnoreCase)
        || v.Equals("aus", StringComparison.OrdinalIgnoreCase);

    internal static void AddPatterns(List<string> list, string value)
    {
        foreach (string part in value.Split(';', ','))
        {
            string t = part.Trim();
            if (t.Length > 0)
            {
                list.Add(t);
            }
        }
    }

    /// <summary>
    /// DLL list: entries are separated by ';' ONLY (no commas - paths may contain
    /// commas). Empty parts are discarded.
    /// </summary>
    internal static void AddDlls(List<string> list, string value)
    {
        foreach (string part in value.Split(';'))
        {
            string t = part.Trim();
            if (t.Length > 0)
            {
                list.Add(t);
            }
        }
    }
}
