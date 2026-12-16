namespace SteamShim;

/// <summary>
/// Strictly mirrored keys of the SteamShim.ini (loader and fix sections)
/// including validation and the matching CLI preview for the loader.
/// </summary>
public static class IniSchema
{
    public static readonly string[] Methods = ["auto", "loadlib", "nt", "apc", "hijack"];

    public static readonly string[] InterfaceKeys =
    [
        "Apps",
        "User",
        "Utils",
        "Storage",
        "UserStats",
        "Friends",
        "UGC",
        "Inventory",
        "AppTicket",
    ];

    public static bool IsValidMethod(string? value) =>
        Methods.Contains(value, StringComparer.OrdinalIgnoreCase);

    public static bool IsValidBool(string? value) =>
        value?.Trim().ToLowerInvariant() is "true" or "false" or "1" or "0" or "yes" or "no" or "on" or "off";

    /// <summary>Boolean INI representation (canonical: true/false).</summary>
    public static string ToIni(bool value) => value ? "true" : "false";

    // The editor accepts legacy on/off and always writes the canonical true/false.
    public static bool FromIni(string? value) =>
        value?.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on";

    /// <summary>
    /// CLI preview: builds the command line matching the current loader
    /// section (identical semantics, useful for shortcuts). Only options
    /// that are actually set appear in the output.
    /// </summary>
    public static string BuildCli(
        string loaderExe,
        string exe,
        string dll,
        string inject,
        string method,
        string bootstrap,
        string spoofParent,
        bool verify,
        bool debug,
        string args,
        string skip,
        int linger,
        bool hidden,
        bool noWait,
        string log,
        bool removeSteamAppId = false,
        bool verbose = false,
        bool quiet = false,
        bool minimize = false,
        string workDir = "",
        int pollMs = 25
    )
    {
        var parts = new List<string> { Quote(loaderExe) };
        void Add(string flag, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                parts.Add(flag + "=" + Quote(value));
            }
        }

        Add("--exe", exe);
        Add("--dll", dll);
        Add("--inject", inject);
        if (!string.IsNullOrWhiteSpace(method) && !method.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            Add("--method", method);
        }

        if (
            !string.IsNullOrWhiteSpace(bootstrap)
            && !bootstrap.Equals("off", StringComparison.OrdinalIgnoreCase)
        )
        {
            Add("--bootstrap", bootstrap);
        }

        if (
            !string.IsNullOrWhiteSpace(spoofParent)
            && !spoofParent.Equals("off", StringComparison.OrdinalIgnoreCase)
        )
        {
            Add("--spoof-parent", spoofParent);
        }

        if (verify)
        {
            parts.Add("--verify");
        }

        if (debug)
        {
            parts.Add("--debug");
        }

        Add("--skip", skip);
        Add("--workdir", workDir);
        if (linger != 5)
        {
            parts.Add("--linger=" + linger);
        }

        if (pollMs != 25)
        {
            parts.Add("--pollms=" + pollMs);
        }

        if (hidden)
        {
            parts.Add("--hidden");
        }

        if (minimize)
        {
            parts.Add("--minimize");
        }

        if (noWait)
        {
            parts.Add("--no-wait");
        }

        if (removeSteamAppId)
        {
            parts.Add("--remove-steam-appid");
        }

        if (verbose)
        {
            parts.Add("--verbose");
        }

        if (quiet)
        {
            parts.Add("--quiet");
        }

        Add("--log", log);
        if (!string.IsNullOrWhiteSpace(args))
        {
            parts.Add("--args " + args);
        }

        return string.Join(" ", parts);
    }

    public static string Quote(string value) =>
        value.Contains(' ') && !(value.StartsWith('"') && value.EndsWith('"')) ? "\"" + value + "\"" : value;
}
