using System.Text;

namespace SteamShim;

public static unsafe partial class Native
{
    // In-process coordination channel for the Overlay. The value is the full
    // path of the original steamclient module the shim actually loaded (from
    // GetModuleFileNameW, not from the registry string). No environment
    // variable and no named object: OverlayHost hands the path to the Overlay
    // through its explicit SteamShimOverlay_SetAuthenticatedClient export.
    //
    // The channel is deliberately retained after Steam_Shutdown: the original
    // module and its handle stay loaded for the process lifetime ( wrappers
    // are retained too ), so the value still describes the real loaded client.
    // It is only replaced when a successful load publishes a module; a failed
    // load publishes nothing. Nothing here may throw into the load/attach path.
    private static readonly object SteamClientPathSync = new();
    private static string publishedSteamClientPath = "";

    internal static string PublishedSteamClientPath
    {
        get
        {
            lock (SteamClientPathSync)
            {
                return publishedSteamClientPath;
            }
        }
    }

    /// <summary>
    /// Publishes the full path of <paramref name="module"/> in the in-process
    /// Overlay channel. Returns the written value, or an empty string when the
    /// path could not be resolved. Callers use the return value to identify
    /// their own candidate when a concurrent publication wins.
    /// </summary>
    private static string PublishSteamClientPath(nint module)
    {
        try
        {
            if (module == 0)
            {
                return "";
            }

            var buffer = new StringBuilder(ModulePathCapacity);
            var length = GetModuleFileNameW(module, buffer, buffer.Capacity);
            if (length == 0 || length >= buffer.Capacity)
            {
                return "";
            }

            var fullPath = Path.GetFullPath(buffer.ToString(0, (int)length));
            lock (SteamClientPathSync)
            {
                publishedSteamClientPath = fullPath;
            }

            return fullPath;
        }
        catch (Exception error)
        {
            DebugLog($"Steam client path channel: publish failed ({error.Message}).");
            return "";
        }
    }

    /// <summary>
    /// Clears the channel only when it still carries the value written for a
    /// discarded candidate and no original client handle is published. Keeps a
    /// concurrent successful loader's value and never races its publication.
    /// </summary>
    private static void ClearSteamClientPathIfMatches(string expectedValue)
    {
        if (string.IsNullOrEmpty(expectedValue))
        {
            return;
        }

        try
        {
            lock (SteamClientPathSync)
            {
                if (
                    Volatile.Read(ref steamClientHandle) != 0
                    || !string.Equals(publishedSteamClientPath, expectedValue, StringComparison.Ordinal)
                )
                {
                    return;
                }

                publishedSteamClientPath = "";
            }
        }
        catch (Exception error)
        {
            DebugLog($"Steam client path channel: clear failed ({error.Message}).");
        }
    }
}
