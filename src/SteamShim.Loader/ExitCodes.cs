namespace SteamShim.Loader;

/// <summary>
/// Exit codes shared between Program, the watch loop and the debug loop ( the
/// same values the --help text documents ). Exit 4 is returned for a failed
/// direct injection, a failed verification and - in watch/debug mode - when
/// injection attempts happened and ALL of them failed.
/// </summary>
internal static class ExitCodes
{
    public const int Ok = 0;
    public const int Usage = 2;
    public const int LaunchError = 3;
    public const int InjectError = 4;
    public const int Unexpected = 99;

    internal static int ForInjectionAttempts(
        Logger log,
        int attempts,
        int completed,
        int failures,
        uint rootExitCode
    )
    {
        if (attempts > 0 && completed == attempts && failures == attempts)
        {
            log.Error($"All {attempts} injection attempt(s) failed - reporting exit code 4.");
            return InjectError;
        }
        return unchecked((int)rootExitCode);
    }
}
