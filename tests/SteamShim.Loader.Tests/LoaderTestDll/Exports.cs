using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Loader.Tests;

internal static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestPing")]
    public static int Ping() => 42;

    // Bootstrap-style export ( same contract as SteamShim_Attach: called by the
    // loader on a Windows thread AFTER the module was loaded, receives the
    // module base ). Writes a marker so scenarios can prove that the bootstrap
    // call actually happened inside the target - including the debug loop path.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrap", CallConvs = [typeof(CallConvCdecl)])]
    public static int Bootstrap(IntPtr module)
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, $"bootstrap_{Environment.ProcessId}.txt"),
                $"module=0x{module:X}"
            );
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    // Bootstrap export that reports failure ( return value 0 ). The loader must
    // treat this as a failed injection, not log "Injected:".
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrapZero", CallConvs = [typeof(CallConvCdecl)])]
    public static int BootstrapZero(IntPtr module) => 0;

    // Regression fixture: a bootstrap that delays only the FIRST deferred DLL of
    // the process ( marker file keyed by PID ) and completes immediately for
    // the following ones. Two deferred DLLs therefore exceed the old global
    // 15 s budget while each entry stays inside its own 20 s startup gate.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrapDelayFirst", CallConvs = [typeof(CallConvCdecl)])]
    public static int BootstrapDelayFirst(IntPtr module)
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            string marker = Path.Combine(dir, $"bootstrap_delay_{Environment.ProcessId}.done");
            int delay = 0;
            if (
                int.TryParse(
                    Environment.GetEnvironmentVariable("LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS"),
                    out int configured
                )
                && configured > 0
            )
            {
                delay = Math.Min(configured, 19000);
            }
            try
            {
                // CreateNew is the "first bootstrap" election. The second DLL
                // finds the file and returns immediately.
                using var election = new FileStream(
                    marker,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                );
                election.WriteByte(1);
            }
            catch (IOException)
            {
                return 1;
            }
            Thread.Sleep(delay);
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    // Bootstrap export that outlives the loader's 20 s call timeout.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrapSlow", CallConvs = [typeof(CallConvCdecl)])]
    public static int BootstrapSlow(IntPtr module)
    {
        Thread.Sleep(30000);
        return 1;
    }

    // Regression fixture: a bootstrap export that, when LOADERTEST_DELAYED_MAP=1
    // is set in the target's environment, reads the per-process HideModule
    // mapping only after 2.1 s ( beyond the old 2 s release timeout ) and marks
    // it consumed. A bootstrap export is used instead of a module initializer
    // because NativeAOT libraries do not reliably run managed initializers on
    // LoadLibraryW.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestDelayedConsume", CallConvs = [typeof(CallConvCdecl)])]
    public static int StartDelayedMapConsumer(IntPtr module)
    {
        if (Environment.GetEnvironmentVariable("LOADERTEST_DELAYED_MAP") == "1")
        {
            var consumer = new Thread(DelayedMapConsumer) { IsBackground = true };
            consumer.Start();
        }
        return 1;
    }

    private static void DelayedMapConsumer()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            Thread.Sleep(2100);
            int pid = Environment.ProcessId;
            byte[] hash = SHA256.HashData(
                Encoding.UTF8.GetBytes("SteamShim.IniMap.v1:" + pid.ToString(CultureInfo.InvariantCulture))
            );
            string name = @"Local\" + Convert.ToHexString(hash.AsSpan(0, 16));
            using var file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
            using var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            int length = view.ReadInt32(0);
            if (length < 0 || length > view.Capacity - 8)
                return;
            byte[] payload = new byte[length];
            view.ReadArray(8, payload, 0, length);
            view.Write(5, (byte)1);
            view.Flush();
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"map_{pid}.txt"), Encoding.UTF8.GetString(payload));
        }
        catch
        {
            // Map already gone ( old 2 s release ) or not created: no marker.
        }
    }

    // Regression fixture: hides the injected module from the PEB loader lists,
    // exactly like the real shim's [Misc] HideModule cloak. A cross-bitness
    // sibling injects and bootstraps this DLL; afterwards the parent loader's
    // module enumeration must not turn that successful injection into a false
    // failure. Returns 1 only after the unlink succeeded.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestHideModule", CallConvs = [typeof(CallConvCdecl)])]
    public static int HideModule(IntPtr module)
    {
        if (!OperatingSystem.IsWindows())
            return 0;
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, $"hidden_{Environment.ProcessId}.txt"),
                $"module=0x{module:X}"
            );
            return HideFromLoaderLists(module) ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        uint processInformationLength,
        out uint returnLength
    );

    // Same PEB walk as the shim's ModuleVisibility helper ( x64 and x86
    // offsets selected at runtime ). Managed pointer access via Marshal keeps
    // the test DLL free of unsafe code; the structure layouts are documented
    // by the native implementation.
    private static bool HideFromLoaderLists(IntPtr module)
    {
        int pointerSize = IntPtr.Size;
        int infoBytes = 6 * pointerSize;
        IntPtr info = Marshal.AllocHGlobal(infoBytes);
        try
        {
            Marshal.Copy(new byte[infoBytes], 0, info, infoBytes);
            int status = NtQueryInformationProcess(
                new IntPtr(-1), // NtCurrentProcess()
                0, // ProcessBasicInformation
                info,
                (uint)infoBytes,
                out _
            );
            if (status != 0)
                return false;
            // PROCESS_BASIC_INFORMATION: PebBaseAddress is the second pointer
            // sized field on both architectures.
            IntPtr peb = Marshal.ReadIntPtr(info, pointerSize);
            if (peb == IntPtr.Zero)
                return false;
            bool is64 = pointerSize == 8;
            IntPtr ldr = Marshal.ReadIntPtr(peb, is64 ? 0x18 : 0x0C);
            if (ldr == IntPtr.Zero)
                return false;
            IntPtr head = ldr + (is64 ? 0x10 : 0x0C);
            IntPtr entry = Marshal.ReadIntPtr(head);
            for (int guard = 0; entry != IntPtr.Zero && entry != head && guard < 4096; guard++)
            {
                if (Marshal.ReadIntPtr(entry, is64 ? 0x30 : 0x18) == module)
                {
                    // Unlink InLoadOrderLinks, InMemoryOrderLinks and
                    // InInitializationOrderLinks ( three LIST_ENTRYs ).
                    int lastLinkOffset = is64 ? 0x20 : 0x10;
                    int linkStride = is64 ? 0x10 : 0x08;
                    for (int offset = 0; offset <= lastLinkOffset; offset += linkStride)
                    {
                        IntPtr link = entry + offset;
                        IntPtr flink = Marshal.ReadIntPtr(link);
                        IntPtr blink = Marshal.ReadIntPtr(link, pointerSize);
                        if (flink == IntPtr.Zero || blink == IntPtr.Zero)
                            return false;
                        Marshal.WriteIntPtr(blink, 0, flink);
                        Marshal.WriteIntPtr(flink, pointerSize, blink);
                        Marshal.WriteIntPtr(link, 0, link);
                        Marshal.WriteIntPtr(link, pointerSize, link);
                    }
                    return true;
                }
                entry = Marshal.ReadIntPtr(entry);
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
    }
}
