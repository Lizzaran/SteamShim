using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // MinHook status MH_ERROR_DISABLED: the hook was already disabled, so its
    // target has the original bytes anyway.
    private const int MinHookErrorDisabled = 6;

    private static int redirectRetirementState;
    private static int redirectHooksRetired;
    private static int clientCreateInterfaceRedirected;
    private static nint originalSteamClientCreateInterface;

    /// <summary>
    /// True when the LoadLibrary/registry redirect hooks were retired after
    /// the client hand-off.
    /// </summary>
    internal static bool RedirectHooksRetired => Volatile.Read(ref redirectHooksRetired) != 0;

    internal static bool RedirectRetirementAttempted => Volatile.Read(ref redirectRetirementState) != 0;

    /// <summary>
    /// True while the real client's CreateInterface entry is redirected to
    /// the shim for late lookups and re-initialisation.
    /// </summary>
    internal static bool ClientCreateInterfaceRedirected =>
        Volatile.Read(ref clientCreateInterfaceRedirected) != 0;

    /// <summary>
    /// Resolves an export of the original steamclient. For CreateInterface
    /// this returns the original function (or its MinHook trampoline once the
    /// client redirect is active), never the redirected entry: the shim's own
    /// CreateInterface forwarding and flat-API helpers must reach the real
    /// client instead of calling back into the shim forever.
    /// </summary>
    internal static nint GetSteamClientExportUnredirected(string exportName)
    {
        if (exportName == "CreateInterface")
        {
            var original = Volatile.Read(ref originalSteamClientCreateInterface);
            if (original != 0)
            {
                return original;
            }
        }

        var previousBypass = bypassRegistryHooks;
        bypassRegistryHooks = true;
        try
        {
            return NativeLibrary.GetExport(steamClientHandle, exportName);
        }
        finally
        {
            bypassRegistryHooks = previousBypass;
        }
    }

    /// <summary>
    /// HideModule hook retirement. The LoadLibrary/registry redirect hooks are
    /// only needed until the game's steam_api performed its first client
    /// hand-off: the handle it caches is the shim, and this first
    /// CreateInterface call proves that. After that hand-off the hooks are
    /// retired so a later LoadLibrary("steamclient64.dll") returns the already
    /// loaded Valve-signed client again, exactly like GetModuleHandle does.
    ///
    /// Re-initialisation and late lookups must keep reaching the shim. Before
    /// retiring anything, the real client's CreateInterface function is hooked
    /// (MinHook with an original trampoline). That is a targeted redirect on a
    /// non-systemic, unaudited client function; the trampoline is what the
    /// shim's internal forwarding uses. If the client hook cannot be installed,
    /// the LoadLibrary/registry hooks stay active and the affected aspect is
    /// recorded - there is no global GetProcAddress fallback.
    /// </summary>
    internal static void RetireRedirectHooksWhenHidden()
    {
        if (Runtime?.Configuration.HideModule != true)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref redirectRetirementState, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (!InstallClientCreateInterfaceRedirect(out var hookError))
            {
                DebugLog(
                    $"HideModule: real-client CreateInterface redirect could not be installed ({hookError}); "
                        + "keeping the LoadLibrary/registry redirect hooks active."
                );
                RecordError(
                    new IOException(
                        $"HideModule: real-client CreateInterface redirect could not be installed: {hookError}"
                    )
                );
                return;
            }

            if (!DisableRedirectHooks(out var disableError))
            {
                DebugLog(
                    $"HideModule: redirect hooks could not all be retired ({disableError}); "
                        + "real-client CreateInterface stays redirected to the shim."
                );
                RecordError(
                    new IOException(
                        $"HideModule: LoadLibrary/registry redirect hook retirement incomplete: {disableError}"
                    )
                );
                return;
            }

            Volatile.Write(ref redirectHooksRetired, 1);
            DebugLog(
                "HideModule: LoadLibrary/registry redirect hooks retired after the client hand-off; "
                    + "the real client's CreateInterface export is redirected to the shim via an inline hook "
                    + "on that non-systemic client function (trampoline kept for internal forwarding)."
            );
        }
        catch (Exception error)
        {
            DebugLog(
                $"HideModule: redirect hook retirement failed ({error.Message}); keeping the existing redirect hooks."
            );
            RecordError(error);
        }
    }

    private static bool InstallClientCreateInterfaceRedirect(out string error)
    {
        error = "";
        var client = Volatile.Read(ref steamClientHandle);
        if (client == 0)
        {
            error = "real client handle is unavailable";
            return false;
        }

        var target = GetSteamClientExportUnredirected("CreateInterface");
        if (target == 0)
        {
            error = "real client CreateInterface export is unavailable";
            return false;
        }

        nint trampoline = 0;
        var status = MH_CreateHook(
            target,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint>)&ClientCreateInterfaceRedirect,
            &trampoline
        );
        if (status != 0)
        {
            error = $"MH_CreateHook steamclient!CreateInterface: {status}";
            return false;
        }

        // Publish the trampoline before the hook becomes reachable: the
        // shim's own forwarding must never re-enter the detour.
        Volatile.Write(ref originalSteamClientCreateInterface, trampoline);
        status = MH_EnableHook(target);
        if (status != 0)
        {
            _ = MH_RemoveHook(target);
            Volatile.Write(ref originalSteamClientCreateInterface, 0);
            error = $"MH_EnableHook steamclient!CreateInterface: {status}";
            return false;
        }

        Volatile.Write(ref clientCreateInterfaceRedirected, 1);
        return true;
    }

    private static bool DisableRedirectHooks(out string error)
    {
        (string Module, string Name)[] targets =
        [
            ("kernel32.dll", "LoadLibraryW"),
            ("kernel32.dll", "LoadLibraryA"),
            ("kernel32.dll", "LoadLibraryExW"),
            ("kernel32.dll", "LoadLibraryExA"),
            ("advapi32.dll", "RegQueryValueExW"),
            ("advapi32.dll", "RegQueryValueExA"),
            ("advapi32.dll", "RegGetValueW"),
            ("advapi32.dll", "RegGetValueA"),
        ];
        var failures = new List<string>();
        foreach (var (moduleName, exportName) in targets)
        {
            try
            {
                var module = NativeLibrary.Load(moduleName);
                var target = NativeLibrary.GetExport(module, exportName);
                var status = MH_DisableHook(target);
                if (status != 0 && status != MinHookErrorDisabled)
                {
                    failures.Add($"{moduleName}!{exportName}={status}");
                }
            }
            catch (Exception failure)
            {
                failures.Add($"{moduleName}!{exportName}: {failure.Message}");
            }
        }

        error = string.Join(", ", failures);
        return failures.Count == 0;
    }

    /// <summary>
    /// Detour for the real client's CreateInterface once the LoadLibrary
    /// redirect is gone. Late GetProcAddress(CreateInterface) lookups and
    /// SteamAPI_Shutdown/Init re-initialisation land here and receive the
    /// shim's wrapped interface. The shim's own internal forwarding resolves
    /// the trampoline directly ( GetSteamClientExportUnredirected ) and never
    /// passes through this detour, so there is no recursion.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ClientCreateInterfaceRedirect(nint version, nint returnCode)
    {
        DebugLog("HideModule: real-client CreateInterface hook -> shim CreateInterface.");
        var shimCreateInterface = (delegate* unmanaged[Cdecl]<nint, nint, nint>)&CreateInterface;
        return shimCreateInterface(version, returnCode);
    }
}
