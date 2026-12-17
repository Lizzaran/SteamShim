using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SteamShim.Overlay;

// Resolve flat C functions by capability and retain the loaded module while
// these pointers are reachable. OverlaySession owns the binding and records
// whether the session is host-owned (detach on Stop) or overlay-owned
// (Shutdown on Stop).
internal sealed unsafe partial class SteamClient : ISteamClient
{
    // The Steamworks return codes are independent of our public OverlayResult values.
    private enum InitResult
    {
        Success = 0,
        GenericFailure = 1,
        NoSteamClient = 2,
        VersionMismatch = 3,
    }

    private const string PipeExport = "SteamAPI_GetHSteamPipe";
    private const string UtilitiesPrefix = "SteamAPI_SteamUtils_v";
    private const string OverlayEnabledExport = "SteamAPI_ISteamUtils_IsOverlayEnabled";
    private const string UtilitiesExport011 = UtilitiesPrefix + "011";
    private const string UtilitiesExport010 = UtilitiesPrefix + "010";
    private const string UtilitiesExport012 = UtilitiesPrefix + "012";
    private static int utilitiesTableBuilds;
    private readonly delegate* unmanaged[Cdecl]<int> getPipe;
    private readonly delegate* unmanaged[Cdecl]<byte*, InitResult> initializeFlat;
    private readonly delegate* unmanaged[Cdecl]<byte> initializeLegacy;
    private readonly delegate* unmanaged[Cdecl]<void> shutdown;
    private readonly delegate* unmanaged[Cdecl]<nint> getUtilities;
    private readonly delegate* unmanaged[Cdecl]<nint, byte> isOverlayEnabled;
    private ModuleReference? moduleReference;

    private sealed class ModuleReference : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal ModuleReference(nint module)
            : base(ownsHandle: true) => SetHandle(module);

        protected override bool ReleaseHandle() => FreeLibrary(handle) != 0;
    }

    internal SteamClient(Func<string, nint> resolve)
    {
        nint Require(string name)
        {
            var address = resolve(name);
            return address != 0 ? address : throw new EntryPointNotFoundException(name);
        }

        getPipe = (delegate* unmanaged[Cdecl]<int>)Require(PipeExport);
        isOverlayEnabled = (delegate* unmanaged[Cdecl]<nint, byte>)Require(OverlayEnabledExport);
        // Check the required flat method before looking for a versioned getter.
        getUtilities = (delegate* unmanaged[Cdecl]<nint>)ResolveUtilities(resolve);
        shutdown = (delegate* unmanaged[Cdecl]<void>)resolve("SteamAPI_Shutdown");

        // InitFlat returns an enum (zero means success). The older exports return
        // a C++ bool. SDK 1.58 inlines Init but still exports the legacy InitSafe.
        initializeFlat = (delegate* unmanaged[Cdecl]<byte*, InitResult>)resolve("SteamAPI_InitFlat");
        if (initializeFlat == null)
        {
            var legacy = resolve("SteamAPI_Init");
            initializeLegacy = (delegate* unmanaged[Cdecl]<byte>)(
                legacy != 0 ? legacy : resolve("SteamAPI_InitSafe")
            );
        }
    }

    // Allocation-free probe of the versioned getter, used to classify a
    // loaded but inactive candidate ( R2-O-05 ). The names are built once;
    // per-poll string construction would violate the idle-poll contract.
    private static string[] CreateUtilitiesExports()
    {
        Interlocked.Increment(ref utilitiesTableBuilds);
        var names = new string[990];
        names[0] = UtilitiesPrefix + "011";
        names[1] = UtilitiesPrefix + "010";
        for (int version = 12; version <= 999; version++)
        {
            names[version - 10] = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{UtilitiesPrefix}{version:D3}"
            );
        }
        return names;
    }

    // The 990-name table is only needed when the common getters are missing
    // ( usually a future SDK ). Keeping it in a nested holder makes the first
    // idle classification of a normal SDK build no table at all ( R3-O-03 ).
    private static class UtilitiesNames
    {
        internal static readonly string[] All = CreateUtilitiesExports();
    }

    internal static int UtilitiesTableBuilds => Volatile.Read(ref utilitiesTableBuilds);

    private static nint FindUtilities(nint module)
    {
        foreach (var name in UtilitiesNames.All)
        {
            if (NativeLibrary.TryGetExport(module, name, out var address) && address != 0)
            {
                return address;
            }
        }
        return 0;
    }

    private static nint ResolveUtilities(Func<string, nint> resolve)
    {
        // Prefer a tested getter if a newer SDK also keeps it for compatibility.
        // The returned pointer stays opaque. Only its matching flat C method is used.
        var getter = resolve(UtilitiesPrefix + "011");
        if (getter == 0)
        {
            getter = resolve(UtilitiesPrefix + "010");
        }

        // Future SDKs can skip suffixes. Resolve exactly the three-digit naming
        // scheme once per binding, never on a frame of an active session.
        for (int version = 12; getter == 0 && version <= 999; version++)
        {
            getter = resolve(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{UtilitiesPrefix}{version:D3}"
                )
            );
        }
        return getter != 0 ? getter : throw new EntryPointNotFoundException(UtilitiesPrefix);
    }

    [LibraryImport(
        "kernel32.dll",
        EntryPoint = "GetModuleHandleExW",
        StringMarshalling = StringMarshalling.Utf16
    )]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetModuleHandle(uint flags, string name, out nint module);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FreeLibrary(nint module);

    internal static SteamClient? FromLoadedApi() => BindLoadedApi(requireActive: false);

    internal static SteamClient? FromActiveApi() => BindLoadedApi(requireActive: true);

    private static SteamClient? BindLoadedApi(bool requireActive)
    {
        // GetModuleHandleEx only adds a reference without loading: hold it
        // before reading exports so a parallel unload cannot invalidate the
        // pointers. The locator also finds renamed steam_api modules.
        var module = SteamApiLocator.FindSteamApiModule();
        if (module == 0)
        {
            return null;
        }

        var alternatives = new SteamApiLocator.AlternativeModuleEnumerator(module);
        try
        {
            return BindCandidates(requireActive, module, ref alternatives, static (candidate, active) =>
                BindModule(candidate, active)
            );
        }
        finally
        {
            // Unyielded alternatives were never pinned; only the module
            // snapshot handle needs deterministic release.
            alternatives.Dispose();
        }
    }

    // Candidate coordination is shared by the production locator and the
    // offline binding tests. Every handle passed to the binder is consumed
    // there ( transferred into the binding, or released on every failure );
    // the enumerator only pins candidates that are actually reached.
    internal static SteamClient? BindCandidates<TAlternatives>(
        bool requireActive,
        nint first,
        ref TAlternatives alternatives,
        Func<nint, bool, SteamClient?> bind
    )
        where TAlternatives : struct, ISteamApiModuleAlternatives
    {
        return requireActive
            ? BindActiveCandidates(first, ref alternatives, bind)
            : BindAvailableCandidates(first, ref alternatives, bind);
    }

    private static SteamClient? BindActiveCandidates<TAlternatives>(
        nint first,
        ref TAlternatives alternatives,
        Func<nint, bool, SteamClient?> bind
    )
        where TAlternatives : struct, ISteamApiModuleAlternatives
    {
        EntryPointNotFoundException? failure = null;
        bool sawInactive = false;
        nint candidate = first;
        while (true)
        {
            try
            {
                if (bind(candidate, true) is { } bound)
                {
                    return bound;
                }
                // Pipe 0 is "loaded but not active", not a failed candidate.
                sawInactive = true;
            }
            catch (EntryPointNotFoundException error)
            {
                failure ??= error;
            }

            if (!alternatives.MoveNext(out candidate))
            {
                break;
            }
        }

        // A real SDK without an active pipe means NotInitialized ( -9 ), even
        // when other candidates were decoys without the required exports.
        if (sawInactive)
        {
            return null;
        }
        if (failure is not null)
        {
            throw failure;
        }
        return null;
    }

    private static SteamClient? BindAvailableCandidates<TAlternatives>(
        nint first,
        ref TAlternatives alternatives,
        Func<nint, bool, SteamClient?> bind
    )
        where TAlternatives : struct, ISteamApiModuleAlternatives
    {
        EntryPointNotFoundException? failure = null;
        SteamClient? fallback = null;
        nint candidate = first;
        while (true)
        {
            SteamClient? client;
            try
            {
                client = bind(candidate, false);
            }
            catch (EntryPointNotFoundException error)
            {
                failure ??= error;
                client = null;
            }

            if (client is not null)
            {
                int pipe;
                try
                {
                    pipe = client.CurrentPipe;
                }
                catch
                {
                    client.Dispose();
                    throw;
                }

                // Initialize must attach to the game's active session if one
                // exists, even when the first bindable module is inactive.
                if (pipe != 0)
                {
                    if (fallback is not null && !ReferenceEquals(fallback, client))
                    {
                        fallback.Dispose();
                    }
                    return client;
                }
                if (fallback is null)
                {
                    fallback = client;
                }
                else if (!ReferenceEquals(fallback, client))
                {
                    client.Dispose();
                }
            }

            if (!alternatives.MoveNext(out candidate))
            {
                break;
            }
        }

        if (fallback is not null)
        {
            return fallback;
        }
        if (failure is not null)
        {
            throw failure;
        }
        return null;
    }

    private static SteamClient? BindModule(nint module, bool requireActive)
    {
        bool transferred = false;
        try
        {
            // Idle polling must neither allocate a binding nor initialize Steam.
            if (requireActive)
            {
                if (!NativeLibrary.TryGetExport(module, PipeExport, out var pipe))
                {
                    throw new EntryPointNotFoundException(PipeExport);
                }
                if (((delegate* unmanaged[Cdecl]<int>)pipe)() == 0)
                {
                    // Only a complete SDK export set counts as a loaded but
                    // inactive candidate; a decoy that merely exports the pipe
                    // getter must not become NotInitialized.
                    RequireQueryExports(module);
                    return null;
                }
            }

            var client = CreateBinding(module);
            client.moduleReference = new ModuleReference(module);
            transferred = true;
            return client;
        }
        finally
        {
            if (!transferred)
            {
                FreeLibrary(module);
            }
        }
    }

    private static void RequireQueryExports(nint module)
    {
        if (!NativeLibrary.TryGetExport(module, OverlayEnabledExport, out _))
        {
            throw new EntryPointNotFoundException(OverlayEnabledExport);
        }
        if (
            !NativeLibrary.TryGetExport(module, UtilitiesExport011, out _)
            && !NativeLibrary.TryGetExport(module, UtilitiesExport010, out _)
            && !NativeLibrary.TryGetExport(module, UtilitiesExport012, out _)
            && FindUtilities(module) == 0
        )
        {
            throw new EntryPointNotFoundException(UtilitiesPrefix);
        }
    }

    // Keep the resolver closure out of the idle polling path.
    private static SteamClient CreateBinding(nint module) =>
        new(name => NativeLibrary.TryGetExport(module, name, out var address) ? address : 0);

    public int CurrentPipe
    {
        get
        {
            try
            {
                return getPipe();
            }
            finally
            {
                GC.KeepAlive(moduleReference);
            }
        }
    }

    public OverlayResult Initialize()
    {
        try
        {
            return InitializeCore();
        }
        finally
        {
            GC.KeepAlive(moduleReference);
        }
    }

    private OverlayResult InitializeCore()
    {
        // An existing game session only needs the query exports. Never create
        // our own session unless it can also be shut down.
        if (shutdown == null || (initializeFlat == null && initializeLegacy == null))
        {
            return OverlayResult.IncompatibleApi;
        }
        if (initializeFlat == null)
        {
            return initializeLegacy() != 0 ? OverlayResult.Ok : OverlayResult.InitializationFailed;
        }
        return initializeFlat(null) switch
        {
            InitResult.Success => OverlayResult.Ok,
            InitResult.NoSteamClient => OverlayResult.SteamNotRunning,
            InitResult.VersionMismatch => OverlayResult.IncompatibleApi,
            _ => OverlayResult.InitializationFailed,
        };
    }

    public OverlayResult CheckOverlay()
    {
        try
        {
            var utilities = getUtilities();
            if (utilities == 0)
            {
                return OverlayResult.UtilitiesUnavailable;
            }

            return isOverlayEnabled(utilities) != 0 ? OverlayResult.Enabled : OverlayResult.Ok;
        }
        finally
        {
            GC.KeepAlive(moduleReference);
        }
    }

    public void Shutdown()
    {
        try
        {
            if (shutdown != null)
            {
                shutdown();
            }
        }
        finally
        {
            GC.KeepAlive(moduleReference);
        }
    }

    // Deterministic release of the pinned module reference; the session owns
    // the binding and disposes it when a connection is replaced or stopped.
    public void Dispose()
    {
        var reference = moduleReference;
        moduleReference = null;
        reference?.Dispose();
    }
}
