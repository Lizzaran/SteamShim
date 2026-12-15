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

        if (!Provided.Contains("exe") && Has("exe"))
            TargetExe = Get("exe");
        if (!Provided.Contains("dll") && Has("dll"))
        {
            DllPath = Get("dll");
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
            DebugFollow = ParseBool(Get("debug"));
        if (!Provided.Contains("verify") && Has("verify"))
            Verify = ParseBool(Get("verify"));
        if (!Provided.Contains("verbose") && Has("verbose"))
            Verbose = ParseBool(Get("verbose"));
        if (!Provided.Contains("quiet") && Has("quiet"))
            Quiet = ParseBool(Get("quiet"));
        if (!Provided.Contains("hidden") && Has("hidden"))
            Hidden = ParseBool(Get("hidden"));
        if (!Provided.Contains("minimize") && Has("minimize"))
            Minimize = ParseBool(Get("minimize"));
        if (!Provided.Contains("nowait") && Has("nowait"))
            NoWait = ParseBool(Get("nowait"));
        if (!Provided.Contains("removesteamappid") && Has("removesteamappid"))
        {
            RemoveSteamAppId = ParseBool(Get("removesteamappid"));
        }
        if (!Provided.Contains("pollms") && Has("pollms") && int.TryParse(Get("pollms"), out int pm))
        {
            PollMs = Math.Clamp(pm, 10, 5000);
        }
        if (!Provided.Contains("linger") && Has("linger") && int.TryParse(Get("linger"), out int lg))
        {
            LingerSec = Math.Clamp(lg, 0, 3600);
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
