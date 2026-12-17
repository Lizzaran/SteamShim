using System.Diagnostics;

namespace SteamShim.Loader;

/// <summary>
/// 'steam_appid.txt' next to the target exe: the GoldSrc relaunch-trap guard.
/// Only the move-aside/restore defense for EXISTING files exists
/// ( RemoveSteamAppId ); the AppID itself is delivered through the emulation.
/// Best effort as always: no failure here may abort the launch or the injection.
/// </summary>
internal static class SteamAppIdFile
{
    public const string FileName = "steam_appid.txt";
    private const string BackupExtension = ".steamshim-bak";

    /// <summary>
    /// The deferred helper only ever acts on a fully qualified path whose final
    /// component is steam_appid.txt ( and its .steamshim-bak sibling ). An
    /// arbitrary file name must never be accepted as a restore target.
    /// </summary>
    public static bool IsGuardPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            return Path.IsPathFullyQualified(path)
                && string.Equals(Path.GetFileName(path), FileName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Recovers a leftover .steamshim-bak from a crashed previous loader run:
    /// when the original file is missing but its backup exists, move it back
    /// before this run decides whether to guard the file again.
    /// </summary>
    public static bool TryRecoverBackup(string path, Logger log)
    {
        string file = Path.GetFileName(path);
        try
        {
            if (File.Exists(path) || !File.Exists(path + BackupExtension))
                return false;
            File.Move(path + BackupExtension, path);
            log.Warn($"Recovered leftover backup of '{file}' from a previous loader run and restored it.");
            return true;
        }
        catch (Exception ex)
        {
            log.Warn($"Leftover backup of '{file}' could not be recovered: {ex.Message}");
            return false;
        }
    }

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
            // A leftover backup may be the only copy of the original file: move
            // it to a unique preservation name instead of deleting it.
            string backup = path + BackupExtension;
            if (File.Exists(backup))
            {
                string preserved =
                    backup
                    + "."
                    + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff")
                    + "."
                    + Guid.NewGuid().ToString("N")[..8];
                File.Move(backup, preserved);
                log.Warn($"Existing backup of '{file}' preserved as '{Path.GetFileName(preserved)}'.");
            }
            File.Move(path, backup);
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
            if (!File.Exists(path + BackupExtension))
            {
                return;
            }

            if (File.Exists(path))
            {
                // The game (or Steam) created a new file while running - that one
                // wins, but the backup (the original content) is preserved under
                // a unique name instead of being destroyed.
                string backup = path + BackupExtension;
                string preserved =
                    backup
                    + "."
                    + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff")
                    + "."
                    + Guid.NewGuid().ToString("N")[..8];
                File.Move(backup, preserved);
                log.Info(
                    $"'{file}' was recreated by the game - backup preserved as '{Path.GetFileName(preserved)}', the file stays as the game left it."
                );
                return;
            }

            File.Move(path + BackupExtension, path);
            log.Info($"'{file}' restored after the game exited.");
        }
        catch (Exception ex)
        {
            log.Warn($"'{file}' could not be moved back: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts the same loader executable as a tiny background helper that waits
    /// for the given process to exit and only THEN restores steam_appid.txt.
    /// Used when the loader itself returns while the game is still running
    /// ( --no-wait and --attach ) so the guard is not dropped too early.
    /// </summary>
    public static bool StartDeferredRestore(int pid, string path, Logger log)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                log.Warn(
                    $"'{Path.GetFileName(path)}' cannot be restored in the background: loader path unknown."
                );
                return false;
            }
            if (!IsGuardPath(path))
            {
                log.Warn(
                    $"'{Path.GetFileName(path)}' is not a steam_appid.txt path - refusing the deferred restore."
                );
                return false;
            }
            bool identityKnown = ProcessList.TryGetCreationTime(pid, out long creation);
            if (!identityKnown)
            {
                log.Warn(
                    $"Creation time of PID {pid} is not readable - the deferred restore helper is not started; "
                        + "the file is restored now."
                );
                return false;
            }
            var info = new ProcessStartInfo(exe)
            {
                // Launch detached via the shell so the long-lived helper does
                // not inherit the loader's stdout/stderr pipe ( a caller
                // capturing the loader's output would otherwise stay blocked
                // until the target and helper exit, defeating --no-wait and
                // one-shot --attach ).
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            info.ArgumentList.Add("--restore-appid-after-exit");
            info.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            info.ArgumentList.Add(creation.ToString(System.Globalization.CultureInfo.InvariantCulture));
            info.ArgumentList.Add(path);
            using var helper = Process.Start(info);
            if (helper is null)
            {
                log.Warn($"'{Path.GetFileName(path)}' could not start the deferred restore helper.");
                return false;
            }
            log.Info(
                $"'{Path.GetFileName(path)}' will be restored after PID {pid} exits ( background helper )."
            );
            return true;
        }
        catch (Exception ex)
        {
            log.Warn($"'{Path.GetFileName(path)}' deferred restore could not be started: {ex.Message}");
            return false;
        }
    }
}
