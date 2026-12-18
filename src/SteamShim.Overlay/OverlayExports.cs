using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim.Overlay;

internal static class OverlayExports
{
    private static readonly OverlaySession Session = new();

    // Cdecl on BOTH architectures: the plain C header declares no convention
    // ( C default = cdecl ) and OverlayHost casts the exports to cdecl. On
    // x86 the UnmanagedCallersOnly default would be stdcall - a callee-pop
    // mismatch that corrupts the stack for every argument-carrying export.
    [UnmanagedCallersOnly(
        EntryPoint = "SteamShimOverlay_CheckInstallation",
        CallConvs = [typeof(CallConvCdecl)]
    )]
    internal static int CheckInstallation() => Invoke(OverlayInstallation.Check, nameof(CheckInstallation));

    [UnmanagedCallersOnly(EntryPoint = "SteamShimOverlay_StartRenderer", CallConvs = [typeof(CallConvCdecl)])]
    internal static int StartRenderer() => Invoke(OverlayInstallation.StartRenderer, nameof(StartRenderer));

    [UnmanagedCallersOnly(EntryPoint = "SteamShimOverlay_Initialize", CallConvs = [typeof(CallConvCdecl)])]
    internal static int Initialize() => Invoke(StartSession, nameof(Initialize));

    [UnmanagedCallersOnly(EntryPoint = "SteamShimOverlay_IsEnabled", CallConvs = [typeof(CallConvCdecl)])]
    internal static int IsEnabled() =>
        Invoke(static () => Session.CheckOverlay(SteamClient.FromActiveApi), nameof(IsEnabled));

    [UnmanagedCallersOnly(EntryPoint = "SteamShimOverlay_Shutdown", CallConvs = [typeof(CallConvCdecl)])]
    internal static int Shutdown() => Invoke(static () => Session.Stop(), nameof(Shutdown));

    // Explicit, unnamed channel for the resolved original-client path. The
    // path is UTF-8 ( length in bytes, no terminator required ); length 0
    // clears it. Invalid input leaves the previous authenticated path intact.
    [UnmanagedCallersOnly(
        EntryPoint = "SteamShimOverlay_SetAuthenticatedClient",
        CallConvs = [typeof(CallConvCdecl)]
    )]
    internal static int SetAuthenticatedClient(nint path, int length) =>
        OverlayClientChannel.TrySet(path, length)
            ? (int)OverlayResult.Ok
            : (int)OverlayResult.ClientPathInvalid;

    [UnmanagedCallersOnly(EntryPoint = "SteamShimOverlay_GetLastError", CallConvs = [typeof(CallConvCdecl)])]
    internal static int GetLastError(nint buffer, int capacity)
    {
        try
        {
            return OverlayDiagnostics.Copy(buffer, capacity);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static OverlayResult StartSession()
    {
        var client = SteamClient.FromLoadedApi();
        return client is null ? OverlayResult.ApiNotLoaded : Session.Start(client);
    }

    internal static int Invoke(Func<OverlayResult> operation, string name)
    {
        try
        {
            OverlayDiagnostics.Clear();
            var result = operation();
            if ((int)result < 0)
            {
                OverlayDiagnostics.Report(name, result);
            }
            return (int)result;
        }
        catch (EntryPointNotFoundException error)
        {
            OverlayDiagnostics.Report(name, OverlayResult.IncompatibleApi, error);
            return (int)OverlayResult.IncompatibleApi;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            OverlayDiagnostics.Report(name, OverlayResult.InitializationFailed, error);
            return (int)OverlayResult.InitializationFailed;
        }
        catch (Exception error)
        {
            // Managed exceptions cannot cross the native API boundary.
            OverlayDiagnostics.Report(name, OverlayResult.UnexpectedError, error);
            return (int)OverlayResult.UnexpectedError;
        }
    }
}
