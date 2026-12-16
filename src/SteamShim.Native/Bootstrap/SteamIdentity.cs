using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SteamShim;

public static unsafe partial class Native
{
    /// <summary>
    /// Real Steam account name as the persona fallback: the client only
    /// returns the persona name in a properly logged-on context. In our fake
    /// user context it yields NULL - so we read the name of the locally
    /// logged-on Steam instance ( loginusers.vdf, then the registry ).
    /// Failure-tolerant: never throws, always returns a name.
    /// </summary>
    internal static string ResolveSteamAccountName()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (steam?.GetValue("SteamPath") is string steamPath && steamPath.Length > 0)
                {
                    var vdfPath = Path.Combine(steamPath.Replace('/', '\\'), "config", "loginusers.vdf");
                    var account = ReadMostRecentAccountName(vdfPath);
                    if (!string.IsNullOrEmpty(account))
                    {
                        return account;
                    }
                }

                if (steam?.GetValue("AutoLoginUser") is string autoLogin && autoLogin.Length > 0)
                {
                    return autoLogin;
                }
            }
            catch (Exception error)
            {
                DebugLog($"Persona fallback failed: {error.Message}");
            }
        }

        return "Player";
    }

    /// <summary>
    /// Minimal VDF reader for config/loginusers.vdf: returns the AccountName of
    /// the block with MostRecent="1", otherwise the first AccountName.
    /// </summary>
    private static string? ReadMostRecentAccountName(string vdfPath)
    {
        if (!File.Exists(vdfPath))
        {
            return null;
        }

        string? currentAccount = null;
        bool currentMostRecent = false;
        string? firstAccount = null;
        string? mostRecentAccount = null;
        foreach (var raw in File.ReadLines(vdfPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '"')
            {
                continue;
            }

            var parts = line.Split('"');
            if (parts.Length >= 4)
            {
                var key = parts[1];
                var value = parts[3];
                if (key == "AccountName")
                {
                    currentAccount = value;
                    firstAccount ??= value;
                }
                else if (key == "MostRecent" && value == "1")
                {
                    currentMostRecent = true;
                }
            }
            else if (parts.Length == 3)
            {
                // A quoted id WITHOUT a value opens the next user block:
                // close the previous one here. The old reader keyed the
                // block boundary on a "SteamID" key/value pair, which never
                // matches the real file layout - a MostRecent flag outside
                // the LAST block was lost and the wrong account won.
                if (currentMostRecent && !string.IsNullOrEmpty(currentAccount))
                {
                    mostRecentAccount ??= currentAccount;
                }

                currentAccount = null;
                currentMostRecent = false;
            }
        }

        if (currentMostRecent && !string.IsNullOrEmpty(currentAccount))
        {
            mostRecentAccount ??= currentAccount;
        }

        return mostRecentAccount ?? firstAccount;
    }
}
