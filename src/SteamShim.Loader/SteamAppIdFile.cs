namespace SteamShim.Loader;

/// <summary>
/// 'steam_appid.txt' next to the target exe: the GoldSrc relaunch-trap guard.
/// The historical write option ( SteamAppIdFile ) was removed - under loader
/// injection it was a no-op ( shipped files exist anyway ) and the AppID is
/// delivered through the emulation. Only the move-aside/restore defense for
/// EXISTING files remains ( RemoveSteamAppId ). Best effort as always: no
/// failure here may abort the launch or the injection.
/// </summary>
internal static class SteamAppIdFile
{
    public const string FileName = "steam_appid.txt";

    /// <summary>
    /// GoldSrc trap: an ALREADY EXISTING 'steam_appid.txt' triggers
    /// SteamAPI_RestartAppIfNecessary in the real Steam SDK - Steam then starts
    /// the game NEW (via Steam, without our emulation), or fails with an error
    /// message for a game that is not owned. With RemoveSteamAppId=true the
    /// loader moves an existing file aside BEFORE the start and restores it
    /// afterwards (the shipped state is preserved). Best effort as always.
    /// </summary>
    public static bool TryMoveAway(string path, Logger log)
    {
        string file = Path.GetFileName(path);
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            // A leftover '.ofbak' ( crash, power loss, a previous run that could
            // not restore ) must not block the new attempt: it is replaced.
            if (File.Exists(path + ".ofbak"))
            {
                File.Delete(path + ".ofbak");
            }
            File.Move(path, path + ".ofbak");
            log.Info(
                $"Existing '{file}' moved aside (GoldSrc relaunch trap) - will be moved back after the game exits."
            );
            return true;
        }
        catch (Exception ex)
        {
            log.Warn($"'{file}' could not be moved aside: {ex.Message}");
            return false;
        }
    }

    /// <summary>Restores a file that was moved aside by TryMoveAway.</summary>
    public static void TryMoveBack(string path, Logger log)
    {
        string file = Path.GetFileName(path);
        try
        {
            if (!File.Exists(path + ".ofbak"))
            {
                return;
            }

            if (File.Exists(path))
            {
                // The game (or Steam) created a new file while running - that one
                // wins, our backup is discarded.
                File.Delete(path + ".ofbak");
                log.Info(
                    $"'{file}' was recreated by the game - backup discarded, the file stays as the game left it."
                );
                return;
            }

            File.Move(path + ".ofbak", path);
            log.Info($"'{file}' restored after the game exited.");
        }
        catch (Exception ex)
        {
            log.Warn($"'{file}' could not be moved back: {ex.Message}");
        }
    }
}
