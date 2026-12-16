using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(EntryPoint = "SteamShim_Initialize", CallConvs = [typeof(CallConvCdecl)])]
    public static byte Initialize(nint iniPath, nint dataPath, nint steamClientPath)
    {
        try
        {
            lock (SynchronizationRoot)
            {
                if (Runtime != null)
                {
                    throw new InvalidOperationException(
                        "Already initialized; wrappers remain in effect until the process ends"
                    );
                }

                var config = FixConfiguration.Load(ReadUtf8String(iniPath));
                var runtime = new FixRuntime(config, Path.GetFullPath(ReadUtf8String(dataPath)));
                // One-time welcome per game BUILD: the marker stores the
                // running executable's fingerprint ( size + mtime ), so game
                // updates make the dialog reappear exactly once ( the dialog
                // closes itself and never blocks ).
                WelcomeGuard.RunOnce(
                    runtime.DataDirectory,
                    Environment.ProcessPath ?? "",
                    new WelcomePopup()
                );
                if (steamClientPath != 0 && ReadUtf8String(steamClientPath).Length > 0)
                {
                    var path = ReadUtf8String(steamClientPath);
                    if (!Path.IsPathFullyQualified(path))
                    {
                        throw new ArgumentException("Steam client path must be absolute");
                    }

                    var module = NativeLibrary.Load(path);
                    if (NativeLibrary.TryGetExport(module, "SteamShim_Initialize", out _))
                    {
                        NativeLibrary.Free(module);
                        throw new ArgumentException("Original steamclient required");
                    }

                    if (!NativeLibrary.TryGetExport(module, "CreateInterface", out _))
                    {
                        NativeLibrary.Free(module);
                        throw new ArgumentException("CreateInterface is missing from the steam client");
                    }

                    steamClientHandle = module;
                }

                Runtime = runtime;
                FixConfiguration.ApplyEnvironment(config.InitialEnvironment());
                return 1;
            }
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SteamShim_WrapInterface", CallConvs = [typeof(CallConvCdecl)])]
    public static nint WrapExport(nint original, nint version)
    {
        try
        {
            return Wrap(original, ReadUtf8String(version));
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SteamShim_LastError", CallConvs = [typeof(CallConvCdecl)])]
    public static nint LastError() => GetUtf8Pointer(lastErrorMessage ?? "");

    [UnmanagedCallersOnly(EntryPoint = "CreateInterface", CallConvs = [typeof(CallConvCdecl)])]
    public static nint CreateInterface(nint version, nint returnCode)
    {
        try
        {
            var versionName = ReadUtf8String(version);
            DebugLog($"CreateInterface: requested '{versionName}'");
            EnsureSteamClient();
            var create = (delegate* unmanaged[Cdecl]<nint, nint, nint>)
                NativeLibrary.GetExport(steamClientHandle, "CreateInterface");
            var created = create(version, returnCode);

            nint wrapped;
            if (created != 0)
            {
                wrapped = Wrap(created, versionName);
            }
            else if (
                LastSteamPipe != 0
                && LastWrappedClient != 0
                && versionName.Length > 0
                && !versionName.StartsWith("SteamClient", StringComparison.Ordinal)
            )
            {
                // The real client's factory does NOT serve sub-interfaces (
                // SteamFriends017, SteamInput006, ... ) - they live per
                // pipe/user. Resolve through the most recently connected user;
                // the catalog stub wraps and returns the fully served result.
#if STEAMSHIM_X86
                var resolveGeneric = (delegate* unmanaged[Thiscall]<nint, int, int, nint, nint>)
#else
                var resolveGeneric = (delegate* unmanaged[Cdecl]<nint, int, int, nint, nint>)
#endif
                    &ISteamClient023_GetISteamGenericInterface;
                wrapped = resolveGeneric(LastWrappedClient, LastSteamUser, LastSteamPipe, version);
                if (wrapped != 0)
                {
                    if (returnCode != 0)
                    {
                        *(int*)returnCode = 0;
                    }

                    DebugLog(
                        $"CreateInterface: factory does not know '{versionName}' - "
                            + "resolved via GetISteamGenericInterface."
                    );
                }
            }
            else
            {
                wrapped = 0;
            }

            // Remember the catalog client: its table carries the GetISteam*
            // chain through which the sub-interface fallback resolves. ALL
            // SteamClient versions ( including legacy 017/020/021, which are
            // not in the catalog ) verifiably serve GetISteam* through the
            // same stubs.
            if (wrapped != 0 && versionName.StartsWith("SteamClient", StringComparison.Ordinal))
            {
                LastWrappedClient = wrapped;
            }

            DebugLog($"CreateInterface: original=0x{created:X}, wrapped=0x{wrapped:X} ('{versionName}')");
            if (wrapped != 0)
            {
                MaybeCloakModule();
                EnsureOverlayStarted();
            }

            return wrapped;
        }
        catch (Exception error)
        {
            DebugLog($"CreateInterface error: {error}");
            if (returnCode != 0)
            {
                *(int*)returnCode = 1;
            }

            RecordError(error);
            return 0;
        }
    }

    private static bool moduleCloaked;

    /// <summary>
    /// Lazy module cloaking ( [Misc] HideModule=true ): runs exactly once
    /// AFTER the first successful interface wrap - by that point the
    /// steam_api has already loaded the module via the registry redirect,
    /// so a later path load is unlikely. Any failure is only logged; the
    /// emulation keeps running uncloaked instead of breaking.
    /// </summary>
    private static void MaybeCloakModule()
    {
        lock (SynchronizationRoot)
        {
            if (moduleCloaked)
            {
                return;
            }

            var config = Runtime?.Configuration;
            if (config is null || moduleHandle == 0)
            {
                return;
            }

            if (!config.HideModule)
            {
                return;
            }

            moduleCloaked = true;
            if (!Environment.Is64BitProcess)
            {
                // CloakModule skips silently on x86 ( no verified PEB layout ):
                // report the honest state instead of a false "engaged".
                DebugLog("Module cloaking unavailable on x86 (x64-only PEB walk) - module stays visible.");
                return;
            }

            try
            {
                CloakModule(moduleHandle);
                DebugLog("Module cloaking engaged (PEB unlink, name wipe, header cloaking).");
            }
            catch (Exception error)
            {
                DebugLog($"Module cloaking failed (emulation continues uncloaked): {error.Message}");
                RecordError(error);
            }
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SteamShim_ResolveExport", CallConvs = [typeof(CallConvCdecl)])]
    public static nint ResolveExport(nint name)
    {
        // Read the export name ONCE: a second ReadUtf8String inside the catch
        // could itself throw ( hostile pointer ) and an exception escaping an
        // UnmanagedCallersOnly entry point takes the process down.
        var exportName = "";
        try
        {
            exportName = ReadUtf8String(name);
            EnsureSteamClient();
            return NativeLibrary.GetExport(steamClientHandle, exportName);
        }
        catch (Exception error)
        {
            RecordError(error);
            // The ABI forwarders ( tools/finalize_pe.py ) route only the
            // OPTIONAL legacy flat exports through this resolver - today
            // the Breakpad_* minidump helpers; none of them is required to
            // start or run a game. A missing export therefore degrades to a
            // clean no-op instead of killing the process: the forwarder
            // tail-jumps to the returned address with the caller's argument
            // registers intact, so a 0-returning cdecl stub keeps the ABI
            // whole ( callers read it as "failed/invalid handle" ).
            DebugLog($"ResolveExport: '{exportName}' unavailable ({error.Message}) - serving a no-op stub.");
            return (nint)(delegate* unmanaged[Cdecl]<nint>)&MissingExportStub;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint MissingExportStub() => 0;
}
