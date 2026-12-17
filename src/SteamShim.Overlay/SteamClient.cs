using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SteamShim.Overlay;

// Resolve flat C functions by capability and retain the loaded module while
// these pointers are reachable. The host remains responsible for its session.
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
        isOverlayEnabled = (delegate* unmanaged[Cdecl]<nint, byte>)Require(
            "SteamAPI_ISteamUtils_IsOverlayEnabled"
        );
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

        EntryPointNotFoundException? failure = null;
        try
        {
            return BindModule(module, requireActive);
        }
        catch (EntryPointNotFoundException error)
        {
            failure = error;
        }

        // The first name match was not a usable SDK module ( e.g. a decoy or
        // an incomplete file ). Keep the zero-allocation fast path above and
        // only enumerate the remaining candidates on this failure path.
        foreach (var candidate in SteamApiLocator.FindAlternativeSteamApiModules(module))
        {
            try
            {
                if (BindModule(candidate, requireActive) is { } bound)
                {
                    return bound;
                }
            }
            catch (EntryPointNotFoundException)
            {
                // Try the next candidate.
            }
        }

        throw failure;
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
