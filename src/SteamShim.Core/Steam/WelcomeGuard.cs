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
/// ( %LOCALAPPDATA%\SteamShim\&lt;RealAppId&gt; ) and stores the target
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
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            platform.ShowWelcome();
            return;
        }

        var marker = Path.Combine(dataDirectory, MarkerFileName);
        var fingerprint = BuildFingerprint(targetExePath);
        try
        {
            if (File.ReadAllText(marker).Trim() == fingerprint)
            {
                return;
            }
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // A first visit has no marker yet.
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            // Read and write permissions are independent. Keep an unreadable marker intact.
            platform.ShowWelcome();
            return;
        }

        platform.ShowWelcome();
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(marker, fingerprint);
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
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
            // An empty path ( Environment.ProcessPath can be null ) would throw
            // ArgumentException - treat it like a missing file.
            if (string.IsNullOrEmpty(targetExePath))
            {
                return "missing";
            }

            var info = new FileInfo(targetExePath);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "missing";
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "missing";
        }
    }
}
