using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(EntryPoint = "SteamShim_Initialize", CallConvs = [typeof(CallConvCdecl)])]
    public static byte Initialize(nint iniPath, nint dataPath, nint steamClientPath)
    {
        BeginAttachOperation();
        nint loadedModule = 0;
        nint discardedModule = 0;
        var published = false;
        var publishedClientModule = false;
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
            }

            // All fallible work - configuration, runtime construction, the
            // optional steamclient LoadLibrary and the environment rewrite -
            // runs OUTSIDE SynchronizationRoot: LoadLibrary takes the Windows
            // loader lock, and a DllMain thread holding that lock may call
            // Wrap and wait for SynchronizationRoot. Nothing is
            // published until the revalidated commit below.
            var config = FixConfiguration.LoadConfigured(ReadUtf8String(iniPath));
            var runtime = new FixRuntime(config, Path.GetFullPath(ReadUtf8String(dataPath)));
            AttachSteamConnectionHandler(runtime);
            // One-time welcome per game BUILD: the marker stores the
            // running executable's fingerprint ( size + mtime ), so game
            // updates make the dialog reappear exactly once ( the dialog
            // closes itself and never blocks ). HideModule suppresses both
            // the dialog and the marker via the shared policy helper.
            RunWelcomeForConfiguration(
                config,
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

                LoaderLockProbe?.Invoke("initialize-client-load");
                var module = NativeLibrary.Load(path);
                if (IsOwnShimModule(module))
                {
                    NativeLibrary.Free(module);
                    throw new ArgumentException("Original steamclient required");
                }

                if (!NativeLibrary.TryGetExport(module, "CreateInterface", out _))
                {
                    NativeLibrary.Free(module);
                    throw new ArgumentException("CreateInterface is missing from the steam client");
                }

                loadedModule = module;
            }

            FixConfiguration.ApplyEnvironment(config.InitialEnvironment());
            InitializeBeforePublishTestHook?.Invoke();
            // Expose the loaded module's full path to the
            // Overlay before the handle/runtime are published. If another
            // initializer or loader wins the race below, the value is
            // corrected to the module that actually became the client.
            var publishedClientPathValue = loadedModule != 0 ? PublishSteamClientPath(loadedModule) : "";
            lock (SynchronizationRoot)
            {
                // Revalidate: another initializer may have published while the
                // fallible work above ran unlocked. Publish nothing then.
                if (Runtime != null)
                {
                    discardedModule = loadedModule;
                    loadedModule = 0;
                }
                else
                {
                    Runtime = runtime;
                    // Never overwrite a handle a concurrent LoadSteamClient
                    // published. Publish our own module reference with the same
                    // atomic exchange LoadSteamClient uses; the loser drops its
                    // extra reference outside every lock.
                    if (loadedModule != 0)
                    {
                        if (Interlocked.CompareExchange(ref steamClientHandle, loadedModule, 0) == 0)
                        {
                            publishedClientModule = true;
                            loadedModule = 0;
                        }
                        else
                        {
                            discardedModule = loadedModule;
                            loadedModule = 0;
                        }
                    }

                    published = true;
                }
            }

            // Free the extra reference OUTSIDE the lock ( Free takes the
            // Windows loader lock ); the caller still gets "Already initialized".
            if (discardedModule != 0)
            {
                var module = discardedModule;
                discardedModule = 0;
                NativeLibrary.Free(module);
            }

            if (!publishedClientModule && publishedClientPathValue.Length != 0)
            {
                var publishedHandle = Volatile.Read(ref steamClientHandle);
                if (publishedHandle != 0)
                {
                    // Another thread's client is the active one: republish its
                    // real module path over our discarded candidate.
                    PublishSteamClientPath(publishedHandle);
                }
                else
                {
                    // No client was published at all ( e.g. the concurrent
                    // initializer supplied no steamClientPath ). Do not leave
                    // our candidate path behind as a stale witness.
                    ClearSteamClientPathIfMatches(publishedClientPathValue);
                }
            }

            if (published)
            {
                // A successful Initialize makes a still-scheduled bootstrap
                // worker redundant; stop normal Wrap callers from waiting out
                // its grace period.
                ReleaseBootstrapScheduled();
                return 1;
            }

            throw new InvalidOperationException(
                "Already initialized; wrappers remain in effect until the process ends"
            );
        }
        catch (Exception error)
        {
            // Publish nothing until every fallible step succeeded; a failed
            // retry must neither report "Already initialized" nor leak a module.
            if (loadedModule != 0)
                NativeLibrary.Free(loadedModule);
            if (discardedModule != 0)
                NativeLibrary.Free(discardedModule);
            RecordError(error);
            return 0;
        }
        finally
        {
            EndAttachOperation();
        }
    }

    /// <summary>
    /// Test seam used to hold an Initialize between its fallible work and its
    /// Runtime/steamClientHandle publication, so the handle-publication race
    /// with a concurrent LoadSteamClient can be tested deterministically.
    /// Production never sets it.
    /// </summary>
    internal static Action? InitializeBeforePublishTestHook { get; set; }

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
    public static nint LastError() => GetScratchUtf8Pointer(ReadLastError(), ScratchChannel.LastError);

    [UnmanagedCallersOnly(EntryPoint = "CreateInterface", CallConvs = [typeof(CallConvCdecl)])]
    public static nint CreateInterface(nint version, nint returnCode)
    {
        try
        {
            var versionName = ReadUtf8String(version);
            DebugLog($"CreateInterface: requested '{versionName}'");
            EnsureSteamClient();
            var create = (delegate* unmanaged[Cdecl]<nint, nint, nint>)GetSteamClientExportUnredirected(
                "CreateInterface"
            );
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
                // Never wait for the overlay worker here: CreateInterface can
                // run on a DllMain thread holding the Windows loader lock,
                // and the worker's LoadLibraryExW needs that lock. The
                // explicit attach/bootstrap path owns the readiness wait.
                EnsureOverlayStarted(waitForPrepared: false);
                // HideModule only: the game's steam_api has now cached the
                // shim handle and its first CreateInterface call proved the
                // hand-off. Retire the LoadLibrary/registry redirect hooks so
                // a later LoadLibrary of the client returns the real,
                // Valve-signed module; a targeted hook on the real client's
                // CreateInterface entry keeps late lookups and re-init on the
                // shim. Failure-tolerant: the hooks stay active on error.
                RetireRedirectHooksWhenHidden();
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

    private const int CloakNotStarted = 0;
    private const int CloakInProgress = 1;
    private const int CloakComplete = 2;
    private static int cloakState;

    // A cloak is not one indivisible operation: pinning the module, removing
    // its PEB entry and removing the overlay library's PEB entry are separate
    // aspects. Each aspect records success/failure in its own bit, so one
    // failing aspect neither skips the others nor fails the attach. The bits
    // are written with Interlocked because the overlay worker records its
    // aspect independently of the attach/early-cloak election.
    internal const int CloakAspectPin = 1 << 0;
    internal const int CloakAspectPebHide = 1 << 1;
    internal const int CloakAspectOverlayPebHide = 1 << 2;
    private static int cloakAttemptedAspects;
    private static int cloakFailedAspects;
    private static readonly object CloakFailureSync = new();
    private static string cloakFailureSummary = "";

    internal static int CloakFailedAspects => Volatile.Read(ref cloakFailedAspects);

    /// <summary>
    /// Human-readable summary of the cloak aspects that failed, without
    /// blocking the attach. This is diagnostics only: the failure is also
    /// written to the debug log and recorded as the process-wide last error
    /// ( SteamShim_LastError ).
    /// </summary>
    internal static string CloakFailureSummary
    {
        get
        {
            lock (CloakFailureSync)
            {
                return cloakFailureSummary;
            }
        }
    }

    /// <summary>
    /// Test seam: when set, the named cloak aspect ( "pin", "peb-hide",
    /// "overlay-peb-hide" ) is not executed; the delegate runs instead and may
    /// throw to simulate that aspect failing. Used by the native tests to
    /// prove per-aspect isolation without unlinking the test host's own
    /// module. Production never sets it.
    /// </summary>
    internal static Action<string>? CloakAspectOverride { get; set; }

    /// <summary>
    /// Elects exactly one cloaker. The module initializer ( loader lock held )
    /// and the attach/first-wrap paths may race; both serialize through this
    /// atomic state so the PEB entry is never unlinked twice.
    /// </summary>
    internal static bool TryBeginCloak() =>
        Interlocked.CompareExchange(ref cloakState, CloakInProgress, CloakNotStarted) == CloakNotStarted;

    /// <summary>
    /// Finishes the elected cloak attempt. This means the attempt ran, not
    /// that every aspect succeeded: per-aspect failures are tracked in
    /// cloakFailedAspects and never hold back the attach or readiness.
    /// </summary>
    internal static void CompleteCloak() => Interlocked.Exchange(ref cloakState, CloakComplete);

    internal static void AbandonCloak() => Interlocked.Exchange(ref cloakState, CloakNotStarted);

    /// <summary>
    /// Runs one cloak aspect in isolation. A failure is recorded ( summary,
    /// debug log and SteamShim_LastError ) and swallowed so the caller
    /// continues. Returns whether the aspect succeeded; the caller decides
    /// whether a failed pin must skip the PEB-hide aspect. A later success
    /// clears the aspect's failed bit.
    /// </summary>
    private static bool RunCloakAspect(int aspect, string name, Action operation)
    {
        try
        {
            if (CloakAspectOverride is { } overrideStep)
            {
                overrideStep(name);
            }
            else
            {
                operation();
            }

            Interlocked.Or(ref cloakAttemptedAspects, aspect);
            Interlocked.And(ref cloakFailedAspects, ~aspect);
            return true;
        }
        catch (Exception error)
        {
            Interlocked.Or(ref cloakAttemptedAspects, aspect);
            Interlocked.Or(ref cloakFailedAspects, aspect);
            RecordCloakFailure(name, error);
            return false;
        }
    }

    private static void RecordCloakFailure(string name, Exception error)
    {
        var message = $"HideModule: cloak aspect '{name}' failed: {error.Message}";
        lock (CloakFailureSync)
        {
            cloakFailureSummary =
                cloakFailureSummary.Length == 0 ? message : $"{cloakFailureSummary}; {message}";
        }

        DebugLog(
            $"{message} - continuing; only this aspect is marked failed, the attach and the other cloak aspects stay active."
        );
        // Observable without blocking: SteamShim_LastError reports the last
        // recorded error, so a failed cloak aspect cannot disappear silently
        // when no debug log was requested.
        RecordError(new IOException(message, error));
    }

    private static string ReadCloakFailureSummary()
    {
        lock (CloakFailureSync)
        {
            return cloakFailureSummary;
        }
    }

    private static void LogCloakOutcome(string stage)
    {
        var failures = ReadCloakFailureSummary();
        DebugLog(
            failures.Length == 0
                ? $"Module cloaking attempt completed {stage} (all aspects reported success)."
                : $"Module cloaking attempt completed {stage} with failed aspect(s): {failures}"
        );
    }

    /// <summary>
    /// Records an unexpected exception from the whole cloak step. Normally
    /// MaybeCloakModule isolates and records each aspect itself; this fallback
    /// keeps even a faulty test seam or an unexpected error from failing the
    /// attach ( the caller still reports success and signals readiness ).
    /// </summary>
    internal static void RecordCloakStepFailure(string name, Exception error) =>
        RecordCloakFailure(name, error);

    /// <summary>
    /// Cloaks the module before the game can enumerate its loader lists. The
    /// loader announces [Misc] HideModule through STEAMSHIM_EARLY_CLOAK and
    /// this runs from the module initializer, while the process still sits
    /// before its first game instruction (loadlib/nt) or inside the APC/hijack
    /// thread that loaded us. A failure is recorded ( log/status/LastError )
    /// and the attempt still completes, so the attach keeps running. The PEB
    /// entry is only unlinked after the pin succeeded.
    /// </summary>
    internal static void EarlyCloakFromLoader()
    {
        // Runs from the module initializer while the Windows loader lock is
        // held. Never take SynchronizationRoot here: a shim thread that holds
        // SynchronizationRoot and calls LoadLibrary waits for the loader lock
        // ( ABBA deadlock ). The raw PEB unlink is safe because the loader
        // lock is already held; the attach-time path acquires it explicitly.
        if (Volatile.Read(ref cloakState) != CloakNotStarted || !TryBeginCloak())
        {
            return;
        }

        try
        {
            EnsureModule();
            if (moduleHandle == 0)
            {
                AbandonCloak();
                return;
            }

            var handle = moduleHandle;
            var pinned = RunCloakAspect(CloakAspectPin, "pin", PinModule);
            if (pinned)
            {
                RunCloakAspect(CloakAspectPebHide, "peb-hide", () => HideModuleEntryUnderLoaderLock(handle));
            }
            else
            {
                DebugLog("Early module cloaking: PEB-hide skipped because the permanent pin failed.");
            }
            CompleteCloak();
            LogCloakOutcome("early (module initializer)");
        }
        catch (Exception error)
        {
            AbandonCloak();
            DebugLog(
                $"Early module cloaking could not run its aspects (attach-time cloaking retries): {error.Message}"
            );
        }
    }

    private static nint readyEventHandle;
    private static bool readySignaled;
    private static readonly object ReadySync = new();

    /// <summary>
    /// Tells a waiting loader that the standard module-initializer bootstrap
    /// finished. The direct launch path uses this instead of a bootstrap call
    /// through the module list, which a cloaked module no longer appears in.
    /// </summary>
    internal static void SignalReady()
    {
        lock (ReadySync)
        {
            SignalReadyLocked();
        }
    }

    private static void SignalReadyLocked()
    {
        if (readySignaled)
        {
            return;
        }

        try
        {
            string? name = capturedReadyEventName;
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            if (readyEventHandle == 0)
            {
                readyEventHandle = OpenEventW(EventModifyState, false, name);
            }

            if (readyEventHandle == 0)
            {
                DebugLog(
                    $"Ready event '{name}' could not be opened (Win32 {Marshal.GetLastWin32Error()}); "
                        + "loader verification falls back to the module list."
                );
                return;
            }

            readySignaled = SetEvent(readyEventHandle);
            DebugLog($"Ready event signaled: {readySignaled}.");
            // The loader has its own handle while it waits for the signal.
            // Do not leave a SteamShim-named event behind in the game process.
            CloseHandle(readyEventHandle);
            readyEventHandle = 0;
        }
        catch (Exception error)
        {
            DebugLog($"Ready event signaling failed: {error.Message}");
        }
    }

    /// <summary>
    /// Module cloaking ( [Misc] HideModule=true ). The PEB entry disappears at
    /// attach (or from the module initializer when the loader asks for early
    /// stealth). The PE headers stay intact: the real steam_api resolves
    /// CreateInterface from our module handle via GetProcAddress on every
    /// interface creation and Steam re-initialisation, so erasing them would
    /// break real games. The permanent pin is taken independently of
    /// HideModule at attach; the PEB unlink is only attempted after the pin
    /// succeeded, so a failed pin leaves the module visible rather than
    /// hiding it without lifetime protection.
    /// </summary>
    private static void MaybeCloakModule(bool waitForCompletion = false)
    {
        // Read configuration and module handle under SynchronizationRoot, but
        // release it before touching the PEB: HideModuleEntry takes the Windows
        // loader lock, and a DllMain thread holding that lock may call Wrap and
        // wait for SynchronizationRoot ( ABBA deadlock ).
        nint handle;
        lock (SynchronizationRoot)
        {
            var config = Runtime?.Configuration;
            if (config is null || moduleHandle == 0)
            {
                return;
            }

            if (!config.HideModule)
            {
                return;
            }

            handle = moduleHandle;
        }

        if (Volatile.Read(ref cloakState) == CloakComplete)
        {
            return;
        }

        while (true)
        {
            var state = Volatile.Read(ref cloakState);
            if (state == CloakComplete)
            {
                return;
            }

            if (state == CloakInProgress)
            {
                // The module initializer ( under the loader lock ) or another
                // attach thread is cloaking right now. Only the attach path
                // waits for it; CreateInterface may run under the loader lock
                // itself and must never wait for the lock.
                if (!waitForCompletion)
                {
                    return;
                }

                Thread.Sleep(1);
                continue;
            }

            if (!TryBeginCloak())
            {
                continue;
            }

            try
            {
                // Pinning and the PEB unlink take the Windows loader lock: a
                // caller that holds SynchronizationRoot here would reintroduce
                // the loader-lock inversion ( the probe lets the tests prove the
                // lock is NOT held at this point ).
                LoaderLockProbe?.Invoke("cloak");
                var pinned = RunCloakAspect(CloakAspectPin, "pin", PinModule);
                if (pinned)
                {
                    RunCloakAspect(CloakAspectPebHide, "peb-hide", () => HideModuleEntry(handle));
                }
                else
                {
                    DebugLog("Module cloaking: PEB-hide skipped because the permanent pin failed.");
                }
                CompleteCloak();
                LogCloakOutcome("at attach/first wrap");
                return;
            }
            catch (Exception error)
            {
                AbandonCloak();
                DebugLog(
                    $"Module cloaking could not run its aspects (emulation continues uncloaked): {error.Message}"
                );
                RecordError(error);
                return;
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
            return GetSteamClientExportUnredirected(exportName);
        }
        catch (Exception error)
        {
            RecordError(error);
            // The ABI forwarders ( tools/internal/finalize_pe.py ) route only the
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
