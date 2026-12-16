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
            GetModuleHandleExW(
                ModuleHandleFromAddress | ModuleHandleUnchangedRefCount,
                (nint)(delegate* unmanaged[Cdecl]<nint>)&SteamShimExport,
                out moduleHandle
            );
        }

        if (moduleFilePath.Length == 0)
        {
            var buffer = new StringBuilder(ModulePathCapacity);
            GetModuleFileNameW(moduleHandle, buffer, buffer.Capacity);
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
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint BootstrapThread(nint argument)
    {
        _ = argument;
        // Deferred fallback: the grace window lets an explicit attach win the
        // race ( loader or host ). Only when nobody did does the worker
        // attach on its own.
        System.Threading.Thread.Sleep(SelfBootstrapGraceMilliseconds);
        return ((delegate* unmanaged[Stdcall]<nint, uint>)&BootstrapWorker)(0) != 0 ? 0u : 1u;
    }

    private static void EnsureAttached()
    {
        lock (SynchronizationRoot)
        {
            if (attached)
            {
                return;
            }

            EnsureModule();
            if (AttachCore(moduleHandle) == 0)
            {
                throw new IOException(lastErrorMessage);
            }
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
        lock (SynchronizationRoot)
        {
            return AttachLocked(module);
        }
    }

    private static byte AttachLocked(nint module)
    {
        try
        {
            if (attached)
            {
                return 1;
            }

            moduleHandle = module;
            EnsureModule();
            DebugLog($"AttachCore: module='{moduleFilePath}'");
            if (Runtime != null)
            {
                InstallRegistryHooks();
                attached = true;
                return 1;
            }

            var ini = Path.Combine(Path.GetDirectoryName(moduleFilePath)!, "SteamShim.ini");
            var config = FixConfiguration.Load(ini);
            var data = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
                "SteamShim",
                config.RealAppId.ToString()
            );
            // [Storage] is the section name since the debrand; profiles written
            // by earlier builds keep the legacy [Reconstruction] name.
            var dataOverride =
                config.SourceIni.Get("Storage", "DataDirectory").Length > 0
                    ? config.SourceIni.Get("Storage", "DataDirectory")
                    : config.SourceIni.Get("Reconstruction", "DataDirectory");
            if (dataOverride.Length > 0)
            {
                data = Path.GetFullPath(dataOverride, config.SourceDirectory);
            }

            var initialize = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Initialize;
            if (initialize(GetUtf8Pointer(ini), GetUtf8Pointer(data), 0) == 0)
            {
                throw new InvalidOperationException(lastErrorMessage);
            }

            DebugLog($"AttachCore: initialization ok (ini='{ini}', data='{data}').");
            // Module cloaking ( HideModule ) stays LAZY until after the first
            // successful CreateInterface wrap: unlinking at attach time would
            // break the steam_api's later path redirect ( LoadLibrary of our
            // module ), because the loader would no longer find the module in
            // its list.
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
