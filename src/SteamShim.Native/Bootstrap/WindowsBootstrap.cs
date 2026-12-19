using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

public static unsafe partial class Native
{
    private const uint LoadWithAlteredSearchPath = 0x8;
    private const uint ModuleHandleFromAddress = 0x4;
    private const uint ModuleHandleUnchangedRefCount = 0x2;
    private const int ModulePathCapacity = 32768;
    private static nint moduleHandle;
    private static string moduleFilePath = "";
    private static string? capturedReadyEventName;
    private static nint originalQueryValueWide;
    private static nint originalQueryValueAnsi;

    private static Encoding AnsiEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(checked((int)GetACP()));
    }

    [ThreadStatic]
    private static bool bypassRegistryHooks;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateThread(
        nint attributes,
        nuint stackSize,
        nint start,
        nint parameter,
        uint creationFlags,
        nint threadId
    );

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [UnmanagedCallersOnly(EntryPoint = "ShellExecuteA", CallConvs = [typeof(CallConvStdcall)])]
    public static nint ShellExecuteExportA(
        nint window,
        nint operation,
        nint file,
        nint parameters,
        nint directory,
        int show
    ) => ShellExecuteNativeA(window, operation, file, parameters, directory, show);

    [UnmanagedCallersOnly(EntryPoint = "ShellExecuteW", CallConvs = [typeof(CallConvStdcall)])]
    public static nint ShellExecuteExportW(
        nint window,
        nint operation,
        nint file,
        nint parameters,
        nint directory,
        int show
    ) => ShellExecuteNativeW(window, operation, file, parameters, directory, show);

    private static void EnsureModule()
    {
        if (moduleHandle == 0)
        {
            // Evaluate both return values: a silent zero handle would turn
            // every later module query into a confusing follow-up error.
            if (
                !GetModuleHandleExW(
                    ModuleHandleFromAddress | ModuleHandleUnchangedRefCount,
                    (nint)(delegate* unmanaged[Cdecl]<nint>)&SteamShimExport,
                    out moduleHandle
                )
            )
            {
                throw new IOException("Failed to resolve the shim module handle.");
            }
        }

        if (moduleFilePath.Length == 0)
        {
            var buffer = new StringBuilder(ModulePathCapacity);
            if (GetModuleFileNameW(moduleHandle, buffer, buffer.Capacity) == 0)
            {
                throw new IOException("Failed to resolve the shim module path.");
            }

            moduleFilePath = buffer.ToString();
        }
    }

    private static bool attached;

    /// <summary>
    /// Grace period before the self-bootstrap kicks in. Whoever initializes
    /// first wins: the loader's explicit SteamShim_Attach ( deterministic
    /// paths, correct INI location ) or the host's own Initialize call ( the
    /// test host passes its fixture paths ). The self-bootstrap only closes
    /// the gap for injectors that just LoadLibrary the module - it never
    /// races the explicit paths.
    /// </summary>
    private const int SelfBootstrapGraceMilliseconds = 2000;

    /// <summary>
    /// Standard load-time bootstrap. The module initializer is the managed
    /// equivalent of DllMain: it runs on the loading thread while the loader
    /// lock is held, so it must never block - it only spawns the bootstrap
    /// worker thread and returns immediately. The worker waits for the
    /// loader lock to clear AND for the grace period, then performs the full
    /// attach ( configuration, hooks, overlay ) unless an explicit call has
    /// already done so. Any injector that simply LoadLibrary's this DLL
    /// therefore still gets a fully initialized shim; the loader's explicit
    /// SteamShim_Attach call stays valid as a synchronization barrier and is
    /// idempotent once the worker finished.
    /// </summary>
    [ModuleInitializer]
    internal static unsafe void InitializeModule()
    {
        if (Environment.GetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP") is "1" or "true")
        {
            return;
        }

        // The loader passes the readiness handshake through the child
        // environment. Capture it here, then remove the handshake markers
        // before any game instruction can inspect the environment. The
        // worker and SignalReady use the captured name instead.
        string? readyEvent = Environment.GetEnvironmentVariable("STEAMSHIM_READY_EVENT");
        capturedReadyEventName = string.IsNullOrEmpty(readyEvent) ? null : readyEvent;
        if (capturedReadyEventName is not null)
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_READY_EVENT", null);
        }
        bool earlyCloak = Environment.GetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK") is "1" or "true";
        if (earlyCloak)
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK", null);
        }

        // x64 direct launches announce [Misc] HideModule through
        // STEAMSHIM_EARLY_CLOAK after reading the INI, so the loader lists
        // lose our entry before the game can enumerate them. x86 relies on
        // the loader's explicit attach before the startup thread resumes.
        if (earlyCloak)
        {
            EarlyCloakFromLoader();
        }

        // A scheduled worker is a pending attach for the purpose of Wrap:
        // until the worker ( or an explicit attach / Initialize ) publishes
        // Runtime, no interface may be handed out unwrapped with the excuse
        // that "another thread is attaching". Counted BEFORE the thread is
        // created so there is no publication gap; a failed CreateThread
        // releases the credit again.
        BeginScheduledAttach();
        var thread = CreateThread(
            0,
            0,
            (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&BootstrapThread,
            0,
            0,
            0
        );
        if (thread != 0)
        {
            CloseHandle(thread);
        }
        else
        {
            ReleaseBootstrapScheduled();
            var error = new IOException(
                $"CreateThread failed (Win32 {Marshal.GetLastWin32Error()}); the fallback bootstrap worker was not started."
            );
            DebugLog(error.Message);
            RecordError(error);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint BootstrapThread(nint argument)
    {
        _ = argument;
        // Deferred fallback: the grace window lets an explicit attach win the
        // race ( loader or host ). The loader announces itself through the
        // readiness event and starts the bootstrap immediately: its direct
        // launch paths ( APC/hijack in particular ) must not spend two seconds
        // with an attached-but-uninitialized module, because a game may scan
        // its loader lists right at startup.
        if (string.IsNullOrEmpty(capturedReadyEventName))
        {
            System.Threading.Thread.Sleep(SelfBootstrapGraceMilliseconds);
        }

        // Transfer the scheduled-attach credit to this thread's own attach
        // operation without ever letting the pending count reach zero
        // ( BeginScheduledAttach was counted at schedule time ).
        BeginAttachOperation();
        ReleaseBootstrapScheduled();
        return
            AttachCore(0, waitForLoaderSafeCompletion: true, operationCounted: true) == AttachResult.Completed
            ? 0u
            : 1u;
    }

    private static void EnsureAttached()
    {
        // Explicitly loader-safe entry point kept for the lock tests and
        // any low-level caller that knows it may hold the loader lock. It
        // never waits for another attacher; AttachCore reports "Deferred"
        // instead of pretending the attach succeeded.
        _ = EnsureAttachedInternal(waitForLoaderSafeCompletion: false);
    }

    private static AttachResult EnsureAttachedInternal(bool waitForLoaderSafeCompletion)
    {
        // Module handle/path resolution may take the Windows loader lock;
        // keep it outside SynchronizationRoot.
        EnsureModule();
        nint handle;
        lock (SynchronizationRoot)
        {
            if (attached)
            {
                return AttachResult.Completed;
            }

            handle = moduleHandle;
        }

        return AttachCore(handle, waitForLoaderSafeCompletion);
    }

    // Called on a Windows-created thread after the process attach loader lock
    // has been released ( either the module initializer thread above or the
    // loader's explicit SteamShim_Attach call ).
    [UnmanagedCallersOnly(EntryPoint = "SteamShim_BootstrapWorker", CallConvs = [typeof(CallConvStdcall)])]
    private static uint BootstrapWorker(nint module) =>
        AttachCore(module, waitForLoaderSafeCompletion: true) == AttachResult.Completed ? 0u : 1u;

    [UnmanagedCallersOnly(EntryPoint = "SteamShim_Attach", CallConvs = [typeof(CallConvCdecl)])]
    public static byte Attach(nint module) =>
        AttachCore(module, waitForLoaderSafeCompletion: true) == AttachResult.Completed ? (byte)1 : (byte)0;

    private static readonly object AttachGate = new();

    private enum AttachResult : byte
    {
        Failed = 0,
        Completed = 1,

        // Another thread owns AttachGate and this caller is loader-lock
        // constrained. This is deliberately NOT a success: reporting success
        // here is what used to hand the game a raw interface.
        Deferred = 2,
    }

    // pending attach work. Wrap must not pass an interface through
    // unwrapped while an attach/initialization is publishing Runtime. The
    // count covers AttachCore operations, a scheduled bootstrap worker ( until
    // it starts or a successful attach makes it redundant ) and Initialize.
    // Waiters are normal threads; a thread that owns the Windows loader lock
    // must never wait for another thread that may need that lock, so the wait
    // helpers return "not settled" for them and the caller fails conservatively.
    private static readonly object AttachPendingSync = new();
    private static int attachPendingOperations;
    private static bool bootstrapScheduled;

    [ThreadStatic]
    private static int threadAttachOperations;

    private static void BeginAttachOperation()
    {
        threadAttachOperations++;
        lock (AttachPendingSync)
        {
            attachPendingOperations++;
        }
    }

    private static void EndAttachOperation()
    {
        threadAttachOperations--;
        lock (AttachPendingSync)
        {
            attachPendingOperations--;
            Monitor.PulseAll(AttachPendingSync);
        }
    }

    private static void BeginScheduledAttach()
    {
        lock (AttachPendingSync)
        {
            bootstrapScheduled = true;
            attachPendingOperations++;
        }
    }

    /// <summary>
    /// Drops the scheduled-bootstrap credit once an attach ( or a direct
    /// Initialize ) published Runtime, or when the worker takes it over. Safe
    /// to call repeatedly.
    /// </summary>
    private static void ReleaseBootstrapScheduled()
    {
        lock (AttachPendingSync)
        {
            if (!bootstrapScheduled)
            {
                return;
            }

            bootstrapScheduled = false;
            attachPendingOperations--;
            Monitor.PulseAll(AttachPendingSync);
        }
    }

    /// <summary>
    /// Waits until no attach/initialize publication is pending. Returns false
    /// without waiting when loaderLockSafe is false ( the caller owns the
    /// Windows loader lock ) and work is still pending. A thread that is itself
    /// inside an attach operation never waits for its own publication.
    /// </summary>
    internal static bool WaitForAttachSettlement(bool loaderLockSafe)
    {
        if (threadAttachOperations > 0)
        {
            return true;
        }

        lock (AttachPendingSync)
        {
            while (attachPendingOperations > 0)
            {
                if (!loaderLockSafe)
                {
                    return false;
                }

                Monitor.Wait(AttachPendingSync);
            }

            return true;
        }
    }

    /// <summary>
    /// Test seam for the attach lock discipline: when set, AttachCore follows
    /// its real state flow but calls this delegate INSTEAD of the loader-lock
    /// operations, receiving the step name ( "initialize", "registry-hooks",
    /// "overlay", "cloak" ). The native tests assert with it that
    /// SynchronizationRoot is not held while those operations run.
    /// Production never sets it.
    /// </summary>
    internal static Action<string>? AttachLoaderStepOverride { get; set; }

    /// <summary>
    /// Test seam: when set, steps for which the filter returns
    /// false are skipped ( used to run the real Initialize while suppressing
    /// registry hooks / overlay / cloak in the test host ). Returning true
    /// runs the real step. Production never sets it.
    /// </summary>
    internal static Func<string, bool>? AttachLoaderStepFilter { get; set; }

    private static void RunAttachStep(string step, Action operation)
    {
        if (AttachLoaderStepOverride is { } overrideStep)
        {
            overrideStep(step);
            return;
        }

        if (AttachLoaderStepFilter is { } filter && !filter(step))
        {
            return;
        }

        operation();
    }

    private static AttachResult AttachCore(
        nint module,
        bool waitForLoaderSafeCompletion,
        bool operationCounted = false
    )
    {
        if (!operationCounted)
        {
            BeginAttachOperation();
        }

        try
        {
            return AttachCoreBody(module, waitForLoaderSafeCompletion);
        }
        finally
        {
            EndAttachOperation();
        }
    }

    private static AttachResult AttachCoreBody(nint module, bool waitForLoaderSafeCompletion)
    {
        // Resolve the module path before taking any lock ( this may acquire
        // the Windows loader lock; a DllMain thread that holds the loader lock
        // may concurrently call Wrap and wait for SynchronizationRoot ).
        try
        {
            if (module != 0)
            {
                moduleHandle = module;
            }
            EnsureModule();
        }
        catch (Exception error)
        {
            DebugLog($"AttachCore error: {error}");
            RecordError(error);
            ShowAttachError(error.Message, "SteamShim initialization error");
            return AttachResult.Failed;
        }

        byte result = 0;
        if (waitForLoaderSafeCompletion)
        {
            // Explicit SteamShim_Attach / bootstrap worker: this is the
            // loader's synchronization barrier and must wait for a concurrent
            // attach to finish.
            Monitor.Enter(AttachGate);
        }
        else if (!Monitor.TryEnter(AttachGate))
        {
            // Another thread is attaching right now. Never block here: the
            // attacher may be waiting for the loader lock held by THIS thread.
            // The attach ( and its readiness signal ) is completed by the
            // other thread. Do not report success for an incomplete attach:
            // the caller must either wait ( if it is not loader-lock
            // constrained ) or fail conservatively.
            return AttachResult.Deferred;
        }

        try
        {
            result = AttachPrepared(module, waitForOverlay: waitForLoaderSafeCompletion);
        }
        finally
        {
            Monitor.Exit(AttachGate);
        }

        if (result != 0)
        {
            // Any successful attach makes a still-scheduled bootstrap worker
            // redundant; release its credit so normal Wrap callers do not wait
            // out the self-bootstrap grace period.
            ReleaseBootstrapScheduled();
            // Cloaking acquires the Windows loader lock. This runs after
            // releasing every gate and SynchronizationRoot. Blocking waiters
            // are the explicit attach/bootstrap threads; a DllMain-time
            // caller must never wait for a concurrent cloaker.
            try
            {
                RunAttachStep("cloak", () =>
                    MaybeCloakModule(waitForCompletion: waitForLoaderSafeCompletion)
                );
            }
            catch (Exception error)
            {
                // MaybeCloakModule already isolates and records each aspect.
                // This catch only covers an unexpected escape ( e.g. a faulty
                // test seam ) and keeps the attach fail-open: a visibility
                // problem must never prevent the emulation from starting.
                RecordCloakStepFailure("cloak", error);
            }

            // Per-aspect failure isolation: a failed or partial cloak is
            // recorded ( debug log, SteamShim_LastError and internal aspect
            // status ), but the attach still succeeds. An explicit attach is
            // the loader's synchronization barrier: it always signals
            // readiness, even when one aspect could not be cloaked, so the
            // game is not held back by a visibility problem. Other aspects
            // and the emulation keep running.
            bool cloakSettled = CloakCompleteOrNotRequired();
            if (waitForLoaderSafeCompletion || cloakSettled)
            {
                // Signal only after the optional cloak finished, as before:
                // the loader resumes the game when the module is ready.
                SignalReady();
            }
        }

        return result != 0 ? AttachResult.Completed : AttachResult.Failed;
    }

    /// <summary>
    /// True when HideModule is off or the single cloak attempt has finished,
    /// regardless of whether every aspect succeeded. Failures are tracked per
    /// aspect ( and reported through the debug log / SteamShim_LastError ) and
    /// never hold back the attach or the readiness barrier.
    /// </summary>
    private static bool CloakCompleteOrNotRequired()
    {
        lock (SynchronizationRoot)
        {
            var config = Runtime?.Configuration;
            return config is null || !config.HideModule || Volatile.Read(ref cloakState) == CloakComplete;
        }
    }

    /// <summary>
    /// Performs the attach body WITHOUT holding SynchronizationRoot across
    /// any loader-lock operation. Configuration/Initialize, the registry
    /// hooks ( LoadLibrary advapi32 ) and the overlay host ( its worker loads
    /// the overlay DLL; the optional wait ) all run outside the lock, and the
    /// commit revalidates the state under the lock.
    /// </summary>
    private static byte AttachPrepared(nint module, bool waitForOverlay)
    {
        try
        {
            lock (SynchronizationRoot)
            {
                if (attached)
                {
                    return 1;
                }
            }

            if (module != 0)
            {
                moduleHandle = module;
            }
            // EnsureModule already ran in AttachCore; calling it here would
            // take the loader lock while the attach state is being prepared.
            DebugLog($"AttachCore: module='{moduleFilePath}'");
            if (Runtime != null)
            {
                // The permanent pin and the redirect hooks are independent of
                // HideModule. Pin before the hooks accept LoadLibrary calls so
                // no redirect can ever hand out an unpinned module.
                RunAttachStep("pin", PinModuleForAttach);
                RunAttachStep("registry-hooks", InstallRegistryHooks);
                lock (SynchronizationRoot)
                {
                    attached = true;
                }
                return 1;
            }

            RunAttachStep("initialize", () =>
            {
                var ini = Path.Combine(Path.GetDirectoryName(moduleFilePath)!, "SteamShim.ini");
                var config = FixConfiguration.LoadConfigured(ini);
                var data = config.ResolveDataDirectory();

                var initialize = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Initialize;
                // Fetch both strings into distinct locals first: the intern
                // table can be saturated, and the two pointers must never
                // alias.
                var iniPointer = GetUtf8Pointer(ini);
                var dataPointer = GetUtf8Pointer(data);
                if (initialize(iniPointer, dataPointer, 0) == 0)
                {
                    if (Runtime != null)
                    {
                        // Another initializer won the race while this one
                        // ran; its published runtime is already in effect.
                        return;
                    }

                    throw new InvalidOperationException(ReadLastError());
                }

                DebugLog($"AttachCore: initialization ok (ini='{ini}', data='{data}').");
            });
            // Pin before installing the LoadLibrary redirect hooks: a game
            // redirect needs both a per-call loader reference and a permanent
            // pin, regardless of HideModule.
            RunAttachStep("pin", PinModuleForAttach);
            // Cloak at attach, not after the first interface wrap: a game can
            // enumerate its modules before it ever calls Steam. The redirect
            // for the game's later LoadLibrary(steamclient...) returns the
            // already loaded handle, which was pinned before the redirect
            // hooks were installed and no longer depends on the loader lists.
            RunAttachStep("registry-hooks", InstallRegistryHooks);
            // Start the overlay host IMMEDIATELY ( the renderer must be loaded
            // BEFORE the game creates its D3D/Vulkan device - only then does
            // the Present hook reliably attach ). EnsureOverlayStarted is
            // idempotent and failure-tolerant. The bounded wait for the
            // overlay worker is only safe on a thread that does not hold the
            // loader lock; a DllMain-time attach skips it.
            RunAttachStep("overlay", () => EnsureOverlayStarted(waitForPrepared: waitForOverlay));
            lock (SynchronizationRoot)
            {
                attached = true;
            }
            DebugLog("AttachCore complete (returning 1).");
            return 1;
        }
        catch (Exception error)
        {
            DebugLog($"AttachCore error: {error}");
            RecordError(error);
            // Auto-closing dialog ( 30 s ): a blocking MessageBox would hang
            // the game thread when nobody is there to click OK.
            ShowAttachError(error.Message, "SteamShim initialization error");
            return 0;
        }
    }
}
