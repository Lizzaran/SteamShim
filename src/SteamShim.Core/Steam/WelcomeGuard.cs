namespace SteamShim;

/// <summary>Platform surface for the one-time welcome dialog.</summary>
public interface IWelcomePlatform
{
    void ShowWelcome();
}

/// <summary>
/// The one-time welcome: a short auto-closing "SteamShim is active" dialog
/// shown whenever a NEW game build initializes for the first time on this
/// machine. The marker file lives in the per-game data directory
/// ( Public Documents\SteamShim\&lt;RealAppId&gt; ) and stores the target
/// executable's fingerprint ( size + last-write UTC ) - a game update or any
/// other exe change makes the welcome reappear once for that build.
/// The historical guard machinery ( icon hashes, hardware hashes, strict
/// integrity ) was removed together with the original-fix compatibility -
/// only this welcome remains.
/// </summary>
public static class WelcomeGuard
{
    public const string Caption = "SteamShim";
    public const string Message =
        "SteamShim is active.\n" + "This message appears once per game build.\nEnjoy :)";

    private const string MarkerFileName = "welcome.mark";

    public static void RunOnce(string dataDirectory, string targetExePath, IWelcomePlatform platform)
    {
        var marker = Path.Combine(dataDirectory, MarkerFileName);
        var fingerprint = BuildFingerprint(targetExePath);
        try
        {
            if (File.Exists(marker) && File.ReadAllText(marker).Trim() == fingerprint)
            {
                return;
            }
        }
        catch (IOException)
        {
            // An unreadable marker must not block initialization; in the worst
            // case the welcome shows again.
        }

        platform.ShowWelcome();
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(marker, fingerprint);
        }
        catch (IOException)
        {
            // Persistence failure never breaks the game - the welcome may
            // reappear on the next launch, which is acceptable.
        }
    }

    /// <summary>
    /// Cheap build fingerprint of the target executable: size and last-write
    /// UTC. Hashing 50-150 MB game executables on every launch would cost
    /// seconds in the startup path; this pair detects updates ( and modded
    /// or rebuilt exes ) at zero measurable cost.
    /// </summary>
    public static string BuildFingerprint(string targetExePath)
    {
        try
        {
            var info = new FileInfo(targetExePath);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "missing";
        }
        catch (IOException)
        {
            return "missing";
        }
    }
}
