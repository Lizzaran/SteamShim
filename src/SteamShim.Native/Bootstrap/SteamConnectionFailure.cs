namespace SteamShim;

public static unsafe partial class Native
{
    internal const string SteamConnectionFailureTitle = "Steam connection failed";
    internal const string SteamConnectionFailureMessage =
        "Steam connection failed. Make sure Steam is running and signed in, then launch the game again.";

    // Test seam: production leaves this null. Tests replace it to observe a
    // failed connection without showing the blocking dialog or exiting the host.
    internal static Action<string>? SteamConnectionFailureOverride { get; set; }

    internal static void AttachSteamConnectionHandler(FixRuntime runtime)
    {
        runtime.Connection.Failed += OnSteamConnectionFailed;
    }

    private static void OnSteamConnectionFailed(string operation)
    {
        DebugLog($"Steam connection failed ({operation}).");
        if (SteamConnectionFailureOverride is { } report)
        {
            report(operation);
            return;
        }

        // Keep this visible for automated runs too: STEAMSHIM_QUIET is
        // intentionally not consulted. The blocking dialog keeps the message
        // open until acknowledged; only then does the game process exit.
        // Hide the game's own windows first so it is visibly closed while the
        // error remains on screen.
        HideCurrentProcessWindows();
        _ = MessageBoxW(
            0,
            SteamConnectionFailureMessage,
            SteamConnectionFailureTitle,
            MessageBoxIconError | MessageBoxTopmost
        );
        ExitProcess(1);
    }

    private const uint MessageBoxIconError = 0x10;
    private const uint MessageBoxTopmost = 0x40000;
}
