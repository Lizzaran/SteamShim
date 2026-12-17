namespace SteamShim.Loader;

internal sealed partial class Options
{
    // Flag options and positional arguments.
    private static TokenResult ParseTokenFlags(
        Options o,
        string raw,
        string name,
        string? inline,
        List<string> positional
    )
    {
        switch (name)
        {
            case "--debug":
                o.DebugFollow = inline == null || ParseBool(inline);
                o.Provided.Add("debug");
                return TokenResult.Continue;
            case "--verify":
                o.Verify = inline == null || ParseBool(inline);
                o.Provided.Add("verify");
                return TokenResult.Continue;
            case "--verbose":
            case "-v":
                o.Verbose = true;
                o.Provided.Add("verbose");
                return TokenResult.Continue;
            case "--quiet":
            case "-q":
                o.Quiet = true;
                o.Provided.Add("quiet");
                return TokenResult.Continue;
            case "--show-console":
                o.ShowConsole = inline == null || ParseBool(inline);
                o.Provided.Add("showconsole");
                return TokenResult.Continue;
            case "--hidden":
                // Legacy spelling: hiding is now the default. Keep accepting it
                // so command lines created by older builds keep working.
                o.ShowConsole = false;
                o.Provided.Add("showconsole");
                return TokenResult.Continue;
            case "--no-wait":
                o.NoWait = true;
                o.Provided.Add("nowait");
                return TokenResult.Continue;
            case "--minimize":
                // The game starts minimized and WITHOUT stealing focus
                // ( STARTUPINFO SW_SHOWMINNOACTIVE ) - for background test
                // runs and working alongside.
                o.Minimize = true;
                o.Provided.Add("minimize");
                return TokenResult.Continue;
            case "--remove-steam-appid":
                o.RemoveSteamAppId = inline == null || ParseBool(inline);
                o.Provided.Add("removesteamappid");
                return TokenResult.Continue;
            case "--help":
            case "-h":
            case "-?":
                o.Help = true;
                return TokenResult.Continue;
            default:
                if (name.StartsWith("-"))
                {
                    throw new FormatException($"Unknown option '{name}'.");
                }
                positional.Add(raw);
                return TokenResult.Continue;
        }
    }
}
