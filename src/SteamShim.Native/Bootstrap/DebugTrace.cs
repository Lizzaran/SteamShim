namespace SteamShim;

public static unsafe partial class Native
{
    private static readonly object DebugLogLock = new();

    /// <summary>
    /// Optional debug output to the file named by SHIM_DEBUG_LOG (inherited by
    /// child processes, e.g. when the loader starts the game). Without the
    /// variable this is a no-op; the tracing helper must never disturb the
    /// process under any circumstances.
    /// </summary>
    internal static void DebugLog(string message)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("SHIM_DEBUG_LOG");
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            lock (DebugLogLock)
            {
                File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
            }
        }
        catch
        {
            // The debug helper must never crash.
        }
    }
}
