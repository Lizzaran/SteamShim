using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // MinHook status MH_ERROR_DISABLED: the hook was already disabled, so its
    // target has the original bytes anyway.
    private const int MinHookErrorDisabled = 6;

    // The published trampoline is only ever written after MH_EnableHook
    // succeeded, and a published hook/trampoline is never removed. Readers
    // take the same short lock around the published-pointer read so they can
    // never observe a trampoline while it is being installed or torn down.
    private static readonly object CreateInterfaceRedirectSync = new();
    private static readonly object RedirectRetirementGate = new();
    private static nint originalSteamClientCreateInterface;
    private static bool clientCreateInterfaceHookInstalled;
    private static bool redirectHooksRetired;

    // Test seams for the hook installation and reader race tests. Production
    // never sets them; the target override supplies the unredirected client
    // entry when the test host has no real steamclient module.
    internal static nint UnredirectedCreateInterfaceTargetOverride { get; set; }
    internal static Func<nint, nint, nint, int>? CreateClientHookOverride { get; set; }
    internal static Func<nint, int>? EnableClientHookOverride { get; set; }
    internal static Func<nint, int>? RemoveClientHookOverride { get; set; }
    internal static Func<nint, int>? DisableRedirectHookOverride { get; set; }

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
            lock (CreateInterfaceRedirectSync)
            {
                var original = Volatile.Read(ref originalSteamClientCreateInterface);
                if (original != 0)
                {
                    return original;
                }
            }

            // Not published yet: fall back to the unredirected client entry.
            // Once the hook is active the published trampoline is returned
            // above; a caller that resolved the raw entry just before the
            // publication still reaches the detour, which routes back into the
            // shim and then resolves the trampoline.
            if (UnredirectedCreateInterfaceTargetOverride != 0)
            {
                return UnredirectedCreateInterfaceTargetOverride;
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
        if (Runtime?.Configuration.HideModule != true || Volatile.Read(ref redirectHooksRetired))
        {
            return;
        }

        // A concurrent retirement attempt returns without blocking: this can
        // run on a loader-lock constrained thread. Every unfinished state is
        // retryable from the next CreateInterface hand-off.
        if (!Monitor.TryEnter(RedirectRetirementGate))
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref redirectHooksRetired))
            {
                return;
            }

            if (
                !Volatile.Read(ref clientCreateInterfaceHookInstalled)
                && !InstallClientCreateInterfaceRedirect(out var hookError)
            )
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

            Volatile.Write(ref redirectHooksRetired, true);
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
        finally
        {
            // Early returns, install/disable failures and exceptions must all
            // release the gate so a later hand-off on another thread can retry.
            Monitor.Exit(RedirectRetirementGate);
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

        lock (CreateInterfaceRedirectSync)
        {
            if (clientCreateInterfaceHookInstalled)
            {
                return true;
            }

            nint trampoline = 0;
            var status = CreateClientHook(
                target,
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint>)&ClientCreateInterfaceRedirect,
                &trampoline
            );
            if (status != 0)
            {
                error = $"MH_CreateHook steamclient!CreateInterface: {status}";
                return false;
            }

            if (trampoline == 0)
            {
                var removeStatus = RemoveClientHook(target);
                error =
                    "MH_CreateHook steamclient!CreateInterface returned no trampoline"
                    + (removeStatus != 0 ? $" (cleanup MH_RemoveHook: {removeStatus})" : "");
                return false;
            }

            // Enable under the lock. Readers that already obtained the raw
            // target fall back to it; the trampoline stays private until the
            // hook is fully active, so no reader can observe a trampoline that
            // belongs to a failed or partially installed hook. On failure the
            // hook is removed again while the trampoline is still unpublished.
            status = EnableClientHook(target);
            if (status != 0)
            {
                var removeStatus = RemoveClientHook(target);
                error =
                    $"MH_EnableHook steamclient!CreateInterface: {status}"
                    + (removeStatus != 0 ? $" (cleanup MH_RemoveHook: {removeStatus})" : "");
                return false;
            }

            Volatile.Write(ref originalSteamClientCreateInterface, trampoline);
            clientCreateInterfaceHookInstalled = true;
            DebugLog(
                "HideModule: real-client CreateInterface hook enabled; trampoline published after enable."
            );
            return true;
        }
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
        var disableOverride = DisableRedirectHookOverride;
        foreach (var (moduleName, exportName) in targets)
        {
            try
            {
                var module = NativeLibrary.Load(moduleName);
                var target = NativeLibrary.GetExport(module, exportName);
                var status = disableOverride is { } disable ? disable(target) : MH_DisableHook(target);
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

    private static int CreateClientHook(nint target, nint detour, nint* original)
    {
        return CreateClientHookOverride is { } create
            ? create(target, detour, (nint)original)
            : MH_CreateHook(target, detour, original);
    }

    private static int EnableClientHook(nint target)
    {
        return EnableClientHookOverride is { } enable ? enable(target) : MH_EnableHook(target);
    }

    private static int RemoveClientHook(nint target)
    {
        return RemoveClientHookOverride is { } remove ? remove(target) : MH_RemoveHook(target);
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
