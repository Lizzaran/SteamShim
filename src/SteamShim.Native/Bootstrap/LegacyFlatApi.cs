using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // Experimental legacy flat API: old steam_sdk builds call exports such as
    // Steam_CreateSteamPipe directly on the loaded steamclient instead of using
    // CreateInterface. The core ( pipe/user lifecycle, BLoggedOn ) is emulated
    // through an internal WRAPPED SteamClient023 ( the same paths as the
    // emulation ); the remaining flat calls ( GS*, MiniDump*, LogOn/LogOff, ... )
    // are forwarded to the original steamclient when it is loaded. All exports
    // are failure-tolerant: every error is logged, the return value is 0.
    private static nint flatClient;
    private static bool flatSessionEnded;

    private static nint FlatClient()
    {
        if (flatClient != 0)
        {
            return flatClient;
        }

        // Steam usage after Steam_Shutdown is not supported: fail the flat
        // calls CLEANLY ( every caller maps the exception to 0/false via
        // RunFlat/ForwardFlat ) instead of touching wrappers the shutdown
        // released or silently resurrecting the session the game just ended.
        if (flatSessionEnded)
        {
            throw new InvalidOperationException("Steam flat API used after Steam_Shutdown");
        }

        EnsureSteamClient();
        var create = (delegate* unmanaged[Cdecl]<nint, nint, nint>)
            NativeLibrary.GetExport(steamClientHandle, "CreateInterface");
        flatClient = Wrap(create(GetUtf8Pointer("SteamClient023"), 0), "SteamClient023");
        // R5-N-02: Wrap defers ( 0 ) for a loader-lock caller while another
        // thread's live-registry scan is in flight. Fail this flat call
        // cleanly ( RunFlat maps the exception to 0/false ); the next call
        // retries once the scan has published.
        if (flatClient == 0)
        {
            throw new IOException("SteamShim could not prepare the wrapped SteamClient yet.");
        }
        return flatClient;
    }

    private static nint FlatUser(int pipe, int user)
    {
        var table = (nint*)Table_ISteamClient023;
#if STEAMSHIM_X86
        return ((delegate* unmanaged[Thiscall]<nint, int, int, nint, nint>)table[5])(
#else
        return ((delegate* unmanaged[Cdecl]<nint, int, int, nint, nint>)table[5])(
#endif
            FlatClient(),
            user,
            pipe,
            GetUtf8Pointer("SteamUser023")
        );
    }

    private static int ForwardFlat(
        string name,
        nint a = 0,
        nint b = 0,
        nint c = 0,
        nint d = 0,
        nint e = 0,
        nint f = 0,
        nint g = 0,
        nint h = 0,
        nint i = 0
    )
    {
        try
        {
            // After Steam_Shutdown the original client's session is gone and
            // the flat API is dead: forwarded calls must fail cleanly instead
            // of invoking exports of the shut-down original ( the emulated
            // core reports the same defined failure through FlatClient() ).
            if (flatSessionEnded)
            {
                DebugLog($"Legacy flat forward '{name}' ignored: session ended (Steam_Shutdown).");
                return 0;
            }
            EnsureSteamClient();
            var export = NativeLibrary.GetExport(steamClientHandle, name);
            return (
                (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, nint, int>)export
            )(a, b, c, d, e, f, g, h, i);
        }
        catch (Exception error)
        {
            // Log the export name: GoldSrc failures are hard to attribute
            // without it ( the message only lands in the debug log ).
            DebugLog($"Legacy flat forward '{name}' failed: {error.Message}");
            RecordError(error);
            return 0;
        }
    }

    private static nint ForwardFlatNint(string name, nint a = 0, nint b = 0)
    {
        try
        {
            if (flatSessionEnded)
            {
                DebugLog($"Legacy flat forward '{name}' ignored: session ended (Steam_Shutdown).");
                return 0;
            }
            EnsureSteamClient();
            var export = NativeLibrary.GetExport(steamClientHandle, name);
            return ((delegate* unmanaged[Cdecl]<nint, nint, nint>)export)(a, b);
        }
        catch (Exception error)
        {
            DebugLog($"Legacy flat forward '{name}' failed: {error.Message}");
            RecordError(error);
            return 0;
        }
    }

    // Typed forwarding for legacy exports with 64-bit arguments. The generic
    // nint trampoline above cannot represent a ulong on x86: nint is 32-bit
    // there and an 8-byte argument occupies two stack slots, so subsequent
    // arguments would shift. These helpers pass the exact C signatures.
    private static void ForwardTyped(string name, Action<nint> call)
    {
        try
        {
            if (flatSessionEnded)
            {
                DebugLog($"Legacy flat forward '{name}' ignored: session ended (Steam_Shutdown).");
                return;
            }
            EnsureSteamClient();
            call(NativeLibrary.GetExport(steamClientHandle, name));
        }
        catch (Exception error)
        {
            DebugLog($"Legacy flat forward '{name}' failed: {error.Message}");
            RecordError(error);
        }
    }

    private static byte ForwardTypedByte(string name, Func<nint, byte> call)
    {
        try
        {
            if (flatSessionEnded)
            {
                DebugLog($"Legacy flat forward '{name}' ignored: session ended (Steam_Shutdown).");
                return 0;
            }
            EnsureSteamClient();
            return call(NativeLibrary.GetExport(steamClientHandle, name));
        }
        catch (Exception error)
        {
            DebugLog($"Legacy flat forward '{name}' failed: {error.Message}");
            RecordError(error);
            return 0;
        }
    }

    private static int ForwardTypedInt(string name, Func<nint, int> call)
    {
        try
        {
            if (flatSessionEnded)
            {
                DebugLog($"Legacy flat forward '{name}' ignored: session ended (Steam_Shutdown).");
                return 0;
            }
            EnsureSteamClient();
            return call(NativeLibrary.GetExport(steamClientHandle, name));
        }
        catch (Exception error)
        {
            DebugLog($"Legacy flat forward '{name}' failed: {error.Message}");
            RecordError(error);
            return 0;
        }
    }

    private static int RunFlat(Func<int> operation, string name)
    {
        try
        {
            return operation();
        }
        catch (Exception error)
        {
            DebugLog($"Legacy flat API '{name}' failed: {error.Message}");
            RecordError(error);
            return 0;
        }
    }

    // ---- Emulated core ( calls go through the generated vtables ) ----

    [UnmanagedCallersOnly(EntryPoint = "Steam_CreateSteamPipe", CallConvs = [typeof(CallConvCdecl)])]
    public static int LegacyCreateSteamPipe() =>
        RunFlat(
#if STEAMSHIM_X86
            () => ((delegate* unmanaged[Thiscall]<nint, int>)((nint*)Table_ISteamClient023)[0])(FlatClient()),
#else
            () => ((delegate* unmanaged[Cdecl]<nint, int>)((nint*)Table_ISteamClient023)[0])(FlatClient()),
#endif
            "Steam_CreateSteamPipe"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_BReleaseSteamPipe", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyReleaseSteamPipe(int pipe) =>
        (byte)RunFlat(
            () =>
#if STEAMSHIM_X86
                ((delegate* unmanaged[Thiscall]<nint, int, byte>)((nint*)Table_ISteamClient023)[1])(
#else
                ((delegate* unmanaged[Cdecl]<nint, int, byte>)((nint*)Table_ISteamClient023)[1])(
#endif
                    FlatClient(),
                    pipe
                ) != 0
                    ? 1
                    : 0,
            "Steam_BReleaseSteamPipe"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_ConnectToGlobalUser", CallConvs = [typeof(CallConvCdecl)])]
    public static int LegacyConnectToGlobalUser(int pipe) =>
        RunFlat(
            () =>
#if STEAMSHIM_X86
                ((delegate* unmanaged[Thiscall]<nint, int, int>)((nint*)Table_ISteamClient023)[2])(
#else
                ((delegate* unmanaged[Cdecl]<nint, int, int>)((nint*)Table_ISteamClient023)[2])(
#endif
                    FlatClient(),
                    pipe
                ),
            "Steam_ConnectToGlobalUser"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_CreateGlobalUser", CallConvs = [typeof(CallConvCdecl)])]
    public static int LegacyCreateGlobalUser(int pipe) =>
        RunFlat(
            () =>
#if STEAMSHIM_X86
                ((delegate* unmanaged[Thiscall]<nint, int, int>)((nint*)Table_ISteamClient023)[2])(
#else
                ((delegate* unmanaged[Cdecl]<nint, int, int>)((nint*)Table_ISteamClient023)[2])(
#endif
                    FlatClient(),
                    pipe
                ),
            "Steam_CreateGlobalUser"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_CreateLocalUser", CallConvs = [typeof(CallConvCdecl)])]
    public static int LegacyCreateLocalUser(nint pipePointer, int accountType) =>
        RunFlat(
            () =>
#if STEAMSHIM_X86
                ((delegate* unmanaged[Thiscall]<nint, nint, int, int>)((nint*)Table_ISteamClient023)[3])(
#else
                ((delegate* unmanaged[Cdecl]<nint, nint, int, int>)((nint*)Table_ISteamClient023)[3])(
#endif
                    FlatClient(),
                    pipePointer,
                    accountType
                ),
            "Steam_CreateLocalUser"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_ReleaseUser", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyReleaseUser(int pipe, int user) =>
        RunFlat(
            () =>
            {
#if STEAMSHIM_X86
                ((delegate* unmanaged[Thiscall]<nint, int, int, void>)((nint*)Table_ISteamClient023)[4])(
#else
                ((delegate* unmanaged[Cdecl]<nint, int, int, void>)((nint*)Table_ISteamClient023)[4])(
#endif
                    FlatClient(),
                    pipe,
                    user
                );
                return 0;
            },
            "Steam_ReleaseUser"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_BLoggedOn", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyBLoggedOn(int pipe, int user) =>
        (byte)RunFlat(
            () =>
#if STEAMSHIM_X86
                ((delegate* unmanaged[Thiscall]<nint, byte>)((nint*)Table_ISteamUser023)[1])(
#else
                ((delegate* unmanaged[Cdecl]<nint, byte>)((nint*)Table_ISteamUser023)[1])(
#endif
                    FlatUser(pipe, user)
                ) != 0
                    ? 1
                    : 0,
            "Steam_BLoggedOn"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_SetLocalIPBinding", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacySetLocalIPBinding(nint unIP, ushort port) =>
        RunFlat(
            () =>
            {
#if STEAMSHIM_X86
                ((delegate* unmanaged[Thiscall]<nint, nint, ushort, void>)((nint*)Table_ISteamClient023)[7])(
#else
                ((delegate* unmanaged[Cdecl]<nint, nint, ushort, void>)((nint*)Table_ISteamClient023)[7])(
#endif
                    FlatClient(),
                    unIP,
                    port
                );
                return 0;
            },
            "Steam_SetLocalIPBinding"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_IsKnownInterface", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyIsKnownInterface(nint version) =>
        (byte)RunFlat(
            () =>
            {
                var name = ReadUtf8String(version);
                if (string.IsNullOrEmpty(name))
                {
                    return 0;
                }

                if (GetInterfaceCategory(name) != null)
                {
                    DebugLog($"Legacy: IsKnownInterface('{name}') -> 1 (statically known).");
                    return 1;
                }

                if (flatSessionEnded)
                {
                    DebugLog($"Legacy: IsKnownInterface('{name}') -> 0 (session ended).");
                    return 0;
                }

                // Ask the REAL client about versions unknown to us: its own
                // IsKnownInterface flat API is the source of truth ( the
                // CreateInterface factory does not hand out sub-interfaces
                // such as SteamInput006, but the client supports them ). If it
                // knows the version, our dynamic table serves it ( Wrap ->
                // ResolveDynamicTable ).
                if (steamClientHandle == 0)
                {
                    DebugLog($"Legacy: IsKnownInterface('{name}') -> 0 (no original client).");
                    return 0;
                }

                var isKnown = (delegate* unmanaged[Cdecl]<nint, byte>)
                    NativeLibrary.GetExport(steamClientHandle, "Steam_IsKnownInterface");
                var known = isKnown(version) != 0;
                DebugLog($"Legacy: IsKnownInterface('{name}') -> {(known ? 1 : 0)} (original client).");
                return known ? 1 : 0;
            },
            "Steam_IsKnownInterface"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_NotifyMissingInterface", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyNotifyMissingInterface(nint version) =>
        DebugLog($"Legacy: Steam_NotifyMissingInterface('{ReadUtf8String(version)}') ignored.");

    [UnmanagedCallersOnly(EntryPoint = "Steam_ReleaseThreadLocalMemory", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyReleaseThreadLocalMemory(int threadExplicitlyEnded)
    {
        // No thread-local caches to clean up - deliberately a no-op.
    }

    [UnmanagedCallersOnly(EntryPoint = "SteamSetAppID", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacySetAppID(uint appId) =>
        RunFlat(
            () =>
            {
                FixConfiguration.ApplyEnvironment(
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        ["SteamAppId"] = appId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["SteamGameId"] = appId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    }
                );
                DebugLog($"Legacy: SteamSetAppID({appId}) applied.");
                return 0;
            },
            "SteamSetAppID"
        );

    // ---- Forwarding to the original steamclient ----

    [UnmanagedCallersOnly(EntryPoint = "Steam_Shutdown", CallConvs = [typeof(CallConvCdecl)])]
    internal static void LegacyShutdown() =>
        RunFlat(
            () =>
            {
                // Best-effort forward: newer original clients may no longer
                // export the old flat shutdown - the wrapper release below
                // is the part that matters for us.
                if (
                    steamClientHandle != 0
                    && NativeLibrary.TryGetExport(steamClientHandle, "Steam_Shutdown", out var shutdown)
                )
                {
                    ((delegate* unmanaged[Cdecl]<void>)shutdown)();
                }

                // Wrappers and their GCHandles stay alive: the game may still
                // hold interface pointers or be inside a call that waits for
                // SynchronizationRoot while shutdown runs. Freeing them here
                // was a use-after-free ( keep them until process exit ).
                lock (SynchronizationRoot)
                {
                    // Reset the flat-session context so later callers fail
                    // cleanly instead of reusing the ended session.
                    flatClient = 0;
                    flatSessionEnded = true;
                    LastSteamPipe = 0;
                    LastSteamUser = 0;
                    LastWrappedClient = 0;
                }

                // The cached catalog anchors are REAL client interfaces
                // that may have died with the original's shutdown - a later
                // anchor comparison must not dereference them.
                InvalidateCatalogAnchors();
                // Close the process's storage write streams; already flushed
                // bytes stay on disk and their handles are released.
                try
                {
                    Runtime?.Storage.CloseAllStreams();
                }
                catch (Exception error)
                {
                    DebugLog($"Legacy: closing storage streams after shutdown failed: {error.Message}");
                }
                DebugLog("Legacy: Steam_Shutdown completed (wrappers retained).");
                return 0;
            },
            "Steam_Shutdown"
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_BConnected", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyBConnected(int pipe, int user) =>
        (byte)ForwardFlat("Steam_BConnected", pipe, user);

    [UnmanagedCallersOnly(EntryPoint = "Steam_LogOn", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyLogOn(int user, ulong steamId) =>
        ForwardTyped("Steam_LogOn", export =>
            ((delegate* unmanaged[Cdecl]<int, ulong, void>)export)(user, steamId)
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_LogOff", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyLogOff(int user) => ForwardFlat("Steam_LogOff", user);

    [UnmanagedCallersOnly(EntryPoint = "Steam_InitiateGameConnection", CallConvs = [typeof(CallConvCdecl)])]
    public static int LegacyInitiateGameConnection(
        nint blob,
        int blobMax,
        ulong gameId,
        nint serverIp,
        ushort serverPort,
        int secure
    ) =>
        ForwardTypedInt("Steam_InitiateGameConnection", export =>
            ((delegate* unmanaged[Cdecl]<nint, int, ulong, nint, ushort, int, int>)export)(
                blob,
                blobMax,
                gameId,
                serverIp,
                serverPort,
                secure
            )
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_TerminateGameConnection", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyTerminateGameConnection(nint blob, int length) =>
        ForwardFlat("Steam_TerminateGameConnection", blob, length);

    [UnmanagedCallersOnly(EntryPoint = "Steam_GetGSHandle", CallConvs = [typeof(CallConvCdecl)])]
    public static nint LegacyGetGSHandle(int pipe, int user) =>
        ForwardFlatNint("Steam_GetGSHandle", pipe, user);

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSBLoggedOn", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyGSBLoggedOn(int pipe, int user) =>
        (byte)ForwardFlat("Steam_GSBLoggedOn", pipe, user);

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSBSecure", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyGSBSecure(int pipe, int user) =>
        (byte)ForwardFlat("Steam_GSBSecure", pipe, user);

    [UnmanagedCallersOnly(
        EntryPoint = "Steam_GSGetSteam2GetEncryptionKeyToSendToNewClient",
        CallConvs = [typeof(CallConvCdecl)]
    )]
    public static byte LegacyGSGetEncryptionKey(int pipe, int user, nint blob, int max, nint length) =>
        (byte)ForwardFlat(
            "Steam_GSGetSteam2GetEncryptionKeyToSendToNewClient",
            pipe,
            user,
            blob,
            max,
            length
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSGetSteamID", CallConvs = [typeof(CallConvCdecl)])]
    public static ulong LegacyGSGetSteamID(int pipe, int user)
    {
        try
        {
            if (flatSessionEnded)
            {
                DebugLog("Legacy flat API 'Steam_GSGetSteamID' ignored: session ended (Steam_Shutdown).");
                return 0;
            }
            EnsureSteamClient();
            var export = NativeLibrary.GetExport(steamClientHandle, "Steam_GSGetSteamID");
            return ((delegate* unmanaged[Cdecl]<nint, nint, nint, ulong>)export)(pipe, user, 0);
        }
        catch (Exception error)
        {
            DebugLog($"Legacy flat API 'Steam_GSGetSteamID' failed: {error.Message}");
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSLogOff", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSLogOff(int pipe, int user) => ForwardFlat("Steam_GSLogOff", pipe, user);

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSLogOn", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSLogOn(int pipe, int user, ulong gameId) =>
        ForwardTyped("Steam_GSLogOn", export =>
            ((delegate* unmanaged[Cdecl]<int, int, ulong, void>)export)(pipe, user, gameId)
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSRemoveUserConnect", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSRemoveUserConnect(int pipe, int user, nint ticket) =>
        ForwardFlat("Steam_GSRemoveUserConnect", pipe, user, ticket);

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSSendSteam2UserConnect", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyGSSendSteam2UserConnect(
        int pipe,
        int user,
        nint ticket,
        int length,
        ulong userSteamId,
        nint gameserverId
    ) =>
        ForwardTypedByte("Steam_GSSendSteam2UserConnect", export =>
            ((delegate* unmanaged[Cdecl]<int, int, nint, int, ulong, nint, byte>)export)(
                pipe,
                user,
                ticket,
                length,
                userSteamId,
                gameserverId
            )
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSSendSteam3UserConnect", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LegacyGSSendSteam3UserConnect(
        int pipe,
        int user,
        ulong unID,
        nint pvTicket,
        int cubTicket
    ) =>
        ForwardTypedByte("Steam_GSSendSteam3UserConnect", export =>
            ((delegate* unmanaged[Cdecl]<int, int, ulong, nint, int, byte>)export)(
                pipe,
                user,
                unID,
                pvTicket,
                cubTicket
            )
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSSendUserDisconnect", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSSendUserDisconnect(int pipe, int user, ulong userSteamId) =>
        ForwardTyped("Steam_GSSendUserDisconnect", export =>
            ((delegate* unmanaged[Cdecl]<int, int, ulong, void>)export)(pipe, user, userSteamId)
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSSendUserStatusResponse", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSSendUserStatusResponse(int pipe, int user, nint blob, int length) =>
        ForwardFlat("Steam_GSSendUserStatusResponse", pipe, user, blob, length);

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSSetServerType", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSSetServerType(
        int pipe,
        int user,
        int appId,
        int flags,
        int gamePort,
        int spectatorPort,
        nint spectator,
        nint gameData,
        int version
    ) =>
        ForwardFlat(
            "Steam_GSSetServerType",
            pipe,
            user,
            appId,
            flags,
            gamePort,
            spectatorPort,
            spectator,
            gameData,
            version
        );

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSSetSpawnCount", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSSetSpawnCount(int pipe, int user, int spawnCount) =>
        ForwardFlat("Steam_GSSetSpawnCount", pipe, user, spawnCount);

    [UnmanagedCallersOnly(EntryPoint = "Steam_GSUpdateStatus", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyGSUpdateStatus(
        int pipe,
        int user,
        nint state,
        nint serverName,
        nint playerCount
    ) => ForwardFlat("Steam_GSUpdateStatus", pipe, user, state, serverName, playerCount);

    [UnmanagedCallersOnly(EntryPoint = "SteamMiniDumpInit", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyMiniDumpInit(int pipe, int user, nint params_) =>
        ForwardFlat("SteamMiniDumpInit", pipe, user, params_);

    [UnmanagedCallersOnly(EntryPoint = "SteamSendMiniDump", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacySendMiniDump(nint exceptionPointers, int buildId) =>
        ForwardFlat("SteamSendMiniDump", exceptionPointers, buildId);

    [UnmanagedCallersOnly(EntryPoint = "SteamSetSteamID", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacySetSteamID(ulong steamId) =>
        DebugLog($"Legacy: SteamSetSteamID(0x{steamId:X}) ignored (the emulation owns the identity).");

    [UnmanagedCallersOnly(EntryPoint = "SteamWriteMiniDumpSetComment", CallConvs = [typeof(CallConvCdecl)])]
    public static void LegacyWriteMiniDumpSetComment(nint comment) =>
        ForwardFlat("SteamWriteMiniDumpSetComment", comment);

    [UnmanagedCallersOnly(
        EntryPoint = "SteamWriteMiniDumpUsingExceptionInfoWithBuildId",
        CallConvs = [typeof(CallConvCdecl)]
    )]
    public static void LegacyWriteMiniDump(nint exceptionPointers, int buildId) =>
        ForwardFlat("SteamWriteMiniDumpUsingExceptionInfoWithBuildId", exceptionPointers, buildId);
}
