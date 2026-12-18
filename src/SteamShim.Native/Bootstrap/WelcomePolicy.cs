namespace SteamShim;

public static unsafe partial class Native
{
    /// <summary>
    /// The one-time welcome dialog and its marker are a product-visible trace.
    /// HideModule suppresses both by default; without HideModule the historical
    /// per-build welcome behavior is unchanged. No environment marker is
    /// consulted or set here.
    /// </summary>
    internal static void RunWelcomeForConfiguration(
        FixConfiguration configuration,
        string dataDirectory,
        string executablePath,
        IWelcomePlatform platform
    )
    {
        if (configuration.HideModule)
        {
            return;
        }
        WelcomeGuard.RunOnce(dataDirectory, executablePath, platform);
    }
}
