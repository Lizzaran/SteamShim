using System.Globalization;

namespace SteamShim.Loader;

internal sealed partial class Options
{
    private enum TokenResult
    {
        Continue,
        Rest,
    }

    public static Options Parse(string[] argv)
    {
        var o = new Options();
        var positional = new List<string>();
        try
        {
            int i = 0;
            while (i < argv.Length)
            {
                string raw = argv[i];
                string name = raw;
                string? inline = null;
                int eq = raw.IndexOf('=');
                if (raw.StartsWith("--", StringComparison.Ordinal) && eq > 2)
                {
                    name = raw[..eq];
                    inline = raw[(eq + 1)..];
                    if (inline.Length >= 2 && inline.StartsWith('"') && inline.EndsWith('"'))
                    {
                        inline = inline[1..^1];
                    }
                }

                if (ParseToken(o, argv, raw, name, inline, ref i, positional) == TokenResult.Rest)
                {
                    break;
                }

                i++;
            }
        }
        catch (FormatException ex)
        {
            o.ParseError = ex.Message;
        }

        if (positional.Count > 0 && !o.Provided.Contains("exe"))
        {
            o.TargetExe = positional[0];
            o.Provided.Add("exe");
        }
        if (positional.Count > 1 && !o.Provided.Contains("dll"))
        {
            AddDlls(o.DllFiles, positional[1]);
            o.Provided.Add("dll");
        }
        return o;
    }

    // Options that take a value. Flag options: see OptionsTokenFlags.cs.
    private static TokenResult ParseToken(
        Options o,
        string[] argv,
        string raw,
        string name,
        string? inline,
        ref int i,
        List<string> positional
    )
    {
        switch (name)
        {
            case "--exe":
                o.TargetExe = TakeValue(argv, ref i, inline, name);
                o.Provided.Add("exe");
                return TokenResult.Continue;
            case "--dll":
            {
                // Can be given multiple times; each value may carry more DLLs via ';'.
                string value = TakeValue(argv, ref i, inline, name);
                AddDlls(o.DllFiles, value);
                o.Provided.Add("dll");
                return TokenResult.Continue;
            }
            case "--method":
                o.MethodName = NormalizeMethodName(TakeValue(argv, ref i, inline, name));
                o.Provided.Add("method");
                return TokenResult.Continue;
            case "--bootstrap":
                o.BootstrapName = TakeValue(argv, ref i, inline, name).Trim().Trim('"');
                o.Provided.Add("bootstrap");
                return TokenResult.Continue;
            case "--spoof-parent":
                o.SpoofParent = TakeValue(argv, ref i, inline, name).Trim().Trim('"');
                o.Provided.Add("spoofparent");
                return TokenResult.Continue;
            case "--workdir":
                o.WorkDir = TakeValue(argv, ref i, inline, name);
                o.Provided.Add("workdir");
                return TokenResult.Continue;
            case "--log":
                o.LogFile = TakeValue(argv, ref i, inline, name);
                o.Provided.Add("log");
                return TokenResult.Continue;
            case "--ini":
                o.IniPath = TakeValue(argv, ref i, inline, name);
                o.Provided.Add("ini");
                return TokenResult.Continue;
            case "--ini-map":
                o.IniMapName = TakeValue(argv, ref i, inline, name);
                o.Provided.Add("inimap");
                return TokenResult.Continue;
            case "--pollms":
                o.PollMs = Math.Clamp(ParseInt(TakeValue(argv, ref i, inline, name), name), 10, 5000);
                o.Provided.Add("pollms");
                return TokenResult.Continue;
            case "--linger":
                o.LingerSec = Math.Clamp(ParseInt(TakeValue(argv, ref i, inline, name), name), 0, 3600);
                o.Provided.Add("linger");
                return TokenResult.Continue;
            case "--attach":
                int attachPid = ParseInt(TakeValue(argv, ref i, inline, name), name);
                if (attachPid <= 0)
                {
                    throw new FormatException($"Option '--attach' expects a positive PID (got {attachPid}).");
                }
                o.AttachPid = attachPid;
                o.Provided.Add("attach");
                return TokenResult.Continue;
            case "--expect-creation":
            {
                string rawCreation = TakeValue(argv, ref i, inline, name);
                if (
                    !long.TryParse(
                        rawCreation,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out long expectedCreation
                    )
                    || expectedCreation < 0
                )
                {
                    throw new FormatException(
                        $"Option '--expect-creation' expects a process creation time (FILETIME), got: "
                            + $"'{rawCreation}'."
                    );
                }
                o.AttachCreationTime = expectedCreation;
                o.Provided.Add("expectcreation");
                return TokenResult.Continue;
            }
            case "--inject":
                AddPatterns(o.InjectNames, TakeValue(argv, ref i, inline, name));
                o.Provided.Add("inject");
                return TokenResult.Continue;
            case "--skip":
                AddPatterns(o.SkipNames, TakeValue(argv, ref i, inline, name));
                o.Provided.Add("skip");
                return TokenResult.Continue;
            case "--args":
                if (inline != null)
                {
                    // '--args=<text>': the inline value IS the game command line
                    // verbatim ( everything after '=' ); there is no rest to consume.
                    o.GameArgs = inline;
                    o.Provided.Add("args");
                    return TokenResult.Continue;
                }
                goto case "--";
            case "--":
                ConsumeRest(o, argv, i);
                return TokenResult.Rest;
            default:
                return ParseTokenFlags(o, raw, name, inline, positional);
        }
    }

    private static string TakeValue(string[] argv, ref int i, string? inline, string name)
    {
        if (inline != null)
        {
            return inline;
        }
        if (i + 1 >= argv.Length)
        {
            throw new FormatException($"Option '{name}' expects a value.");
        }
        return argv[++i];
    }

    private static void ConsumeRest(Options o, string[] argv, int i)
    {
        var rest = argv.Skip(i + 1).ToArray();
        o.GameArgs = rest.Length switch
        {
            0 => "",
            1 => rest[0],
            _ => string.Join(" ", rest.Select(Program.QuoteIfNeeded)),
        };
        o.Provided.Add("args");
    }
}
