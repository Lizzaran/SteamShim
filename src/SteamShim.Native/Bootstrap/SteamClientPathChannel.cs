using System.Globalization;
using System.Text;

namespace SteamShim;

public static unsafe partial class Native
{
    // R5-O-01 / R5-O-02 coordination channel for the Overlay. The value is
    // "<process id>|<full path of the original steamclient module the shim
    // actually loaded>". The process id ties the value to this process, so a
    // child that inherits the variable cannot match it with its own different
    // id. The path comes from GetModuleFileNameW of the loaded module ( not
    // from the registry string ), so it names exactly the module the Overlay
    // sees in the loader list.
    //
    // The channel is deliberately retained after Steam_Shutdown: the original
    // module and its handle stay loaded for the process lifetime ( wrappers
    // are retained too ), so the value still describes the real loaded client.
    // It is only replaced when a successful load publishes a module; a failed
    // load publishes nothing. Nothing here may throw into the load/attach path.
    internal const string SteamClientPathEnvironmentVariable = "STEAMSHIM_CLIENT_PATH";

    private static readonly object SteamClientPathSync = new();

    /// <summary>
    /// Publishes the full path of <paramref name="module"/> in
    /// <see cref="SteamClientPathEnvironmentVariable"/>. Returns the written
    /// value, or an empty string when the path could not be resolved or the
    /// environment update failed. Callers use the return value to identify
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
            var value = Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "|" + fullPath;
            lock (SteamClientPathSync)
            {
                Environment.SetEnvironmentVariable(SteamClientPathEnvironmentVariable, value);
            }

            return value;
        }
        catch (Exception error)
        {
            DebugLog($"{SteamClientPathEnvironmentVariable}: publish failed ({error.Message}).");
            return "";
        }
    }

    /// <summary>
    /// Removes the channel only when it still carries the value written for a
    /// discarded candidate and no original client handle is published. Keeps
    /// a concurrent successful loader's value and never races its publication.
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
                    || !string.Equals(
                        Environment.GetEnvironmentVariable(SteamClientPathEnvironmentVariable),
                        expectedValue,
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                Environment.SetEnvironmentVariable(SteamClientPathEnvironmentVariable, null);
            }
        }
        catch (Exception error)
        {
            DebugLog($"{SteamClientPathEnvironmentVariable}: clear failed ({error.Message}).");
        }
    }
}
