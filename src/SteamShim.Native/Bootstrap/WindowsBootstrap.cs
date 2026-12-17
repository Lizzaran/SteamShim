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
        return ((delegate* unmanaged[Stdcall]<nint, uint>)&BootstrapWorker)(0) != 0 ? 0u : 1u;
    }

    private static void EnsureAttached()
    {
        // Module handle/path resolution may take the Windows loader lock;
        // keep it outside SynchronizationRoot.
        EnsureModule();
        nint handle;
        lock (SynchronizationRoot)
        {
            if (attached)
            {
                return;
            }

            handle = moduleHandle;
        }

        // AttachCore drops SynchronizationRoot before cloaking ( the loader
        // lock must never be taken while it is held ).
        if (AttachCore(handle) == 0)
        {
            throw new IOException(ReadLastError());
        }
    }

    // Called on a Windows-created thread after the process attach loader lock
    // has been released ( either the module initializer thread above or the
    // loader's explicit SteamShim_Attach call ).
    [UnmanagedCallersOnly(EntryPoint = "SteamShim_BootstrapWorker", CallConvs = [typeof(CallConvStdcall)])]
    private static uint BootstrapWorker(nint module) => AttachCore(module) != 0 ? 0u : 1u;

    [UnmanagedCallersOnly(EntryPoint = "SteamShim_Attach", CallConvs = [typeof(CallConvCdecl)])]
    public static byte Attach(nint module) => AttachCore(module);

    private static byte AttachCore(nint module)
    {
        // Resolve the module path before taking SynchronizationRoot ( this
        // may acquire the Windows loader lock; a DllMain thread that holds
        // the loader lock may concurrently call Wrap and wait for
        // SynchronizationRoot ).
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
            return 0;
        }
        byte result;
        lock (SynchronizationRoot)
        {
            result = AttachLocked(module);
        }

        if (result != 0)
        {
            // Cloaking acquires the Windows loader lock. A DllMain thread that
            // holds the loader lock may call Wrap and wait for
            // SynchronizationRoot, so this must run after releasing it.
            MaybeCloakModule(waitForCompletion: true);
            // Signal only after the optional cloak finished, as before: the
            // loader resumes the game when the module is ready/invisible.
            SignalReady();
        }

        return result;
    }

    private static byte AttachLocked(nint module)
    {
        try
        {
            if (attached)
            {
                return 1;
            }

            if (module != 0)
            {
                moduleHandle = module;
            }
            EnsureModule();
            DebugLog($"AttachCore: module='{moduleFilePath}'");
            if (Runtime != null)
            {
                InstallRegistryHooks();
                attached = true;
                return 1;
            }

            var ini = Path.Combine(Path.GetDirectoryName(moduleFilePath)!, "SteamShim.ini");
            var config = FixConfiguration.LoadConfigured(ini);
            var data = config.ResolveDataDirectory();

            var initialize = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Initialize;
            // Fetch both strings into distinct locals first: the intern table
            // can be saturated, and the two pointers must never alias.
            var iniPointer = GetUtf8Pointer(ini);
            var dataPointer = GetUtf8Pointer(data);
            if (initialize(iniPointer, dataPointer, 0) == 0)
            {
                throw new InvalidOperationException(ReadLastError());
            }

            DebugLog($"AttachCore: initialization ok (ini='{ini}', data='{data}').");
            // Cloak at attach, not after the first interface wrap: a game can
            // enumerate its modules before it ever calls Steam. The redirect
            // for the game's later LoadLibrary(steamclient...) returns the
            // already loaded handle ( pinned in MaybeCloakModule ), so it no
            // longer depends on the loader lists.
            InstallRegistryHooks();
            // Start the overlay host IMMEDIATELY ( the renderer must be loaded
            // BEFORE the game creates its D3D/Vulkan device - only then does
            // the Present hook reliably attach ). EnsureOverlayStarted is
            // idempotent and failure-tolerant.
            EnsureOverlayStarted();
            attached = true;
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
